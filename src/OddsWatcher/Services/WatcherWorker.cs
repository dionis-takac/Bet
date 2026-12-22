using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Pozadinski servis: ciklus na svakih PollIntervalMinutes (podrazumevano 5 min).</summary>
public class WatcherWorker(
    IDbContextFactory<AppDbContext> dbf,
    WatcherEngine engine,
    WatcherState state,
    TimeProvider clock,
    ILogger<WatcherWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Kratka pauza da se web server podigne
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        var manual = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            int intervalMin;
            await using (var db = await dbf.CreateDbContextAsync(stoppingToken))
                intervalMin = Math.Max(1, (await db.Settings.AsNoTracking().SingleAsync(stoppingToken)).PollIntervalMinutes);

            state.Running = true;
            try
            {
                var summary = await engine.RunCycleAsync(manual, stoppingToken);
                state.LastCycleSummary = summary;
                state.Add((manual ? "[ručno] " : "") + summary);
                log.LogInformation("Ciklus: {Summary}", summary);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                state.LastCycleSummary = "Greška: " + ex.Message;
                state.Add("Greška u ciklusu: " + ex.Message);
                log.LogError(ex, "Greška u ciklusu");
            }
            finally
            {
                state.Running = false;
                state.LastCycleUtc = clock.GetUtcNow().UtcDateTime;
            }

            // Poravnaj na sledeći "okrugli" termin (npr. :00, :05, :10…)
            var now = clock.GetUtcNow().UtcDateTime;
            var step = TimeSpan.FromMinutes(intervalMin);
            var next = new DateTime(now.Ticks - now.Ticks % step.Ticks + step.Ticks, DateTimeKind.Utc).AddSeconds(5);
            state.NextCycleUtc = next;
            try { manual = await state.WaitForTriggerAsync(next - now, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
