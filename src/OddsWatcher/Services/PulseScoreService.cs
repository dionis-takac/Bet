using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

public class PulseScoreOptions
{
    public string BaseUrl { get; set; } = "https://api.pulsescore.net";
    public string ApiKey { get; set; } = "";
}

public record PsSelection(string? CanonicalOutcome, decimal? Odds, bool? IsActive);
public record PsMarket(string? CanonicalMarket, string? Period, decimal? Line, bool? IsActive, List<PsSelection>? Selections);
public record PsEvent(string EventId, string Home, string Away, string League, DateTime StartTime, bool? Live, DateTime? UpdatedAt, List<PsMarket>? Markets);
public record PsPage(int Total, bool HasNextPage, List<PsEvent>? Events);
public record PsScore(string? Home, string? Away);
public record PsClock(int? Minute, string? Period);
public record PsSettlement(string? State, bool? Final);
public record PsResult(string EventId, PsScore? Score, PsClock? MatchClock, PsSettlement? Settlement);

public class MonthlyLimitException(string message) : InvalidOperationException(message);

/// <summary>
/// Kvote sa PulseScore-a: PS3838 (isto što i Pinnacle) i Mozzart.
/// Jedan poziv = jedna kladionica i 30 mečeva iz svih liga, poređanih po početku, pa se uzima samo ono što počinje uskoro.
/// </summary>
public class PulseScoreService(IDbContextFactory<AppDbContext> dbf, IHttpClientFactory httpFactory, IOptionsMonitor<PulseScoreOptions> options,
    TimeProvider clock, ILogger<PulseScoreService> log)
{
    public const string SharpKey = "ps3838";
    public const string MozzartKey = "mozzart.ps";
    /// <summary>Prefiks za ID meča i lige.</summary>
    public const string Prefix = "ps:";
    const string UsageKey = "pulsescore";
    const int PageSize = 30, MaxPages = 6;
    /// <summary>Kvota koja miruje se kod njih potvrđuje na ~15 min; starije od ovoga se ne koristi.</summary>
    static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);
    /// <summary>Koliko često se uzimaju i mečevi za rano praćenje; ređe, jer to troši dodatne strane.</summary>
    static readonly TimeSpan WideInterval = TimeSpan.FromMinutes(14);
    static readonly TimeSpan MaxIdle = TimeSpan.FromHours(3);
    /// <summary>Veća razlika u verovatnoći znači da verovatno nije isti meč.</summary>
    const decimal MaxProbabilityGap = 0.15m;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly Dictionary<string, DateTime> _notBefore = [];
    static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(10);

    /// <summary>Svaki sport se preuzima po svom rasporedu, da miran sport ne troši pozive.</summary>
    class SportState { public bool Active; public DateTime LastFetchUtc, NextDueUtc, RetryUtc, NextWideUtc; public string? Error; }
    readonly Dictionary<Sport, SportState> _states = Sport.All.ToDictionary(x => x, _ => new SportState());

    /// <summary>
    /// Vreme poslednjeg uspelog preuzimanja sporta, null ako trenutno ne radi. Kvote starije od njega se ne koriste:
    /// meč je nestao sa spiska ili je kvota zaključana.
    /// </summary>
    public DateTime? LastFetchUtc(Sport sport) => _states[sport] is { Active: true } x ? x.LastFetchUtc : null;
    public DateTime NextFetchUtc => _states.Values.Where(x => x.Active || x.Error is not null)
        .Select(x => x.Active ? x.NextDueUtc : x.RetryUtc).DefaultIfEmpty(DateTime.MinValue).Min();
    public string? LastError => _states.Where(x => x.Value.Error is not null).Select(x => $"{x.Key.Name}: {x.Value.Error}").FirstOrDefault();

    static bool Enabled(Sport sport, AppSettings s) =>
        sport == Sport.Football ? s.Track1X2 || s.TrackGoals : sport == Sport.Basketball ? s.TrackBasketball : s.TrackTennis;

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.CurrentValue.ApiKey);
    public async Task<int> CallsThisMonthAsync(AppDbContext db, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(Now);
        var first = new DateOnly(today.Year, today.Month, 1);
        return await db.ApiKeyUsage.Where(u => u.KeyId == UsageKey && u.DateUtc >= first).SumAsync(u => (int?)u.Calls, ct) ?? 0;
    }

    public async Task<string> RefreshAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        var notes = new List<string>();
        foreach (var sport in Sport.All)
        {
            if (!Enabled(sport, s)) { _states[sport] = new(); continue; }
            notes.Add(await RefreshAsync(db, sport, _states[sport], s, ct));
        }
        return string.Join(" | ", notes.Where(n => n != ""));
    }

    async Task<string> RefreshAsync(AppDbContext db, Sport sport, SportState state, AppSettings s, CancellationToken ct)
    {
        if (!s.EarlyStats) state.NextWideUtc = default;
        var firstWide = s.EarlyStats && state.NextWideUtc == default; // tek uključeno
        if (Now < (state.Active ? state.NextDueUtc : state.RetryUtc) && !(state.Active && firstWide)) return "";

        var window = TimeSpan.FromHours(s.AlertWindowHours);
        var early = TimeSpan.FromHours(Math.Max(s.EarlyWindowHours, s.AlertWindowHours));
        var wide = s.EarlyStats && Now >= state.NextWideUtc;
        try
        {
            var started = Now;
            var until = started + (wide ? early : window);
            var a = FetchUpcomingAsync(SharpKey, sport, until, s, ct);
            var b = FetchUpcomingAsync("mozzart", sport, until, s, ct);
            await Task.WhenAll(a, b);
            var (sharp, mozzart) = (await a, await b);

            TeamMatcher.Team2 Key(PsEvent e) => new(e.League, e.Home, e.Away, e.StartTime.ToUniversalTime());
            var pairs = TeamMatcher.Pair(sharp.Events, Key, mozzart.Events, Key, sport.MaxTimeDiff, sport.People).ToList();
            var changes = await StoreAsync(db, sport, s, pairs, started, ct);

            // Sledeće preuzimanje: odmah ako neki zajednički meč uskoro počinje, inače tek kad uđe u period.
            var now = Now;
            var first = pairs.Select(p => p.A.StartTime.ToUniversalTime()).Where(t => t > now).DefaultIfEmpty(DateTime.MaxValue).Min();
            var horizon = new[] { first, sharp.CoveredUntil, mozzart.CoveredUntil }.Min();
            DateTime Due(TimeSpan w) => horizon > now + MaxIdle + w ? now + MaxIdle : horizon - w;
            var next = Due(window);
            if (wide) state.NextWideUtc = Due(early) is var d && d > started + WideInterval ? d : started + WideInterval;
            if (s.EarlyStats && state.NextWideUtc < next) next = state.NextWideUtc;
            state.NextDueUtc = next > now ? next : now;
            state.LastFetchUtc = started;
            state.Active = true;
            state.Error = null;
            return $"{sport.Name}: {sharp.Calls + mozzart.Calls} poziva, {pairs.Count} zajedničkih mečeva, {changes} promena"
                 + (next > now ? $", sledeće {TimeHelper.ToLocal(next, TimeHelper.Zone(s.TimeZoneId)):HH:mm}" : "");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear(); // neuspeo upis ovog sporta ne sme da obori ostale
            state.Active = false;
            // Potrošen limit se proverava u svakom ciklusu (ne šalje poziv), da preuzimanje krene čim se limit poveća.
            var limit = ex is MonthlyLimitException;
            state.Error = limit ? null : ex.Message;
            state.RetryUtc = limit ? Now : Now + RetryAfterError;
            log.LogWarning("PulseScore {Sport}: {Message}", sport.Name, ex.Message);
            return $"{sport.Name}: PulseScore nije dostupan: {ex.Message}";
        }
    }

    // ---------------------------------------------------------------- preuzimanje
    record Listing(List<PsEvent> Events, DateTime CoveredUntil, int Calls);

    /// <summary>Strane redom dok se ne pokrije sve što počinje do <paramref name="until"/>.</summary>
    async Task<Listing> FetchUpcomingAsync(string book, Sport sport, DateTime until, AppSettings s, CancellationToken ct)
    {
        var events = new List<PsEvent>();
        for (var page = 1; ; page++)
        {
            var r = await GetAsync<PsPage>(book, $"/api/{book}/{sport.Path}/events?page={page}&limit={PageSize}", s, ct)
                ?? throw new InvalidDataException("prazan odgovor");
            var list = r.Events ?? [];
            events.AddRange(list);
            if (!r.HasNextPage || list.Count == 0) return new(Distinct(events), DateTime.MaxValue, page);
            var covered = list.Max(e => e.StartTime.ToUniversalTime());
            if (covered > until || page == MaxPages) return new(Distinct(events), covered, page);
        }
    }

    static List<PsEvent> Distinct(List<PsEvent> e) => e.DistinctBy(x => x.EventId).ToList();

    async Task<T?> GetAsync<T>(string book, string path, AppSettings s, CancellationToken ct) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            await WaitTurnAsync(book, ct);
            await ReserveAsync(s, ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, options.CurrentValue.BaseUrl.TrimEnd('/') + path);
            req.Headers.Add("X-Secret", options.CurrentValue.ApiKey.Trim());
            using var resp = await httpFactory.CreateClient(nameof(PulseScoreService)).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            // Limit je po kladionici: 1/s na besplatnom paketu, 1/min na Starteru.
            var wait = Header(resp, "X-RateLimit-Remaining") is 0 ? Header(resp, "X-RateLimit-Reset") ?? 1 : 1;
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                wait = Math.Max(wait, (int)(resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 2));
            lock (_notBefore) _notBefore[book] = Now.AddSeconds(Math.Clamp(wait, 1, 65) + 0.2);

            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0) continue;
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
            await using var body = await resp.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync<T>(body, Json, ct);
        }
    }

    async Task WaitTurnAsync(string book, CancellationToken ct)
    {
        TimeSpan delay;
        lock (_notBefore) delay = _notBefore.TryGetValue(book, out var t) ? t - Now : TimeSpan.Zero;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, ct);
    }

    readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Broji poziv pre slanja; kad se mesečni limit potroši, ne šalje ga.</summary>
    async Task ReserveAsync(AppSettings s, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            if (await CallsThisMonthAsync(db, ct) >= s.PulseMonthlyCalls)
                throw new MonthlyLimitException($"mesečni limit od {s.PulseMonthlyCalls} poziva je potrošen");
            var today = DateOnly.FromDateTime(Now);
            var u = await db.ApiKeyUsage.FindAsync([today, UsageKey], ct);
            if (u is null) db.ApiKeyUsage.Add(u = new ApiKeyUsage { DateUtc = today, KeyId = UsageKey });
            u.Calls++;
            u.UpdatedUtc = Now;
            await db.SaveChangesAsync(ct);
        }
        finally { _lock.Release(); }
    }

    static int? Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) && int.TryParse(v.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    // ---------------------------------------------------------------- upis
    async Task<int> StoreAsync(AppDbContext db, Sport sport, AppSettings s, List<(PsEvent A, PsEvent B)> pairs, DateTime now, CancellationToken ct)
    {
        var usable = pairs.Where(p => p.A.Live != true && p.B.Live != true && p.A.StartTime.ToUniversalTime() > now && p.B.StartTime.ToUniversalTime() > now
                                      && p.A.StartTime.ToUniversalTime() <= now.AddHours(s.LookaheadHours) && Plausible(sport, p.A, p.B)).ToList();
        if (usable.Count == 0) return 0;

        var titles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var changes = 0;
        foreach (var (sharp, mozzart) in usable)
        {
            var id = Prefix + sharp.EventId;
            var m = await db.Matches.FindAsync([id], ct);
            if (m is null)
                db.Matches.Add(m = new Match { Id = id, SportKey = await LeagueKeyAsync(db, titles, sport, sharp.League, ct), HomeTeam = sharp.Home, AwayTeam = sharp.Away });
            m.CommenceTimeUtc = sharp.StartTime.ToUniversalTime();
            m.LastSeenUtc = now;

            var existing = await db.OddsCurrent.Where(o => o.MatchId == m.Id && (o.Bookmaker == SharpKey || o.Bookmaker == MozzartKey)).ToListAsync(ct);
            changes += Store(db, existing, m.Id, SharpKey, sport, sharp, s, now) + Store(db, existing, m.Id, MozzartKey, sport, mozzart, s, now);
        }
        await db.SaveChangesAsync(ct);
        return changes;
    }

    /// <summary>Liga se upisuje samo zbog naziva.</summary>
    static async Task<string> LeagueKeyAsync(AppDbContext db, Dictionary<string, string> titles, Sport sport, string league, CancellationToken ct)
    {
        var key = sport.LeaguePrefix + league;
        if (key.Length > 100) key = key[..100];
        if (titles.TryAdd(key, league))
        {
            db.Leagues.Add(new League { SportKey = key, Title = league.Length > 200 ? league[..200] : league });
            await db.SaveChangesAsync(ct);
        }
        return key;
    }

    static int Store(AppDbContext db, List<OddsCurrent> existing, string matchId, string book, Sport sport, PsEvent e, AppSettings s, DateTime now)
    {
        if (e.UpdatedAt?.ToUniversalTime() < now - MaxAge) return 0;
        var changes = 0;
        foreach (var (market, sel, point, price) in Prices(sport, e, s))
        {
            var cur = existing.FirstOrDefault(o => o.Bookmaker == book && o.Market == market && o.Selection == sel);
            if (cur is null)
                db.OddsCurrent.Add(cur = new OddsCurrent { MatchId = matchId, Bookmaker = book, Market = market, Selection = sel, OpeningPrice = price, OpeningUtc = now });
            cur.LastSeenUtc = now;
            cur.Point = point;
            if (cur.Price == price) continue;
            cur.Price = price;
            cur.UpdatedUtc = now;
            db.OddsSnapshots.Add(new OddsSnapshot { MatchId = matchId, Bookmaker = book, Market = market, Selection = sel, Point = point, Price = price, CapturedUtc = now });
            changes++;
        }
        return changes;
    }

    /// <summary>Samo tržišta na kojima su svi ishodi otvoreni.</summary>
    static IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> Prices(Sport sport, PsEvent e, AppSettings s)
    {
        if (!sport.ThreeWay)
        {
            if (Winner(sport, e) is not { } w) yield break;
            yield return (WatcherEngine.MarketWinner, "1", null, w[0]);
            yield return (WatcherEngine.MarketWinner, "2", null, w[1]);
            yield break;
        }
        if (s.Track1X2 && Winner(sport, e) is { } r)
        {
            yield return (WatcherEngine.Market1X2, "1", null, r[0]);
            yield return (WatcherEngine.Market1X2, "X", null, r[1]);
            yield return (WatcherEngine.Market1X2, "2", null, r[2]);
        }
        if (s.TrackGoals && Open(e, "OVER_UNDER", s.GoalsLine, "UNDER", "OVER") is { } g)
        {
            yield return (WatcherEngine.MarketGoals, "U", s.GoalsLine, g[0]);
            yield return (WatcherEngine.MarketGoals, "O", s.GoalsLine, g[1]);
        }
    }

    /// <summary>Bez nerešenog se uzima samo tržište koje ga ni nema (Mozzart za košarku ima i 1/X/2 bez produžetaka).</summary>
    static decimal[]? Winner(Sport sport, PsEvent e) => sport.ThreeWay
        ? Open(e, "MATCH_RESULT", null, "HOME", "DRAW", "AWAY")
        : Open(e with { Markets = e.Markets?.Where(m => m.Selections?.Any(x => x.CanonicalOutcome == "DRAW") != true).ToList() }, "MATCH_RESULT", null, "HOME", "AWAY");

    static decimal[]? Open(PsEvent e, string market, decimal? line, params string[] outcomes)
    {
        foreach (var m in e.Markets ?? [])
        {
            if (m.CanonicalMarket != market || m.Period != "FULL_TIME" || m.IsActive == false || (line is not null && m.Line != line)) continue;
            var odds = outcomes.Select(o => m.Selections?.FirstOrDefault(x => x.CanonicalOutcome == o && x.IsActive != false)?.Odds ?? 0m).ToArray();
            if (odds.All(o => o > 1m)) return odds.Select(o => Math.Round(o, 3)).ToArray();
        }
        return null;
    }

    static bool Plausible(Sport sport, PsEvent a, PsEvent b)
    {
        if (Winner(sport, a) is not { } x || Winner(sport, b) is not { } y) return true;
        var (sx, sy) = (x.Sum(o => 1m / o), y.Sum(o => 1m / o));
        return x.Zip(y).All(z => Math.Abs(1m / z.First / sx - 1m / z.Second / sy) <= MaxProbabilityGap);
    }

    // ---------------------------------------------------------------- rezultat
    /// <summary>
    /// Rezultat meča (1 poziv); null ako nije dostupan ili nije pouzdan.
    /// Zajednički spisak rezultata (20 po strani) namerno se ne koristi: vikendom su mečevi rasuti po mnogo strana, pa ne štedi pozive.
    /// PulseScore čuva poslednji viđeni rezultat uživo, pa kasni gol ponekad nedostaje. Kod košarke se zato priznaje
    /// samo razlika od bar 4 poena u poslednja 2 minuta. Za tenis pobednik ne može da se utvrdi (viđen je samo tok setova).
    /// </summary>
    public async Task<(int Home, int Away)?> GetResultAsync(string matchId, Sport sport, AppSettings s, CancellationToken ct)
    {
        if (sport == Sport.Tennis || !matchId.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var r = await GetAsync<PsResult>(SharpKey, $"/api/{SharpKey}/results/events/{Uri.EscapeDataString(matchId[Prefix.Length..])}", s, ct);
        if (!int.TryParse(r?.Score?.Home, out var h) || !int.TryParse(r?.Score?.Away, out var a)) return null;
        var last = r.Settlement?.State == "unresolved" ? r.MatchClock : null;
        var done = r.Settlement?.Final == true || (sport == Sport.Basketball
            ? last is { Period: "Q4" or "H2" or "OT", Minute: <= 2 } && Math.Abs(h - a) >= 4 // minut je preostalo vreme
            : last is { Period: "2H", Minute: >= 40 });
        return done ? (h, a) : null;
    }
}
