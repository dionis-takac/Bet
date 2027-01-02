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
    WatcherState state,
    TimeProvider clock,
    ILogger<WatcherEngine> log)
{
    public const string Market1X2 = "1X2";
    public const string MarketGoals = "OU";
    /// <summary>Pobednik meča bez nerešenog (košarka, tenis).</summary>
    public const string MarketWinner = "ML";

    DateTime _lastCleanupUtc = DateTime.MinValue;

    /// <summary>Signali, alarmi i statistika idu jedan po jedan: iz Pinnacle kruga i iz workera kladionica (FeedRecheckedAsync).</summary>
    readonly SemaphoreSlim _evalLock = new(1, 1);

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<string> RunCycleAsync(bool manual, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);

        // Rezultati su besplatni (LiveScore, bez PulseScore poziva), pa se obračun radi i kad se kvote ne preuzimaju.
        if (s.Paused && !manual) return "Pauzirano." + await SettleOnlyAsync(db, ct);
        if (!pulse.IsConfigured) return "PulseScore:ApiKey nije podešen – preskačem." + await SettleOnlyAsync(db, ct);
        var local = TimeHelper.ToLocal(Now, TimeHelper.Zone(s.TimeZoneId));
        if (!manual && TimeHelper.InHourRange(local.Hour, s.QuietFromHour, s.QuietToHour)) return "Noćna pauza, 0 poziva." + await SettleOnlyAsync(db, ct);

        alerts.SentInCycle = valueBets.FoundInCycle = 0;
        var notes = new List<string> { await pulse.RefreshAsync(db, s, (sport, at) => CheckPageAsync(db, s, sport, at, ct), ct, now: manual) };
        await _evalLock.WaitAsync(ct);
        try
        {
            try
            {
                await signals.UpdateAsync(db, s, ct);
                notes.Add(await alerts.EvaluateAsync(db, s, ct));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogError(ex, "Greška u proveri alarma"); notes.Add("alarmi: " + ex.Message); }

            try { notes.Add(await valueBets.RunAsync(db, ct)); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogError(ex, "Greška u statistici"); notes.Add("statistika: " + ex.Message); }
        }
        finally { _evalLock.Release(); }

        if (Now - _lastCleanupUtc > TimeSpan.FromHours(12))
        {
            await CleanupAsync(db, ct);
            _lastCleanupUtc = Now;
        }
        return string.Join(" | ", notes.Where(n => !string.IsNullOrWhiteSpace(n)));
    }

    async Task<string> SettleOnlyAsync(AppDbContext db, CancellationToken ct)
    {
        try { return await valueBets.SettleOnlyAsync(db, ct) is var n and > 0 ? $" | statistika: {n} obračunato" : ""; }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogError(ex, "Greška u obračunu"); return " | statistika: " + ex.Message; }
    }

    /// <summary>Alarm i statistika za mečeve koji su upravo stigli, da ne čekaju ostale strane i sportove.</summary>
    async Task CheckPageAsync(AppDbContext db, AppSettings s, Sport sport, DateTime fetchedUtc, CancellationToken ct)
    {
        await _evalLock.WaitAsync(ct);
        try
        {
            await signals.UpdatePartialAsync(db, s, sport, fetchedUtc, ct);
            await alerts.EvaluateAsync(db, s, ct);
            await valueBets.RecordAsync(db, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            log.LogError(ex, "Greška u proveri posle strane");
        }
        finally { _evalLock.Release(); }
        state.LastUpdateUtc = Now;
    }

    /// <summary>
    /// Kladionica je u svom workeru preuzela sport (redovno, why = null, ili ponovna provera kandidata iz Pinnacle kruga): upis samo njenih kvota
    /// uz poslednje Pinnacle kvote, pa signali, alarmi i statistika za taj sport, bez ijednog PulseScore poziva.
    /// </summary>
    public async Task FeedRecheckedAsync(OddsFeed feed, Sport sport, List<FeedMatch> matches, string? why, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        if (s.Paused || pulse.LastFetchUtc(sport) is not { } at) return;
        await _evalLock.WaitAsync(ct);
        try
        {
            var changes = await pulse.StoreFeedAsync(db, feed, sport, s, matches, ct);
            if (changes is null) return;
            await signals.UpdatePartialAsync(db, s, sport, at, ct);
            var before = alerts.SentInCycle;
            var sent = await alerts.EvaluateAsync(db, s, ct);
            await valueBets.RecordAsync(db, ct);
            if (why is not null || alerts.SentInCycle > before || sent.Contains("(Shin):"))
                log.LogInformation("{Feed} {Sport}: {Kind}, {Changes} promena | {Alerts}", feed.Name, sport.Name, why is null ? "redovno preuzimanje" : $"ponovna provera ({why})", changes, sent);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            log.LogError(ex, "{Feed}: greška u ponovnoj proveri", feed.Name);
        }
        finally { _evalLock.Release(); }
        state.LastUpdateUtc = Now;
    }

    async Task CleanupAsync(AppDbContext db, CancellationToken ct)
    {
        var old = Now.AddDays(-3);
        var oldIds = db.Matches.Where(m => m.CommenceTimeUtc < old).Select(m => m.Id);
        await db.OddsCurrent.Where(o => oldIds.Contains(o.MatchId)).ExecuteDeleteAsync(ct);
        await db.BookEvents.Where(o => oldIds.Contains(o.MatchId)).ExecuteDeleteAsync(ct);
        await db.OddsSnapshots.Where(o => o.CapturedUtc < Now.AddDays(-30)).ExecuteDeleteAsync(ct);
        await db.Matches.Where(m => m.CommenceTimeUtc < old).ExecuteDeleteAsync(ct);
        await db.ApiKeyUsage.Where(u => u.DateUtc < DateOnly.FromDateTime(Now.AddDays(-60))).ExecuteDeleteAsync(ct);
    }
}
