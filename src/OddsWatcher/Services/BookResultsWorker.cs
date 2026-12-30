using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Rezultati sa sajtova MaxBet-a i Starbet-a (OddsFeed.ResultsAsync): jedan poziv po kladionici daje sve mečeve jednog dana, besplatno, kroz isti tunel.
/// Pokrivaju i slabije lige koje LiveScore nema (rumunska, izraelska, islandska košarka…). Zove se SAMO na dugme u Statistici (RefreshNow),
/// i to za dane sa opkladom na čekanju čiji je meč počeo ili ishodom bez rezultata meča (ručno upisan ili poništen) iz poslednjih RecheckFor:
/// po jedan poziv po kladionici i danu.
/// Konačan ishod se upisuje čim ga ijedna kladionica javi; Starbet daje i rezultat uživo.
/// </summary>
public class BookResultsWorker(IDbContextFactory<AppDbContext> dbf, IEnumerable<OddsFeed> feeds, SettingsCache settings, WatcherState state,
    TimeProvider clock, ILogger<BookResultsWorker> log) : BackgroundService
{
    static readonly TimeSpan PendingFor = TimeSpan.FromDays(3), RecheckFor = TimeSpan.FromDays(7);

    readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Rezultat uživo po ID-u meča, za opklade na čekanju (samo Starbet ga daje).</summary>
    public IReadOnlyDictionary<string, LiveView> Current { get; private set; } = new Dictionary<string, LiveView>();

    /// <summary>Da li je osvežavanje na dugme još u toku.</summary>
    public RefreshTracker Refresh { get; } = new(clock);

    /// <summary>Dugme „Osveži rezultate“ u Statistici: jedini način da se pozovu MaxBet i Starbet rezultati.</summary>
    public void RefreshNow()
    {
        Refresh.Request();
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    DateOnly Today() => DateOnly.FromDateTime(TimeHelper.ToLocal(clock.GetUtcNow().UtcDateTime, TimeHelper.Zone(settings.Get().TimeZoneId)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await _wake.WaitAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }

            var covered = Refresh.Begin();
            try { await UpdateAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning("Rezultati MaxBet/Starbet: {Message}", ex.Message); }
            finally { Refresh.End(covered); }
        }
    }

    async Task UpdateAsync(CancellationToken ct)
    {
        var active = feeds.Where(f => f.Enabled).ToList();
        if (active.Count == 0) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var (pendingFrom, recheckFrom) = (now - PendingFor, now - RecheckFor);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var bets = await db.ValueBets.Where(v => v.CommenceTimeUtc <= now
            && (v.Result == BetResult.Pending && v.CommenceTimeUtc >= pendingFrom || v.Result != BetResult.Pending && v.HomeScore == null && v.CommenceTimeUtc >= recheckFrom))
            .ToListAsync(ct);
        if (bets.Count == 0) { Current = new Dictionary<string, LiveView>(); return; }

        var tz = TimeHelper.Zone(settings.Get().TimeZoneId);
        var today = Today();
        var views = new Dictionary<string, LiveView>();
        var changed = 0;
        foreach (var day in bets.GroupBy(v => DateOnly.FromDateTime(TimeHelper.ToLocal(v.CommenceTimeUtc, tz))))
        {
            // Po kladionici: rezultat koji jedna nema, može da ima druga.
            var results = new List<BookResult>();
            foreach (var feed in active)
                results.AddRange(await DayAsync(feed, day.Key, ct));

            foreach (var g in day.GroupBy(v => Sport.Of(v.SportKey)))
            {
                var byMatch = Match(g.Key, g.ToList(), results.Where(r => r.Sport == g.Key).ToList());
                foreach (var v in g)
                {
                    if (!byMatch.TryGetValue(v.MatchId, out var found)) continue;
                    if (found.FirstOrDefault(r => r.Final is not null) is { Final: { } f } r)
                    {
                        var before = v.Result;
                        (v.HomeScore, v.AwayScore) = f;
                        v.Result = ValueBetService.Outcome(v, f.Home, f.Away);
                        v.SettledUtc = now;
                        changed++;
                        if (before != BetResult.Pending && before != v.Result)
                            state.Add($"Statistika: {v.HomeTeam} – {v.AwayTeam} ({PulseScoreService.BookName(v.DomesticBookmaker)}) je bilo {Label(before)}, po {r.Book} rezultatu {f.Home}:{f.Away} je {Label(v.Result)}.");
                    }
                    else if (v.Result == BetResult.Pending && found.FirstOrDefault(r => r.Live is not null) is { Live: { } l } live)
                        views[v.MatchId] = new($"uživo {l} ({live.Book}, {TimeHelper.ToLocal(now, tz):HH:mm})", true);
                }
            }
        }
        if (changed > 0)
        {
            await db.SaveChangesAsync(ct);
            state.Add($"Statistika: {changed} obračunato po rezultatima MaxBet-a i Starbet-a.");
        }
        Current = views;
    }

    async Task<List<BookResult>> DayAsync(OddsFeed feed, DateOnly day, CancellationToken ct)
    {
        try { return await feed.ResultsAsync(day, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Npr. ugašen računar sa tunelom: ovaj put bez te kladionice.
            state.Add($"Rezultati {feed.Name} za {day:dd.MM.}: {ex.Message}");
            return [];
        }
    }

    /// <summary>Isto uparivanje kao za LiveScore (ResultsService): po imenima i vremenu, a ako ne uspe, isto vreme i jedan tim praktično istog imena.</summary>
    static Dictionary<string, List<BookResult>> Match(Sport sport, List<ValueBet> bets, List<BookResult> results)
    {
        var map = new Dictionary<string, List<BookResult>>();
        static TeamMatcher.Team2 Key(ValueBet b) => new(b.League, b.HomeTeam, b.AwayTeam, b.CommenceTimeUtc);
        static TeamMatcher.Team2 RKey(BookResult r) => new(r.League, r.Home, r.Away, r.Start);
        var matches = bets.DistinctBy(b => b.MatchId).ToList();
        foreach (var book in results.GroupBy(r => r.Book))
        {
            var items = book.ToList();
            var pairs = TeamMatcher.Pair(matches, Key, items, RKey, sport.MaxTimeDiff, sport.People);
            if (!sport.People)
            {
                var free = items.Except(pairs.Select(p => p.B)).ToList();
                foreach (var m in matches.Except(pairs.Select(p => p.A)).ToList())
                    if (free.Where(i => TeamMatcher.SharesTeam(Key(m), RKey(i), sport.MaxTimeDiff)).Take(2).ToList() is [var only]) pairs.Add((m, only));
            }
            foreach (var (b, r) in pairs) (map.TryGetValue(b.MatchId, out var l) ? l : map[b.MatchId] = []).Add(r);
        }
        return map;
    }

    static string Label(BetResult r) => r switch { BetResult.Won => "prošlo", BetResult.Lost => "palo", BetResult.Void => "poništeno", _ => "na čekanju" };
}
