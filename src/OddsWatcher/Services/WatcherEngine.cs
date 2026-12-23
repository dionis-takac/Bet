using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Jedan ciklus: (1) kvote sa PulseScore-a, (2) poređenje i Telegram notifikacije, (3) statistika.</summary>
public class WatcherEngine(
    IDbContextFactory<AppDbContext> dbf,
    PulseScoreService pulse,
    ValueSignals signals,
    AlertService alerts,
    ValueBetService valueBets,
    TimeProvider clock,
    ILogger<WatcherEngine> log)
{
    public const string Market1X2 = "1X2";
    public const string MarketGoals = "OU";
    /// <summary>Pobednik meča bez nerešenog (košarka, tenis).</summary>
    public const string MarketWinner = "ML";

    DateTime _lastCleanupUtc = DateTime.MinValue;

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<string> RunCycleAsync(bool manual, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);

        if (s.Paused && !manual) return "Pauzirano.";
        if (!pulse.IsConfigured) return "PulseScore:ApiKey nije podešen – preskačem.";
        var local = TimeHelper.ToLocal(Now, TimeHelper.Zone(s.TimeZoneId));
        if (!manual && TimeHelper.InHourRange(local.Hour, s.QuietFromHour, s.QuietToHour)) return "Noćna pauza, 0 poziva.";

        var notes = new List<string> { await pulse.RefreshAsync(db, s, ct) };
        try
        {
            await signals.UpdateAsync(db, s, ct);
            notes.Add(await alerts.EvaluateAsync(db, s, ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogError(ex, "Greška u proveri alarma"); notes.Add("alarmi: " + ex.Message); }

        try { notes.Add(await valueBets.RunAsync(db, s, ct)); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogError(ex, "Greška u statistici"); notes.Add("statistika: " + ex.Message); }

        if (Now - _lastCleanupUtc > TimeSpan.FromHours(12))
        {
            await CleanupAsync(db, ct);
            _lastCleanupUtc = Now;
        }
        return string.Join(" | ", notes.Where(n => !string.IsNullOrWhiteSpace(n)));
    }

    async Task CleanupAsync(AppDbContext db, CancellationToken ct)
    {
        var old = Now.AddDays(-3);
        var oldIds = db.Matches.Where(m => m.CommenceTimeUtc < old).Select(m => m.Id);
        await db.OddsCurrent.Where(o => oldIds.Contains(o.MatchId)).ExecuteDeleteAsync(ct);
        await db.OddsSnapshots.Where(o => o.CapturedUtc < Now.AddDays(-30)).ExecuteDeleteAsync(ct);
        await db.Matches.Where(m => m.CommenceTimeUtc < old).ExecuteDeleteAsync(ct);
        await db.ApiKeyUsage.Where(u => u.DateUtc < DateOnly.FromDateTime(Now.AddDays(-60))).ExecuteDeleteAsync(ct);
    }
}
