namespace OddsWatcher.Services;

/// <summary>
/// Preuzima ponudu jedne dodatne kladionice (OddsFeed) na svakih 5 minuta, osim u noćnoj pauzi iz Podešavanja. Da saobraćaj liči na otvoren sajt,
/// a ne na skriptu, termin se pomera nasumično za do pola minuta, a sportovi se preuzimaju jedan za drugim sa par sekundi razmaka.
/// Kad Cloudflare blokira ili traži proveru, pauza raste (15, 30, 60 min) dok zahtevi ponovo ne prođu.
/// </summary>
public class OddsFeedWorker(OddsFeed feed, WatcherState state, TimeProvider clock, ILogger<OddsFeedWorker> log) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)];

    /// <summary>
    /// Svaka kladionica ima svoj worker. Greška van petlje ne sme da izađe iz ExecuteAsync, jer .NET tada gasi celu aplikaciju
    /// (pa i Mozzart alarme i drugu kladionicu): upiše se, a ovaj worker nastavlja posle minut.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                state.Add($"{feed.Name}: neočekivana greška, nastavlja za minut: {ex.Message}");
                log.LogError(ex, "{Feed} worker", feed.Name);
                try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    async Task RunAsync(CancellationToken stoppingToken)
    {
        if (!feed.Enabled)
        {
            log.LogInformation("{Feed} je isključen ({Feed}:Enabled), API se ne zove", feed.Name, feed.Name);
            return;
        }
        var blocked = 0;
        string? lastError = null;
        // Bez čekanja na početku: Pinnacle preuzimanje kreće odmah i treba mu ova ponuda (inače je PulseScoreService sam preuzme).

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!feed.InHours)
            {
                // U noćnoj pauzi nema nijednog zahteva; kreće par minuta posle njenog kraja, ne u sekund tačno.
                // Proverava se bar na 10 min, da izmena noćne pauze u Podešavanjima važi odmah.
                var start = feed.NextStartUtc().AddSeconds(Random.Shared.Next(30, 300));
                log.LogInformation("{Feed} miruje do {Start:dd.MM HH:mm} UTC", feed.Name, start);
                var delay = start - clock.GetUtcNow().UtcDateTime;
                delay = delay <= TimeSpan.Zero ? TimeSpan.FromMinutes(1) : delay > TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10) : delay;
                try { await Task.Delay(delay, clock, stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }
            var wait = Interval + TimeSpan.FromSeconds(Random.Shared.Next(-30, 31));
            try
            {
                var counts = new List<string>();
                foreach (var sport in Sport.All.Where(feed.Sports.Contains))
                {
                    if (counts.Count > 0) await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(2000, 6000)), stoppingToken);
                    counts.Add($"{sport.Icon} {(await feed.FetchAsync(sport, stoppingToken)).Count}");
                }
                if (blocked > 0 || lastError is not null) state.Add($"{feed.Name}: zahtevi ponovo prolaze.");
                lastError = null;
                blocked = 0;
                log.LogInformation("{Feed}: {Counts}", feed.Name, string.Join("  ", counts));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (FeedBlockedException ex)
            {
                wait = Backoff[Math.Min(blocked++, Backoff.Length - 1)];
                feed.BlockedUntilUtc = clock.GetUtcNow().UtcDateTime + wait;
                state.Add($"{ex.Message}; sledeći pokušaj za {wait.TotalMinutes:0} min.");
                log.LogWarning("{Message}; pauza {Minutes} min", ex.Message, wait.TotalMinutes);
            }
            catch (Exception ex)
            {
                // Npr. ugašen računar sa tunelom: ista greška se javlja jednom, a pokušava se dalje na 5 min.
                if (ex.Message != lastError)
                {
                    state.Add($"{feed.Name} greška: {ex.Message}");
                    log.LogWarning("{Feed} greška: {Message}", feed.Name, ex.Message);
                }
                lastError = ex.Message;
            }

            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
