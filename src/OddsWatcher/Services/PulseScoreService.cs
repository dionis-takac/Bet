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
    static readonly TimeSpan MaxIdle = TimeSpan.FromHours(3);
    /// <summary>Veća razlika u verovatnoći znači da verovatno nije isti meč.</summary>
    const decimal MaxProbabilityGap = 0.15m;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly Dictionary<string, DateTime> _notBefore = [];
    static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(10);
    DateTime _nextDueUtc, _retryUtc;

    /// <summary>Da li je poslednje preuzimanje uspelo.</summary>
    public bool Active { get; private set; }
    /// <summary>Kvote starije od poslednjeg preuzimanja se ne koriste: meč je nestao sa spiska ili je kvota zaključana.</summary>
    public DateTime LastFetchUtc { get; private set; }
    public DateTime NextFetchUtc => Active ? _nextDueUtc : _retryUtc;
    public string? LastError { get; private set; }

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
        if (Now < (Active ? _nextDueUtc : _retryUtc)) return "";

        var window = TimeSpan.FromHours(s.AlertWindowHours);
        try
        {
            var started = Now;
            var until = started + window;
            var a = FetchUpcomingAsync(SharpKey, until, s, ct);
            var b = FetchUpcomingAsync("mozzart", until, s, ct);
            await Task.WhenAll(a, b);
            var (sharp, mozzart) = (await a, await b);

            var pairs = TeamMatcher.Pair(sharp.Events, Key, mozzart.Events, Key).ToList();
            var changes = await StoreAsync(db, s, pairs, started, ct);

            // Sledeće preuzimanje: odmah ako neki zajednički meč uskoro počinje, inače tek kad uđe u period.
            var now = Now;
            var first = pairs.Select(p => p.A.StartTime.ToUniversalTime()).Where(t => t > now).DefaultIfEmpty(DateTime.MaxValue).Min();
            var horizon = new[] { first, sharp.CoveredUntil, mozzart.CoveredUntil }.Min();
            var next = horizon > now + MaxIdle + window ? now + MaxIdle : horizon - window;
            _nextDueUtc = next > now ? next : now;
            LastFetchUtc = started;
            Active = true;
            LastError = null;
            return $"PulseScore: {sharp.Calls + mozzart.Calls} poziva, {pairs.Count} zajedničkih mečeva, {changes} promena"
                 + (next > now ? $", sledeće {TimeHelper.ToLocal(next, TimeHelper.Zone(s.TimeZoneId)):HH:mm}" : "");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Active = false;
            LastError = ex.Message;
            _retryUtc = Now + RetryAfterError;
            log.LogWarning("PulseScore: {Message}", ex.Message);
            return $"PulseScore nije dostupan: {ex.Message}";
        }
    }

    static TeamMatcher.Team2 Key(PsEvent e) => new(e.League, e.Home, e.Away, e.StartTime.ToUniversalTime());

    // ---------------------------------------------------------------- preuzimanje
    record Listing(List<PsEvent> Events, DateTime CoveredUntil, int Calls);

    /// <summary>Strane redom dok se ne pokrije sve što počinje do <paramref name="until"/>.</summary>
    async Task<Listing> FetchUpcomingAsync(string book, DateTime until, AppSettings s, CancellationToken ct)
    {
        var events = new List<PsEvent>();
        for (var page = 1; ; page++)
        {
            var r = await GetAsync<PsPage>(book, $"/api/{book}/soccer/events?page={page}&limit={PageSize}", s, ct)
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
                throw new InvalidOperationException($"mesečni limit od {s.PulseMonthlyCalls} poziva je potrošen");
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
    async Task<int> StoreAsync(AppDbContext db, AppSettings s, List<(PsEvent A, PsEvent B)> pairs, DateTime now, CancellationToken ct)
    {
        var usable = pairs.Where(p => p.A.Live != true && p.B.Live != true && p.A.StartTime.ToUniversalTime() > now && p.B.StartTime.ToUniversalTime() > now
                                      && p.A.StartTime.ToUniversalTime() <= now.AddHours(s.LookaheadHours) && Plausible(p.A, p.B)).ToList();
        if (usable.Count == 0) return 0;

        var titles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var changes = 0;
        foreach (var (sharp, mozzart) in usable)
        {
            var id = Prefix + sharp.EventId;
            var m = await db.Matches.FindAsync([id], ct);
            if (m is null)
                db.Matches.Add(m = new Match { Id = id, SportKey = await LeagueKeyAsync(db, titles, sharp.League, ct), HomeTeam = sharp.Home, AwayTeam = sharp.Away });
            m.CommenceTimeUtc = sharp.StartTime.ToUniversalTime();
            m.LastSeenUtc = now;

            var existing = await db.OddsCurrent.Where(o => o.MatchId == m.Id && (o.Bookmaker == SharpKey || o.Bookmaker == MozzartKey)).ToListAsync(ct);
            changes += Store(db, existing, m.Id, SharpKey, sharp, s, now) + Store(db, existing, m.Id, MozzartKey, mozzart, s, now);
        }
        await db.SaveChangesAsync(ct);
        return changes;
    }

    /// <summary>Liga se upisuje samo zbog naziva.</summary>
    static async Task<string> LeagueKeyAsync(AppDbContext db, Dictionary<string, string> titles, string league, CancellationToken ct)
    {
        var key = Prefix + league;
        if (key.Length > 100) key = key[..100];
        if (titles.TryAdd(key, league))
        {
            db.Leagues.Add(new League { SportKey = key, Title = league.Length > 200 ? league[..200] : league });
            await db.SaveChangesAsync(ct);
        }
        return key;
    }

    static int Store(AppDbContext db, List<OddsCurrent> existing, string matchId, string book, PsEvent e, AppSettings s, DateTime now)
    {
        if (e.UpdatedAt?.ToUniversalTime() < now - MaxAge) return 0;
        var changes = 0;
        foreach (var (market, sel, point, price) in Prices(e, s))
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
    static IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> Prices(PsEvent e, AppSettings s)
    {
        if (s.Track1X2 && Open(e, "MATCH_RESULT", null, "HOME", "DRAW", "AWAY") is { } r)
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

    static bool Plausible(PsEvent a, PsEvent b)
    {
        if (Open(a, "MATCH_RESULT", null, "HOME", "DRAW", "AWAY") is not { } x || Open(b, "MATCH_RESULT", null, "HOME", "DRAW", "AWAY") is not { } y) return true;
        var (sx, sy) = (x.Sum(o => 1m / o), y.Sum(o => 1m / o));
        return x.Zip(y).All(z => Math.Abs(1m / z.First / sx - 1m / z.Second / sy) <= MaxProbabilityGap);
    }

    // ---------------------------------------------------------------- rezultat
    /// <summary>
    /// Rezultat meča (1 poziv); null ako nije dostupan ili nije pouzdan.
    /// PulseScore čuva poslednji viđeni rezultat uživo, pa kasni gol ponekad nedostaje.
    /// </summary>
    public async Task<(int Home, int Away)?> GetResultAsync(string matchId, AppSettings s, CancellationToken ct)
    {
        if (!matchId.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var r = await GetAsync<PsResult>(SharpKey, $"/api/{SharpKey}/results/events/{Uri.EscapeDataString(matchId[Prefix.Length..])}", s, ct);
        var done = r?.Settlement?.Final == true || r is { Settlement.State: "unresolved", MatchClock: { Period: "2H", Minute: >= 40 } };
        return done && int.TryParse(r!.Score?.Home, out var h) && int.TryParse(r.Score?.Away, out var a) ? (h, a) : null;
    }
}
