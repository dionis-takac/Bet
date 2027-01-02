using System.Collections.Concurrent;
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

public class MonthlyLimitException(string message) : InvalidOperationException(message);

/// <summary>
/// Kvote sa PulseScore-a: PS3838 (isto što i Pinnacle), a za stoni tenis bet365, i Mozzart; uz njih se upisuje i poslednja ponuda dodatnih kladionica (OddsFeed: MaxBet, Starbet).
/// Jedan poziv = jedna kladionica i 30 mečeva iz svih liga, poređanih po početku, pa se uzima samo ono što počinje uskoro.
/// </summary>
public class PulseScoreService(IDbContextFactory<AppDbContext> dbf, IHttpClientFactory httpFactory, IOptionsMonitor<PulseScoreOptions> options,
    IEnumerable<OddsFeed> feeds, TimeProvider clock, ILogger<PulseScoreService> log)
{
    public const string SharpKey = "ps3838";
    /// <summary>Osnova za sportove koje PS3838 nema (stoni tenis).</summary>
    public const string Bet365Key = "bet365";
    public static readonly string[] SharpKeys = [SharpKey, Bet365Key];
    public const string MozzartKey = "mozzart.ps";
    public const string MaxBetKey = "maxbet";
    public const string StarbetKey = "starbet";
    public const string SoccerbetKey = "soccerbet";
    /// <summary>Domaće kladionice; poredi se ona sa većom kvotom.</summary>
    public static readonly string[] DomesticKeys = [MozzartKey, MaxBetKey, StarbetKey, SoccerbetKey];

    /// <summary>Strana sa sportskom ponudom kladionice (link uz „Igraj sada“ i u poruci); tačan meč se traži po imenu tima.</summary>
    public static string? BookUrl(string book) => book switch
    {
        MozzartKey or "mozzart" => "https://www.mozzartbet.com/sr/kladjenje",
        MaxBetKey => "https://www.maxbet.rs/sr/sportsko-kladjenje",
        StarbetKey => "https://starbet.rs/Oblozuvanje.aspx",
        SoccerbetKey => "https://www.soccerbet.rs/",
        _ => null,
    };
    /// <summary>Domaće kladionice koje se samo prate (evidencija, bez alarma).</summary>
    public static readonly string[] TrackedKeys = [MaxBetKey, StarbetKey, SoccerbetKey];
    /// <summary>Naziv za prikaz; starije opklade imaju "mozzart" bez sufiksa.</summary>
    public static string BookName(string? key) => key switch
    {
        MozzartKey or "mozzart" => "Mozzart",
        MaxBetKey => "MaxBet",
        StarbetKey => "Starbet",
        SoccerbetKey => "Soccerbet",
        _ => key ?? "",
    };
    /// <summary>Kratka oznaka i CSS klasa (boja) kladionice na stranama: Mozzart narandžasto, MaxBet plavo, Starbet ružičasto.</summary>
    public static (string Label, string Short, string Css) BookLabel(string key) => key switch
    {
        MaxBetKey => ("Max", "MB", "oc-max"),
        StarbetKey => ("Star", "SB", "oc-star"),
        SoccerbetKey => ("Soc", "SC", "oc-soc"),
        _ => ("Moz", "M", "oc-moz"),
    };
    /// <summary>Prefiks za ID meča i lige.</summary>
    public const string Prefix = "ps:";
    const string UsageKey = "pulsescore";
    const int PageSize = 30;
    /// <summary>Kvota koja miruje se kod njih potvrđuje na ~15 min; starije od ovoga se ne koristi.</summary>
    static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);
    /// <summary>Dodatne kladionice se preuzimaju na 5 min; starija ponuda znači da preuzimanje ne radi, pa se ne koristi.</summary>
    static readonly TimeSpan FeedMaxAge = TimeSpan.FromMinutes(12);

    /// <summary>
    /// Provera pre odluke: kad za meč u poslednjih AlertWindowHours postoji kandidat, a ponuda dodatne kladionice je starija od ovoga,
    /// toj kladionici se javi da sport odmah ponovo preuzme, u svom workeru (najviše jednom u ovom razmaku po kladionici i sportu).
    /// </summary>
    static readonly TimeSpan RecheckAge = TimeSpan.FromMinutes(1);
    /// <summary>Kandidat: domaća kvota najviše ovoliko % ispod granice za tip (MinDomesticEvPct), ili pad Pinnacle-a dok je iznad fer.</summary>
    const decimal RecheckNearPct = 2m;
    readonly Dictionary<(string Feed, Sport Sport), DateTime> _rechecked = [];
    /// <summary>Poslednji Pinnacle (bet365) spisak po sportu, za uparivanje ponude koju kladionica preuzme sama (StoreFeedAsync).</summary>
    readonly ConcurrentDictionary<Sport, List<PsEvent>> _lastSharp = new();
    /// <summary>Upis kvota iz Pinnacle kruga i iz workera kladionica ide jedan po jedan (isti redovi OddsCurrent).</summary>
    readonly SemaphoreSlim _storeLock = new(1, 1);

    static TeamMatcher.Team2 SharpKeyOf(PsEvent e) => new(e.League, e.Home, e.Away, e.StartTime.ToUniversalTime());
    static TeamMatcher.Team2 FeedKeyOf(FeedMatch m) => new(m.League, m.Home, m.Away, m.KickoffUtc);
    /// <summary>„Proveri sada“ uzima ponudu dodatnih kladionica staru najviše minut.</summary>
    static readonly TimeSpan ManualMaxAge = TimeSpan.FromMinutes(1);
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
        sport == Sport.Football ? s.Track1X2 || s.TrackGoals : sport == Sport.Basketball ? s.TrackBasketball : sport == Sport.Hockey ? s.TrackHockey : sport == Sport.TableTennis ? s.TrackTableTennis : s.TrackTennis;

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.CurrentValue.ApiKey);
    public async Task<int> CallsThisMonthAsync(AppDbContext db, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(Now);
        var first = new DateOnly(today.Year, today.Month, 1);
        return await db.ApiKeyUsage.Where(u => u.KeyId == UsageKey && u.DateUtc >= first).SumAsync(u => (int?)u.Calls, ct) ?? 0;
    }

    /// <param name="onPage">Poziva se posle svake upisane strane, sa vremenom od kog su kvote sveže.</param>
    /// <param name="now">„Proveri sada“: svaki uključen sport se preuzima odmah, a dodatne kladionice (MaxBet, Starbet) i van radnog vremena.</param>
    public async Task<string> RefreshAsync(AppDbContext db, AppSettings s, Func<Sport, DateTime, Task> onPage, CancellationToken ct, bool now = false)
    {
        var notes = new List<string>();
        foreach (var sport in Sport.All)
        {
            if (!Enabled(sport, s)) { _states[sport] = new(); continue; }
            notes.Add(await RefreshAsync(db, sport, _states[sport], s, onPage, now, ct));
        }
        return string.Join(" | ", notes.Where(n => n != ""));
    }

    async Task<string> RefreshAsync(AppDbContext db, Sport sport, SportState state, AppSettings s, Func<Sport, DateTime, Task> onPage, bool force, CancellationToken ct)
    {
        if (!s.EarlyStats) state.NextWideUtc = default;
        var firstWide = s.EarlyStats && state.NextWideUtc == default; // tek uključeno
        if (!force && Now < (state.Active ? state.NextDueUtc : state.RetryUtc) && !(state.Active && firstWide)) return "";

        if (sport.SaveCalls && await OverBudgetAsync(db, s, ct))
        {
            state.Active = false;
            state.RetryUtc = Now + SaveCallsRetry;
            return $"{sport.Name}: preskočeno, potrošnja je iznad proseka za ovaj deo meseca (pozivi se čuvaju za Mozzart)";
        }

        var window = TimeSpan.FromHours(s.AlertWindowHours);
        var early = TimeSpan.FromHours(Math.Max(s.EarlyWindowHours, s.AlertWindowHours));
        var wide = s.EarlyStats && Now >= state.NextWideUtc;
        try
        {
            var started = Now;
            var until = started + (wide ? early : window);
            var sharp = new Listing(sport.SharpBook, sport.MaxPages);
            var mozzart = new Listing("mozzart", sport.Mozzart ? sport.MaxPages : 0);
            var extra = new List<(OddsFeed Feed, List<FeedMatch> Matches)>();
            foreach (var feed in feeds) extra.Add((feed, await feed.FreshOrFetchAsync(sport, force ? ManualMaxAge : FeedMaxAge, ct, anyHour: force)));
            var pairs = new List<Found>();
            var stored = new HashSet<string>();
            var changes = 0;
            TeamMatcher.Team2 Key(PsEvent e) => new(e.League, e.Home, e.Away, e.StartTime.ToUniversalTime());
            static TeamMatcher.Team2 FeedKey(FeedMatch m) => new(m.League, m.Home, m.Away, m.KickoffUtc);

            // Strana po strana: na Starteru je razmak minut, pa se kvote upisuju i proveravaju čim stignu.
            while (sharp.NeedsMore(until) || mozzart.NeedsMore(until))
            {
                await Task.WhenAll(new[] { sharp, mozzart }.Where(x => x.NeedsMore(until)).Select(x => FetchPageAsync(x, sport, s, ct)));
                var moz = TeamMatcher.Pair(sharp.Events, Key, mozzart.Events, Key, sport.MaxTimeDiff, sport.People).ToDictionary(p => p.A, p => p.B);
                var other = extra.Select(x => (x.Feed, Pairs: TeamMatcher.Pair(sharp.Events, Key, x.Matches, FeedKey, sport.MaxTimeDiff, sport.People).ToDictionary(p => p.A, p => p.B))).ToList();
                pairs = sharp.Events.Where(e => moz.ContainsKey(e) || other.Any(o => o.Pairs.ContainsKey(e)))
                    .Select(e => new Found(e, moz.GetValueOrDefault(e), other.Where(o => o.Pairs.ContainsKey(e)).ToDictionary(o => o.Feed, o => o.Pairs[e]))).ToList();
                _lastSharp[sport] = sharp.Events.ToList();
                // Kandidat za tip, a ponuda dodatne kladionice nije sveža: kladionica je ponovo preuzima u svom workeru, ovaj krug ne čeka.
                await RequestRechecksAsync(db, sport, s, pairs, extra, force, ct);
                // Ponovo samo kad je nešto novo upareno (nova strana kvota)
                changes += await StoreAsync(db, sport, s, pairs.Where(p => stored.Add($"{p.Sharp.EventId}|{p.Mozzart?.EventId}|{string.Join(',', p.Extra.Values.Select(x => x.Id))}")).ToList(), started, force, ct);
                await onPage(sport, started);
            }

            // Sledeće preuzimanje: odmah ako neki zajednički meč uskoro počinje, inače tek kad uđe u period.
            var now = Now;
            var first = pairs.Select(p => p.Sharp.StartTime.ToUniversalTime()).Where(t => t > now).DefaultIfEmpty(DateTime.MaxValue).Min();
            var horizon = new[] { first, sharp.CoveredUntil, mozzart.CoveredUntil }.Min();
            DateTime Due(TimeSpan w) => horizon > now + MaxIdle + w ? now + MaxIdle : horizon - w;
            var next = Due(window);
            if (wide) state.NextWideUtc = Due(early) is var d && d > started + WideInterval ? d : started + WideInterval;
            if (s.EarlyStats && state.NextWideUtc < next) next = state.NextWideUtc;
            state.NextDueUtc = next > now ? next : now;
            if (sport.MinInterval is { } gap && state.NextDueUtc < started + gap) state.NextDueUtc = started + gap;
            state.LastFetchUtc = started;
            state.Active = true;
            state.Error = null;
            var onFeeds = string.Join(", ", feeds.Select(f => (f.Name, Count: pairs.Count(p => p.Extra.ContainsKey(f)))).Where(x => x.Count > 0).Select(x => $"{x.Count} na {x.Name}-u"));
            return $"{sport.Name}: {sharp.Calls + mozzart.Calls} poziva, {pairs.Count} zajedničkih mečeva{(onFeeds != "" ? $" ({onFeeds})" : "")}, {changes} promena"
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
    /// <summary>Do sada preuzete strane jedne kladionice, poređane po početku meča.</summary>
    class Listing(string book, int maxPages)
    {
        public string Book => book;
        public List<PsEvent> Events { get; private set; } = [];
        public int Calls { get; private set; }
        /// <summary>Bez ijedne strane (kladionica se za ovaj sport ne preuzima) ne ograničava ništa.</summary>
        public DateTime CoveredUntil { get; private set; } = maxPages == 0 ? DateTime.MaxValue : DateTime.MinValue;

        public void Add(PsPage r)
        {
            Calls++;
            var list = r.Events ?? [];
            Events = Events.Concat(list).DistinctBy(x => x.EventId).ToList();
            CoveredUntil = !r.HasNextPage || list.Count == 0 ? DateTime.MaxValue : list.Max(e => e.StartTime.ToUniversalTime());
        }

        public bool NeedsMore(DateTime until) => CoveredUntil <= until && Calls < maxPages;
    }

    /// <summary>bet365 je na PulseScore-u pod /api/v3/bet365, ostale kladionice pod /api/{kladionica}.</summary>
    static string BookPath(string book) => book == Bet365Key ? "v3/bet365" : book;

    /// <summary>Stoni tenis i bet365 rezultati uživo se preskaču kad je potrošeno više od proseka za protekli deo meseca (uz 5% rezerve).</summary>
    public async Task<bool> OverBudgetAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        var now = Now;
        var start = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var part = (now - start) / (start.AddMonths(1) - start);
        return await CallsThisMonthAsync(db, ct) >= s.PulseMonthlyCalls * part * 0.95;
    }
    static readonly TimeSpan SaveCallsRetry = TimeSpan.FromMinutes(30);

    /// <summary>bet365 poziv van preuzimanja kvota (Bet365LiveWorker), sa istim brojanjem poziva i razmakom od minut; null za 404.</summary>
    public Task<T?> Bet365Async<T>(string path, AppSettings s, CancellationToken ct) where T : class => GetAsync<T>(Bet365Key, $"/api/{BookPath(Bet365Key)}{path}", s, ct);

    async Task FetchPageAsync(Listing x, Sport sport, AppSettings s, CancellationToken ct) =>
        x.Add(await GetAsync<PsPage>(x.Book, $"/api/{BookPath(x.Book)}/{sport.Path}/events?page={x.Calls + 1}&limit={PageSize}", s, ct)
            ?? throw new InvalidDataException("prazan odgovor"));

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

    static string MatchIdOf(Sport sport, PsEvent e) => Prefix + (sport.SharpBook == SharpKey ? "" : sport.SharpBook + "-") + e.EventId;

    /// <summary>
    /// Za svaku dodatnu kladionicu čija je ponuda sporta starija od RecheckAge: ako neki upareni meč u poslednjih AlertWindowHours
    /// ima kandidata (Candidate), kladionici se javi da sport ponovo preuzme (OddsFeed.RequestRecheck).
    /// </summary>
    async Task RequestRechecksAsync(AppDbContext db, Sport sport, AppSettings s, List<Found> pairs, List<(OddsFeed Feed, List<FeedMatch> Matches)> extra, bool force, CancellationToken ct)
    {
        if (!sport.Recheck) return;
        var now = Now;
        var soon = pairs.Where(p => p.Extra.Count > 0 && p.Sharp.Live != true && p.Sharp.StartTime.ToUniversalTime() > now + ValueSignals.MinBeforeKickoff
            && p.Sharp.StartTime.ToUniversalTime() <= now.AddHours(s.AlertWindowHours)).ToList();
        if (soon.Count == 0) return;
        var stale = extra.Select((x, i) => (x.Feed, i)).Where(x => x.Feed.Enabled && (x.Feed.InHours || force) && now >= x.Feed.BlockedUntilUtc
            && x.Feed.LastFetchUtc(sport) is { } at && now - at >= RecheckAge
            && !(_rechecked.TryGetValue((x.Feed.Key, sport), out var last) && now - last < RecheckAge)).ToList();
        if (stale.Count == 0) return;

        var ids = soon.Select(p => MatchIdOf(sport, p.Sharp)).ToList();
        var opening = (await db.OddsCurrent.AsNoTracking().Where(o => ids.Contains(o.MatchId) && o.Bookmaker == sport.SharpBook)
            .Select(o => new { o.MatchId, o.Market, o.Selection, o.OpeningPrice }).ToListAsync(ct))
            .ToDictionary(o => (o.MatchId, o.Market, o.Selection), o => o.OpeningPrice);
        foreach (var (feed, _) in stale)
        {
            var why = soon.Where(p => p.Extra.ContainsKey(feed)).Select(p => Candidate(sport, s, p, p.Extra[feed], opening, now)).FirstOrDefault(w => w is not null);
            if (why is null) continue;
            _rechecked[(feed.Key, sport)] = now;
            feed.RequestRecheck(sport, why);
        }
    }

    /// <summary>
    /// Upis ponude koju je kladionica sama ponovo preuzela: uparuje se sa poslednjim Pinnacle spiskom sporta i upisuju se samo njene kvote
    /// (Pinnacle i Mozzart ostaju kakvi su), samo za mečeve koji već postoje. Vraća broj promena, ili null kad za sport još nema Pinnacle spiska.
    /// </summary>
    public async Task<int?> StoreFeedAsync(AppDbContext db, OddsFeed feed, Sport sport, AppSettings s, List<FeedMatch> matches, CancellationToken ct)
    {
        if (!_lastSharp.TryGetValue(sport, out var events)) return null;
        await _storeLock.WaitAsync(ct);
        try
        {
            var now = Now;
            var changes = 0;
            foreach (var (e, x) in TeamMatcher.Pair(events, SharpKeyOf, matches, FeedKeyOf, sport.MaxTimeDiff, sport.People).Select(p => (p.A, p.B)))
            {
                var start = e.StartTime.ToUniversalTime();
                if (e.Live == true || start <= now || start > now.AddHours(s.LookaheadHours) || x.KickoffUtc <= now) continue;
                var id = MatchIdOf(sport, e);
                if (await db.Matches.FindAsync([id], ct) is null) continue;
                var full = start <= now.AddHours(s.AlertWindowHours) ? await feed.CompleteAsync(x, ct) : x;
                if (!Plausible(Winner(sport, e), full.Winner)) continue;
                var existing = await db.OddsCurrent.Where(o => o.MatchId == id && o.Bookmaker == feed.Key).ToListAsync(ct);
                changes += Store(db, existing, id, feed.Key, OddsFeed.Prices(sport, full, s), now, full.FetchedUtc);
                var name = await db.BookEvents.FindAsync([id, feed.Key], ct);
                if (name is null) db.BookEvents.Add(name = new BookEvent { MatchId = id, Bookmaker = feed.Key });
                (name.EventId, name.HomeTeam, name.AwayTeam, name.UpdatedUtc) = (full.Id, full.Home, full.Away, now);
            }
            await db.SaveChangesAsync(ct);
            return changes;
        }
        finally { _storeLock.Release(); }
    }

    /// <summary>Opis kandidata za tip (domaća kvota blizu granice, ili pad Pinnacle-a dok je iznad fer), ili null.</summary>
    string? Candidate(Sport sport, AppSettings s, Found p, FeedMatch fm, Dictionary<(string, string, string), decimal> opening, DateTime now)
    {
        var dom = OddsFeed.Prices(sport, fm, s).ToDictionary(x => (x.Market, x.Sel), x => x.Price);
        var id = MatchIdOf(sport, p.Sharp);
        foreach (var g in Prices(sport, p.Sharp, s, now).GroupBy(x => x.Market))
        {
            var market = g.ToList();
            if (market.Count < (g.Key == WatcherEngine.Market1X2 ? 3 : 2)) continue;
            var inv = market.Sum(x => 1m / x.Price);
            foreach (var o in market.Where(o => o.Price <= s.MaxOddsToTrack))
            {
                if (!dom.TryGetValue((o.Market, o.Sel), out var d)) continue;
                var fair = o.Price * inv;
                var ev = (d / fair - 1m) * 100m;
                if (ev >= s.MinDomesticEvPct - RecheckNearPct) return $"{p.Sharp.Home} – {p.Sharp.Away} {o.Sel} {ev:+0.0}% iznad fer";
                if (ev > 0 && opening.TryGetValue((id, o.Market, o.Sel), out var op) && op > 1m && (1m - o.Price / op) * 100m >= ValueSignals.BigDropPct)
                    return $"{p.Sharp.Home} – {p.Sharp.Away} {o.Sel} pad Pinnacle-a {(1m - o.Price / op) * 100m:0.0}%";
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- upis
    /// <summary>Pinnacle meč i isti meč kod domaćih kladionica; bar jedna od njih postoji.</summary>
    record Found(PsEvent Sharp, PsEvent? Mozzart, Dictionary<OddsFeed, FeedMatch> Extra);

    async Task<int> StoreAsync(AppDbContext db, Sport sport, AppSettings s, List<Found> pairs, DateTime now, bool anyHour, CancellationToken ct)
    {
        await _storeLock.WaitAsync(ct);
        try { return await StoreCoreAsync(db, sport, s, pairs, now, anyHour, ct); }
        finally { _storeLock.Release(); }
    }

    async Task<int> StoreCoreAsync(AppDbContext db, Sport sport, AppSettings s, List<Found> pairs, DateTime now, bool anyHour, CancellationToken ct)
    {
        // Domaća kladionica kod koje je meč već počeo ili ima sasvim drugačije kvote (verovatno drugi meč) se izostavlja.
        var usable = new List<Found>();
        foreach (var p in pairs.Where(p => p.Sharp.Live != true && p.Sharp.StartTime.ToUniversalTime() > now && p.Sharp.StartTime.ToUniversalTime() <= now.AddHours(s.LookaheadHours)))
        {
            var sharpWinner = Winner(sport, p.Sharp);
            var mozzart = p.Mozzart is { } b && b.Live != true && b.StartTime.ToUniversalTime() > now && Plausible(sharpWinner, Winner(sport, b)) ? b : null;
            var extra = new Dictionary<OddsFeed, FeedMatch>();
            // Dopuna (posebni pozivi, npr. Starbet pobednik košarke) samo u poslednjih AlertWindowHours, jer se samo tada i beleži u evidenciju.
            var soon = p.Sharp.StartTime.ToUniversalTime() <= now.AddHours(s.AlertWindowHours);
            foreach (var (feed, x) in p.Extra.Where(e => e.Value.KickoffUtc > now))
                if ((soon ? await feed.CompleteAsync(x, ct, anyHour) : x) is var full && Plausible(sharpWinner, full.Winner)) extra[feed] = full;
            if (mozzart is not null || extra.Count > 0) usable.Add(p with { Mozzart = mozzart, Extra = extra });
        }
        if (usable.Count == 0) return 0;

        var titles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var changes = 0;
        foreach (var (sharp, mozzart, extra) in usable)
        {
            // Mečevi sa bet365 osnovom imaju svoj prostor ID-ova, da se ne poklope sa PS3838.
            var id = Prefix + (sport.SharpBook == SharpKey ? "" : sport.SharpBook + "-") + sharp.EventId;
            var m = await db.Matches.FindAsync([id], ct);
            if (m is null)
                db.Matches.Add(m = new Match { Id = id, SportKey = await LeagueKeyAsync(db, titles, sport, sharp.League, ct), HomeTeam = sharp.Home, AwayTeam = sharp.Away });
            m.CommenceTimeUtc = sharp.StartTime.ToUniversalTime();
            m.LastSeenUtc = now;

            var existing = await db.OddsCurrent.Where(o => o.MatchId == m.Id && (o.Bookmaker == sport.SharpBook || DomesticKeys.Contains(o.Bookmaker))).ToListAsync(ct);
            var names = await db.BookEvents.Where(e => e.MatchId == m.Id).ToListAsync(ct);
            void Name(string book, string eventId, string home, string away)
            {
                var e = names.FirstOrDefault(x => x.Bookmaker == book);
                if (e is null) db.BookEvents.Add(e = new BookEvent { MatchId = m.Id, Bookmaker = book });
                (e.EventId, e.HomeTeam, e.AwayTeam, e.UpdatedUtc) = (eventId, home, away, now);
            }
            if (mozzart is not null) Name(MozzartKey, mozzart.EventId, mozzart.Home, mozzart.Away);
            foreach (var (feed, x) in extra) Name(feed.Key, x.Id, x.Home, x.Away);
            changes += Store(db, existing, m.Id, sport.SharpBook, Prices(sport, sharp, s, now), now, Now);
            if (mozzart is not null) changes += Store(db, existing, m.Id, MozzartKey, Prices(sport, mozzart, s, now), now, Now);
            // Ponuda dodatnih kladionica je iz poslednjeg preuzimanja (najviše FeedMaxAge stara) i važi kao viđena sada, zajedno sa Pinnacle kvotom.
            foreach (var (feed, x) in extra) changes += Store(db, existing, m.Id, feed.Key, OddsFeed.Prices(sport, x, s), now, x.FetchedUtc);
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

    static int Store(AppDbContext db, List<OddsCurrent> existing, string matchId, string book,
        IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> prices, DateTime now, DateTime fetched)
    {
        var changes = 0;
        foreach (var (market, sel, point, price) in prices)
        {
            var cur = existing.FirstOrDefault(o => o.Bookmaker == book && o.Market == market && o.Selection == sel);
            if (cur is null)
                db.OddsCurrent.Add(cur = new OddsCurrent { MatchId = matchId, Bookmaker = book, Market = market, Selection = sel, OpeningPrice = price, OpeningUtc = now });
            cur.LastSeenUtc = now;
            cur.FetchedUtc = fetched;
            cur.Point = point;
            if (cur.Price == price) continue;
            cur.Price = price;
            cur.UpdatedUtc = now;
            db.OddsSnapshots.Add(new OddsSnapshot { MatchId = matchId, Bookmaker = book, Market = market, Selection = sel, Point = point, Price = price, CapturedUtc = now });
            changes++;
        }
        return changes;
    }

    /// <summary>Samo tržišta na kojima su svi ishodi otvoreni; kvote koje kladionica dugo nije potvrdila se ne uzimaju.</summary>
    static IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> Prices(Sport sport, PsEvent e, AppSettings s, DateTime now)
    {
        if (e.UpdatedAt?.ToUniversalTime() < now - MaxAge) yield break;
        if (!sport.ThreeWay)
        {
            if (Winner(sport, e) is not { } w) yield break;
            yield return (WatcherEngine.MarketWinner, "1", null, w[0]);
            yield return (WatcherEngine.MarketWinner, "2", null, w[1]);
            yield break;
        }
        // Podešavanja 1/X/2 i golova važe samo za fudbal; hokej ima samo 1/X/2.
        if ((sport != Sport.Football || s.Track1X2) && Winner(sport, e) is { } r)
        {
            yield return (WatcherEngine.Market1X2, "1", null, r[0]);
            yield return (WatcherEngine.Market1X2, "X", null, r[1]);
            yield return (WatcherEngine.Market1X2, "2", null, r[2]);
        }
        if (sport == Sport.Football && s.TrackGoals && Open(e, "OVER_UNDER", s.GoalsLine, sport.Period, "UNDER", "OVER") is { } g)
        {
            yield return (WatcherEngine.MarketGoals, "U", s.GoalsLine, g[0]);
            yield return (WatcherEngine.MarketGoals, "O", s.GoalsLine, g[1]);
        }
    }

    /// <summary>Bez nerešenog se uzima samo tržište koje ga ni nema (Mozzart za košarku ima i 1/X/2 bez produžetaka).</summary>
    static decimal[]? Winner(Sport sport, PsEvent e) => sport.ThreeWay
        ? Open(e, "MATCH_RESULT", null, sport.Period, "HOME", "DRAW", "AWAY")
        : Open(e with { Markets = e.Markets?.Where(m => m.Selections?.Any(x => x.CanonicalOutcome == "DRAW") != true).ToList() }, "MATCH_RESULT", null, sport.Period, "HOME", "AWAY");

    static decimal[]? Open(PsEvent e, string market, decimal? line, string period, params string[] outcomes)
    {
        foreach (var m in e.Markets ?? [])
        {
            if (m.CanonicalMarket != market || m.Period != period || m.IsActive == false || (line is not null && m.Line != line)) continue;
            var odds = outcomes.Select(o => m.Selections?.FirstOrDefault(x => x.CanonicalOutcome == o && x.IsActive != false)?.Odds ?? 0m).ToArray();
            if (odds.All(o => o > 1m)) return odds.Select(o => Math.Round(o, 3)).ToArray();
        }
        return null;
    }

    static bool Plausible(decimal[]? x, decimal[]? y)
    {
        if (x is null || y is null || x.Length != y.Length) return true;
        var (sx, sy) = (x.Sum(o => 1m / o), y.Sum(o => 1m / o));
        return x.Zip(y).All(z => Math.Abs(1m / z.First / sx - 1m / z.Second / sy) <= MaxProbabilityGap);
    }

    // ---------------------------------------------------------------- rezultat
}
