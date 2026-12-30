using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Šta Statistika piše uz opkladu na čekanju čiji je meč počeo; Live je true dok stiže rezultat uživo.</summary>
public record LiveView(string Text, bool Live);

/// <summary>
/// Na svaki minut, za opklade na čekanju čiji je meč počeo: rezultat uživo za Statistiku, a čim se meč završi i upis ishoda,
/// bez čekanja obračuna u ciklusu (ValueBetService, tek 1 h 50 min posle početka i ne noću).
/// LiveScore je besplatan i bez ključa (isti kao za konačne rezultate, ResultsService), a jedan zahtev daje sve mečeve sporta za taj dan.
/// Zahtev ide samo dok postoji takva opklada. Slabije lige LiveScore često ne prati uživo; tada se ishod upiše kad on unese rezultat.
/// </summary>
public class LiveScoresWorker(IDbContextFactory<AppDbContext> dbf, ResultsService results, WatcherState state, TimeProvider clock, ILogger<LiveScoresWorker> log) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>Koliko posle početka se meč smatra mogućim da je još u toku (košarka sa produžecima, prekidi).</summary>
    static readonly TimeSpan MaxDuration = TimeSpan.FromHours(4);

    /// <summary>Prikaz po ID-u meča, za opklade na čekanju čiji je meč počeo.</summary>
    public IReadOnlyDictionary<string, LiveView> Current { get; private set; } = new Dictionary<string, LiveView>();

    readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Da li je osvežavanje na dugme još u toku.</summary>
    public RefreshTracker Refresh { get; } = new(clock);

    /// <summary>Dugme „Osveži rezultate uživo“: odmah, bez čekanja minuta.</summary>
    public void RefreshNow()
    {
        Refresh.Request();
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var covered = Refresh.Begin();
            try { await UpdateAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning("Rezultati uživo: {Message}", ex.Message); }
            finally { Refresh.End(covered); }

            try { await _wake.WaitAsync(Every, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    async Task UpdateAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var from = now - MaxDuration;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var bets = await db.ValueBets.Where(v => v.Result == BetResult.Pending && v.CommenceTimeUtc <= now && v.CommenceTimeUtc >= from).ToListAsync(ct);

        var view = new Dictionary<string, LiveView>();
        foreach (var g in bets.GroupBy(v => (Sport: Sport.Of(v.SportKey), Day: DateOnly.FromDateTime(v.CommenceTimeUtc))))
        {
            if (!g.Key.Sport.HasResults)
            {
                foreach (var v in g) view[v.MatchId] = new("u toku · ishod stiže sa bet365 posle meča", false);
                continue;
            }
            Dictionary<string, MatchState> states;
            // Greška jednog sporta ne briše ostale; njegovi mečevi samo ovaj put nemaju stanje.
            try { states = await results.StatesAsync(g.Key.Sport, g.Key.Day, g, Every - TimeSpan.FromSeconds(5), ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Rezultati uživo, {Sport}: {Message}", g.Key.Sport.Name, ex.Message);
                continue;
            }

            foreach (var v in g)
            {
                if (!states.TryGetValue(v.MatchId, out var m)) { view[v.MatchId] = new("u toku · nije nađen na LiveScore-u", false); continue; }
                if (m.Final is { } f)
                {
                    // Završen: ishod odmah, isto kao u ValueBetService.
                    (v.HomeScore, v.AwayScore) = f;
                    v.Result = ValueBetService.Outcome(v, f.Home, f.Away);
                    v.SettledUtc = now;
                    continue;
                }
                view[v.MatchId] = m switch
                {
                    { Live: { } l } => new($"uživo {l.Home}:{l.Away}" + (l.Status is { Length: > 0 } st ? $" · {st}" : ""), true),
                    { Phase: 0 } => new("u toku · nema rezultata uživo", false),
                    { Phase: >= 3 } => new("odložen ili prekinut", false),
                    _ => new("u toku", false),
                };
            }
        }
        var settled = db.ChangeTracker.Entries<ValueBet>().Count(e => e.State == EntityState.Modified);
        if (settled > 0)
        {
            await db.SaveChangesAsync(ct);
            state.Add($"Statistika: {settled} obračunato čim su mečevi završeni.");
        }
        Current = view;
    }
}
