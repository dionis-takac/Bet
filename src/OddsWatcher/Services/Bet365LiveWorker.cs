using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Rezultat uživo i konačan ishod sa bet365 (PulseScore), samo za opklade na čekanju čiji meč LiveScore ne prati uživo
/// (npr. rumunska košarka, stoni tenis). Meč se jednom traži među mečevima uživo tog sporta (/live-events?sport=, najviše 3 strane),
/// zatim se čita samo on (/live-events/events/{id}) na PollEvery ili na dugme, a kad više nije u toku, jednom njegov rezultat (/results/events/{id}).
/// Troši PulseScore pozive (bet365 1 u minutu), pa se preskače kad potrošnja ide iznad proseka za taj deo meseca; radi i u noćnoj pauzi.
/// </summary>
public class Bet365LiveWorker(IDbContextFactory<AppDbContext> dbf, PulseScoreService pulse, LiveScoresWorker liveScores, WatcherState state,
    TimeProvider clock, ILogger<Bet365LiveWorker> log) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>Koliko često se čita jedan meč; na bet365 je 1 poziv u minutu za sve, pa više mečeva odjednom ide redom.</summary>
    static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(10);
    /// <summary>Meč koji nije nađen među mečevima uživo traži se ponovo tek posle ovoliko (sport po sport).</summary>
    static readonly TimeSpan DiscoverEvery = TimeSpan.FromMinutes(10);
    static readonly TimeSpan MaxDuration = TimeSpan.FromHours(4);
    const int MaxDiscoverPages = 3;
    /// <summary>Meč koji bet365 nema traži se najviše ovoliko puta (svaki put do MaxDiscoverPages poziva).</summary>
    const int MaxDiscoverTries = 3;

    record Stat(string? Name, string? Home, string? Away);
    record Info([property: JsonPropertyName("SS")] string? Score, List<Stat>? Stats);
    record Clock(string? Period, string? PeriodId, string? Phase, int? Minute, int? MinutesLeftInPeriod, int? SecondsLeftInMinute);
    record LiveEvent(string EventId, string? Home, string? Away, string? League, Clock? MatchClock, Info? MoreInfo);
    record LivePage(bool HasNextPage, List<LiveEvent>? Events);
    record One(LiveEvent? Data);

    readonly Dictionary<string, string> _events = [];        // ID meča -> bet365 eventId
    readonly Dictionary<Sport, DateTime> _discovered = [];
    readonly Dictionary<string, DateTime> _polled = [];
    readonly Dictionary<string, int> _tries = [];

    /// <summary>Prikaz po ID-u meča; ima prednost pred LiveScoresWorker-om, jer postoji samo kad LiveScore nema rezultat uživo.</summary>
    public IReadOnlyDictionary<string, LiveView> Current => _views;
    Dictionary<string, LiveView> _views = [];

    readonly SemaphoreSlim _wake = new(0, 1);
    volatile bool _force;

    /// <summary>Dugme „Osveži rezultate uživo“: odmah čita sve takve mečeve, bez čekanja PollEvery (troši po poziv za svaki).</summary>
    public void RefreshNow()
    {
        _force = true;
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var force = _force;
            _force = false;
            try { await UpdateAsync(force, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning("bet365 rezultati: {Message}", ex.Message); }

            try { await _wake.WaitAsync(Every, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    async Task UpdateAsync(bool force, CancellationToken ct)
    {
        if (!pulse.IsConfigured) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var from = now - MaxDuration;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var bets = await db.ValueBets.Where(v => v.Result == BetResult.Pending && v.CommenceTimeUtc <= now && v.CommenceTimeUtc >= from).ToListAsync(ct);
        // Samo mečevi za koje LiveScore nema rezultat uživo (nema ga, nije nađen ili ga ne prati); jedna provera po meču.
        var need = bets.Where(v => liveScores.Current.TryGetValue(v.MatchId, out var l) && !l.Live).DistinctBy(v => v.MatchId).ToList();
        var views = _views.Where(x => need.Any(v => v.MatchId == x.Key)).ToDictionary(x => x.Key, x => x.Value);
        if (need.Count == 0) { _views = views; return; }

        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        if (await pulse.OverBudgetAsync(db, s, ct))
        {
            foreach (var v in need) views.TryAdd(v.MatchId, new("u toku · bet365 preskočen, pozivi se čuvaju za Mozzart", false));
            _views = views;
            return;
        }

        foreach (var g in need.Where(v => !_events.ContainsKey(v.MatchId) && _tries.GetValueOrDefault(v.MatchId) < MaxDiscoverTries).GroupBy(v => Sport.Of(v.SportKey)))
        {
            if (!force && _discovered.TryGetValue(g.Key, out var at) && now - at < DiscoverEvery) continue;
            _discovered[g.Key] = now;
            foreach (var v in g) _tries[v.MatchId] = _tries.GetValueOrDefault(v.MatchId) + 1;
            await DiscoverAsync(g.Key, g.ToList(), s, ct);
        }

        foreach (var v in need)
        {
            if (!_events.TryGetValue(v.MatchId, out var id))
            {
                views[v.MatchId] = new("u toku · nema rezultata uživo (ni na bet365)", false);
                continue;
            }
            if (!force && _polled.TryGetValue(v.MatchId, out var last) && now - last < PollEvery) continue;
            _polled[v.MatchId] = now;

            var live = (await pulse.Bet365Async<One>($"/live-events/events/{id}", s, ct))?.Data;
            if (live is not null)
            {
                views[v.MatchId] = new($"uživo {Text(live)} (bet365, {TimeHelper.ToLocal(now, TimeHelper.Zone(s.TimeZoneId)):HH:mm})", true);
                continue;
            }
            // Više nije u toku: rezultat jednom, pa se meč više ne prati.
            var done = (await pulse.Bet365Async<One>($"/results/events/{id}", s, ct))?.Data;
            _events.Remove(v.MatchId);
            if (done?.MatchClock?.Phase != "FINISHED" || Final(Sport.Of(v.SportKey), v, done) is not { } f)
            {
                views[v.MatchId] = new(done is null ? "završen na bet365, rezultat nije stigao · upiši ručno" : $"kraj {Text(done)} (bet365) · upiši ručno", false);
                continue;
            }
            foreach (var b in bets.Where(b => b.MatchId == v.MatchId))
            {
                (b.HomeScore, b.AwayScore) = f;
                b.Result = ValueBetService.Outcome(b, f.Home, f.Away);
                b.SettledUtc = now;
            }
            views.Remove(v.MatchId);
            state.Add($"Statistika: {v.HomeTeam} – {v.AwayTeam} obračunato po bet365 rezultatu {f.Home}:{f.Away}.");
        }
        await db.SaveChangesAsync(ct);
        _views = views;
        foreach (var old in _polled.Keys.Where(k => need.All(v => v.MatchId != k)).ToList()) _polled.Remove(old);
        foreach (var old in _tries.Keys.Where(k => bets.All(v => v.MatchId != k)).ToList()) _tries.Remove(old);
    }

    /// <summary>Mečevi uživo tog sporta, strana po strana dok se ne nađu svi ili do MaxDiscoverPages; vreme početka bet365 ne daje, pa se poredi samo po imenima.</summary>
    async Task DiscoverAsync(Sport sport, List<ValueBet> bets, AppSettings s, CancellationToken ct)
    {
        var missing = bets;
        for (var page = 1; page <= MaxDiscoverPages && missing.Count > 0; page++)
        {
            var data = await pulse.Bet365Async<LivePage>($"/live-events?sport={sport.Path}&page={page}&limit=30", s, ct);
            var events = (data?.Events ?? []).Where(e => e.Home is not null && e.Away is not null).ToList();
            static TeamMatcher.Team2 Key(ValueBet b) => new(b.League, b.HomeTeam, b.AwayTeam, b.CommenceTimeUtc);
            var pairs = TeamMatcher.Pair(missing, Key, events, e => new TeamMatcher.Team2(e.League ?? "", e.Home!, e.Away!, missing[0].CommenceTimeUtc), TimeSpan.FromDays(1), sport.People);
            foreach (var (b, e) in pairs) _events[b.MatchId] = e.EventId;
            missing = missing.Where(b => !_events.ContainsKey(b.MatchId)).ToList();
            if (data?.HasNextPage != true) break;
        }
    }

    /// <summary>„59:57 · Q3 4:36“ ili „1:0 · 47'“.</summary>
    static string Text(LiveEvent e)
    {
        var score = e.MoreInfo?.Score?.Replace('-', ':') ?? "?";
        var c = e.MatchClock;
        var time = c is null ? "" : c.Minute is { } m ? $"{m}'" : c.MinutesLeftInPeriod is { } l ? $"{c.PeriodId ?? c.Period} {l}:{c.SecondsLeftInMinute ?? 0:00}" : c.PeriodId ?? c.Period ?? "";
        return time is "" or "FT" ? score : $"{score} · {time}";
    }

    /// <summary>
    /// Rezultat za opkladu, po istom pravilu kao LiveScore: košarka sa produžecima i stoni tenis po setovima (ukupan rezultat),
    /// hokej posle 60 minuta (zbir tri trećine), fudbal ukupno, osim kupova i plej-ofa, gde rezultat može da uključi produžetke.
    /// </summary>
    static (int Home, int Away)? Final(Sport sport, ValueBet v, LiveEvent e)
    {
        if (sport == Sport.Hockey)
        {
            var periods = new[] { "1", "2", "3" }.Select(n => e.MoreInfo?.Stats?.FirstOrDefault(x => x.Name == n)).ToList();
            if (periods.Any(p => !int.TryParse(p?.Home, out _) || !int.TryParse(p?.Away, out _))) return null;
            return (periods.Sum(p => int.Parse(p!.Home!)), periods.Sum(p => int.Parse(p!.Away!)));
        }
        if (sport == Sport.Football && Knockout.IsMatch(v.League)) return null;
        return e.MoreInfo?.Score?.Split('-') is [var h, var a] && int.TryParse(h, out var x) && int.TryParse(a, out var y) ? (x, y) : null;
    }

    static readonly System.Text.RegularExpressions.Regex Knockout =
        new(@"\b(cup|kup|copa|coupe|pokal|coppa|ta[cç]a|trophy|play-?offs?|final)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
