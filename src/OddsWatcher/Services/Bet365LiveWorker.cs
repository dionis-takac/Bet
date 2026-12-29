using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Rezultat uživo i konačan ishod sa bet365 (PulseScore), samo za opklade na čekanju čiji meč LiveScore ne prati uživo
/// (npr. rumunska košarka, stoni tenis). Na PollEvery (ili na dugme) se po sportu čita lista mečeva uživo (/live-events?sport=,
/// 30 po pozivu, najviše MaxPages strana), pa jedan poziv daje rezultat za sve tvoje mečeve tog sporta sa te strane.
/// Meč koji je bio u listi, a više nije, završen je: tada se jednom čita njegov rezultat (/results/events/{id}).
/// Troši PulseScore pozive (bet365 1 u minutu), pa se preskače kad potrošnja ide iznad proseka za taj deo meseca; radi i u noćnoj pauzi.
/// </summary>
public class Bet365LiveWorker(IDbContextFactory<AppDbContext> dbf, PulseScoreService pulse, LiveScoresWorker liveScores, WatcherState state,
    TimeProvider clock, ILogger<Bet365LiveWorker> log) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>Koliko često se čita lista mečeva uživo jednog sporta.</summary>
    static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(10);
    static readonly TimeSpan MaxDuration = TimeSpan.FromHours(4);
    /// <summary>Najviše strana (po 30 mečeva) liste jednog sporta u jednom čitanju.</summary>
    const int MaxPages = 3;

    record Stat(string? Name, string? Home, string? Away);
    record Info([property: JsonPropertyName("SS")] string? Score, List<Stat>? Stats);
    record Clock(string? Period, string? PeriodId, string? Phase, int? Minute, int? MinutesLeftInPeriod, int? SecondsLeftInMinute);
    record LiveEvent(string EventId, string? Home, string? Away, string? League, Clock? MatchClock, Info? MoreInfo);
    record LivePage(bool HasNextPage, List<LiveEvent>? Events);
    record One(LiveEvent? Data);

    /// <summary>ID meča -> bet365 eventId, za mečeve koji su bili u listi uživo.</summary>
    readonly Dictionary<string, string> _events = [];
    readonly Dictionary<Sport, DateTime> _polled = [];

    /// <summary>Prikaz po ID-u meča; ima prednost pred LiveScoresWorker-om, jer postoji samo kad LiveScore nema rezultat uživo. Puni se sport po sport.</summary>
    public IReadOnlyDictionary<string, LiveView> Current => _views;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, LiveView> _views = new();

    readonly SemaphoreSlim _wake = new(0, 1);
    volatile bool _force;

    /// <summary>Dugme „Osveži rezultate uživo“: odmah čita liste uživo svih takvih sportova (1–3 poziva po sportu).</summary>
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
        // Samo mečevi za koje LiveScore nema rezultat uživo (nema ga, nije nađen ili ga ne prati); jedan po meču.
        var need = bets.Where(v => liveScores.Current.TryGetValue(v.MatchId, out var l) && !l.Live).DistinctBy(v => v.MatchId).ToList();
        foreach (var old in _views.Keys.Where(k => need.All(v => v.MatchId != k)).ToList()) _views.TryRemove(old, out _);
        foreach (var old in _events.Keys.Where(k => bets.All(v => v.MatchId != k)).ToList()) _events.Remove(old);
        if (need.Count == 0) return;

        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        if (await pulse.OverBudgetAsync(db, s, ct))
        {
            foreach (var v in need) _views.TryAdd(v.MatchId, new("u toku · bet365 preskočen, pozivi se čuvaju za Mozzart", false));
            return;
        }
        var tz = TimeHelper.Zone(s.TimeZoneId);

        foreach (var g in need.GroupBy(v => Sport.Of(v.SportKey)))
        {
            if (!force && _polled.TryGetValue(g.Key, out var at) && now - at < PollEvery) continue;
            _polled[g.Key] = now;
            var seen = await ReadListAsync(g.Key, g.ToList(), s, ct);

            foreach (var v in g)
            {
                if (seen.TryGetValue(v.MatchId, out var e))
                {
                    _views[v.MatchId] = new($"uživo {Text(e)} (bet365, {TimeHelper.ToLocal(clock.GetUtcNow().UtcDateTime, tz):HH:mm})", true);
                    continue;
                }
                if (!_events.Remove(v.MatchId, out var id))
                {
                    _views[v.MatchId] = new("u toku · nema rezultata uživo (ni na bet365)", false);
                    continue;
                }
                // Bio je u listi, a više nije: završen, pa se jednom čita rezultat i meč se više ne prati.
                var done = (await pulse.Bet365Async<One>($"/results/events/{id}", s, ct))?.Data;
                if (done?.MatchClock?.Phase != "FINISHED" || Final(g.Key, v, done) is not { } f)
                {
                    _views[v.MatchId] = new(done is null ? "završen na bet365, rezultat nije stigao · upiši ručno" : $"kraj {Text(done)} (bet365) · upiši ručno", false);
                    continue;
                }
                foreach (var b in bets.Where(b => b.MatchId == v.MatchId))
                {
                    (b.HomeScore, b.AwayScore) = f;
                    b.Result = ValueBetService.Outcome(b, f.Home, f.Away);
                    b.SettledUtc = clock.GetUtcNow().UtcDateTime;
                }
                _views.TryRemove(v.MatchId, out _);
                state.Add($"Statistika: {v.HomeTeam} – {v.AwayTeam} obračunato po bet365 rezultatu {f.Home}:{f.Away}.");
            }
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Lista mečeva uživo sporta, strana po strana dok se ne nađu svi traženi ili do MaxPages. Meč koji je već bio u listi prepoznaje se
    /// po bet365 ID-u, a novi po imenima (vreme početka bet365 ovde ne daje).
    /// </summary>
    async Task<Dictionary<string, LiveEvent>> ReadListAsync(Sport sport, List<ValueBet> bets, AppSettings s, CancellationToken ct)
    {
        var seen = new Dictionary<string, LiveEvent>();
        for (var page = 1; page <= MaxPages && seen.Count < bets.Count; page++)
        {
            var data = await pulse.Bet365Async<LivePage>($"/live-events?sport={sport.Path}&page={page}&limit=30", s, ct);
            var events = (data?.Events ?? []).Where(e => e.Home is not null && e.Away is not null).ToList();
            foreach (var b in bets.Where(b => !seen.ContainsKey(b.MatchId) && _events.ContainsKey(b.MatchId)))
                if (events.FirstOrDefault(e => e.EventId == _events[b.MatchId]) is { } known) seen[b.MatchId] = known;
            var rest = bets.Where(b => !seen.ContainsKey(b.MatchId) && !_events.ContainsKey(b.MatchId)).ToList();
            if (rest.Count > 0)
            {
                static TeamMatcher.Team2 Key(ValueBet b) => new(b.League, b.HomeTeam, b.AwayTeam, b.CommenceTimeUtc);
                var at = rest[0].CommenceTimeUtc;
                foreach (var (b, e) in TeamMatcher.Pair(rest, Key, events, e => new TeamMatcher.Team2(e.League ?? "", e.Home!, e.Away!, at), TimeSpan.FromDays(1), sport.People))
                {
                    seen[b.MatchId] = e;
                    _events[b.MatchId] = e.EventId;
                }
            }
            if (data?.HasNextPage != true) break;
        }
        return seen;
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
