using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Rezultat uživo za opklade na čekanju čiji je meč u toku, na svaki minut, za prikaz u statistici.
/// LiveScore je besplatan i bez ključa (isti kao za konačne rezultate, ResultsService), a jedan zahtev daje sve mečeve sporta za taj dan.
/// Zahtev ide samo dok postoji takva opklada; konačan ishod i dalje upisuje ValueBetService.
/// </summary>
public class LiveScoresWorker(IDbContextFactory<AppDbContext> dbf, ResultsService results, TimeProvider clock, ILogger<LiveScoresWorker> log) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>Koliko posle početka se meč smatra mogućim da je još u toku (košarka sa produžecima, prekidi).</summary>
    static readonly TimeSpan MaxDuration = TimeSpan.FromHours(4);

    /// <summary>Trenutni rezultat po ID-u meča; meča nema dok ne počne i čim se završi.</summary>
    public IReadOnlyDictionary<string, LiveScore> Current { get; private set; } = new Dictionary<string, LiveScore>();
    public DateTime? UpdatedUtc { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await UpdateAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning("Rezultati uživo: {Message}", ex.Message); }

            try { await Task.Delay(Every, clock, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    async Task UpdateAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var from = now - MaxDuration;
        List<ValueBet> bets;
        await using (var db = await dbf.CreateDbContextAsync(ct))
            bets = await db.ValueBets.AsNoTracking()
                .Where(v => v.Result == BetResult.Pending && v.CommenceTimeUtc <= now && v.CommenceTimeUtc >= from).ToListAsync(ct);

        var live = new Dictionary<string, LiveScore>();
        foreach (var g in bets.GroupBy(v => (Sport: Sport.Of(v.SportKey), Day: DateOnly.FromDateTime(v.CommenceTimeUtc))))
        {
            // Greška jednog sporta ne briše ostale; njegovi mečevi samo ovaj put nemaju rezultat uživo.
            try
            {
                foreach (var (id, score) in await results.LiveAsync(g.Key.Sport, g.Key.Day, g, Every - TimeSpan.FromSeconds(5), ct))
                    live[id] = score;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning("Rezultati uživo, {Sport}: {Message}", g.Key.Sport.Name, ex.Message); }
        }
        Current = live;
        UpdatedUtc = now;
    }
}
