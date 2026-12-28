namespace OddsWatcher.Services;

/// <summary>
/// Preuzima MaxBet ponudu na svakih 5 minuta. Da saobraćaj liči na otvoren sajt, a ne na skriptu, termin se pomera
/// nasumično za do pola minuta, a sportovi se preuzimaju jedan za drugim sa par sekundi razmaka.
/// Kad Cloudflare blokira ili traži proveru, pauza raste (15, 30, 60 min) dok zahtevi ponovo ne prođu.
/// </summary>
public class MaxBetWorker(MaxBetService maxbet, WatcherState state, TimeProvider clock, ILogger<MaxBetWorker> log) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!maxbet.Enabled)
        {
            log.LogInformation("MaxBet je isključen (MaxBet:Enabled), API se ne zove");
            return;
        }
        var blocked = 0;
        string? lastError = null;
        // Bez čekanja na početku: Pinnacle preuzimanje kreće odmah i treba mu MaxBet ponuda (inače je PulseScoreService sam preuzme).

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!maxbet.InHours)
            {
                // Van dozvoljenog perioda nema nijednog zahteva; kreće par minuta posle početka, ne u sekund tačno.
                var start = maxbet.NextStartUtc().AddSeconds(Random.Shared.Next(30, 300));
                log.LogInformation("MaxBet miruje do {Start:dd.MM HH:mm} UTC", start);
                try { await Task.Delay(start - clock.GetUtcNow().UtcDateTime, clock, stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            var wait = Interval + TimeSpan.FromSeconds(Random.Shared.Next(-30, 31));
            try
            {
                var counts = new List<string>();
                foreach (var sport in Sport.All)
                {
                    if (counts.Count > 0) await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(2000, 6000)), stoppingToken);
                    counts.Add($"{sport.Icon} {(await maxbet.FetchAsync(sport, stoppingToken)).Count}");
                }
                if (blocked > 0 || lastError is not null) state.Add("MaxBet: zahtevi ponovo prolaze.");
                lastError = null;
                blocked = 0;
                log.LogInformation("MaxBet: {Counts}", string.Join("  ", counts));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (MaxBetService.BlockedException ex)
            {
                wait = Backoff[Math.Min(blocked++, Backoff.Length - 1)];
                maxbet.BlockedUntilUtc = clock.GetUtcNow().UtcDateTime + wait;
                state.Add($"{ex.Message}; sledeći pokušaj za {wait.TotalMinutes:0} min.");
                log.LogWarning("{Message}; pauza {Minutes} min", ex.Message, wait.TotalMinutes);
            }
            catch (Exception ex)
            {
                // Npr. ugašen uređaj sa tunelom: ista greška se javlja jednom, a pokušava se dalje na 5 min.
                if (ex.Message != lastError)
                {
                    state.Add("MaxBet greška: " + ex.Message);
                    log.LogWarning("MaxBet greška: {Message}", ex.Message);
                }
                lastError = ex.Message;
            }

            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
