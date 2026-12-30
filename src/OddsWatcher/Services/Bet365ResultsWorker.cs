using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Konačan ishod sa bet365 (PulseScore, /results/events/{id}) za opklade na mečeve čija je osnova bet365 (stoni tenis, ID „ps:bet365-…“),
/// jer LiveScore taj sport nema. Jedan poziv po meču: prvi put FirstCheck posle početka, pa na Retry dok se ne završi, najduže GiveUp.
/// Rezultat uživo se sa bet365 ne uzima. Za mečeve sa Pinnacle osnovom bet365 ID ne postoji, pa ishod ostaje LiveScore-u ili ručnom upisu.
/// Troši PulseScore pozive (bet365 1 u minutu, redom), pa se preskače kad potrošnja ide iznad proseka za taj deo meseca; radi i u noćnoj pauzi.
/// </summary>
public class Bet365ResultsWorker(IDbContextFactory<AppDbContext> dbf, PulseScoreService pulse, WatcherState state,
    TimeProvider clock, ILogger<Bet365ResultsWorker> log) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    /// <summary>Meč stonog tenisa traje oko pola sata, pa prvi pokušaj ide tek posle ovoga.</summary>
    static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(45);
    static readonly TimeSpan Retry = TimeSpan.FromMinutes(15);
    static readonly TimeSpan GiveUp = TimeSpan.FromHours(4);
    /// <summary>Profesionalne lige stonog tenisa igraju na 3 dobijena seta (najviše 5).</summary>
    const int SetsToWin = 3;
    const string Prefix = PulseScoreService.Prefix + PulseScoreService.Bet365Key + "-";

    record Stat(string? Name, string? Home, string? Away);
    record Info(List<Stat>? Stats);
    record Clock(string? Phase);
    record Result(string EventId, Clock? MatchClock, Info? MoreInfo);
    record One(Result? Data);

    readonly Dictionary<string, DateTime> _checked = [];
    readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Da li je osvežavanje na dugme još u toku.</summary>
    public RefreshTracker Refresh { get; } = new(clock);

    /// <summary>Dugme „Osveži rezultate uživo“: odmah proverava sve takve mečeve posle FirstCheck, bez čekanja Retry.</summary>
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
            try { await UpdateAsync(Refresh.Requested(covered), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning("bet365 rezultati: {Message}", ex.Message); }
            finally { Refresh.End(covered); }

            try { await _wake.WaitAsync(Every, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    async Task UpdateAsync(bool force, CancellationToken ct)
    {
        if (!pulse.IsConfigured) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var (due, from) = (now - FirstCheck, now - GiveUp);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var bets = await db.ValueBets.Where(v => v.Result == BetResult.Pending && v.MatchId.StartsWith(Prefix) && v.CommenceTimeUtc <= due && v.CommenceTimeUtc >= from)
            .ToListAsync(ct);
        foreach (var old in _checked.Keys.Where(k => bets.All(v => v.MatchId != k)).ToList()) _checked.Remove(old);
        var matches = bets.Select(v => v.MatchId).Distinct().Where(id => force || !_checked.TryGetValue(id, out var at) || now - at >= Retry).ToList();
        if (matches.Count == 0) return;

        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        if (await pulse.OverBudgetAsync(db, s, ct)) return;

        foreach (var id in matches)
        {
            _checked[id] = clock.GetUtcNow().UtcDateTime;
            var r = (await pulse.Bet365Async<One>($"/results/events/{id[Prefix.Length..]}", s, ct))?.Data;
            if (r is null || Sets(r) is not { } f) continue; // još traje ili rezultat nije stigao: ponovo posle Retry
            foreach (var b in bets.Where(b => b.MatchId == id))
            {
                (b.HomeScore, b.AwayScore) = f;
                b.Result = ValueBetService.Outcome(b, f.Home, f.Away);
                b.SettledUtc = clock.GetUtcNow().UtcDateTime;
            }
            var v = bets.First(b => b.MatchId == id);
            state.Add($"Statistika: {v.HomeTeam} – {v.AwayTeam} obračunato po bet365 rezultatu {f.Home}:{f.Away} (setovi).");
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Rezultat u setovima iz poena po setu („1st“ 8-11, „2nd“ 5-11, …), jer je SS kod stonog tenisa samo poslednji set.
    /// Završen je kad neko ima SetsToWin setova, ili kad bet365 javi FINISHED.
    /// </summary>
    static (int Home, int Away)? Sets(Result r)
    {
        int h = 0, a = 0;
        foreach (var st in r.MoreInfo?.Stats ?? [])
            // Samo završen set: bar 11 poena i bar 2 razlike (set u toku, npr. 6-3, se ne računa).
            if (st.Name is { Length: > 0 } n && char.IsDigit(n[0]) && int.TryParse(st.Home, out var x) && int.TryParse(st.Away, out var y) && Math.Max(x, y) >= 11 && Math.Abs(x - y) >= 2)
                if (x > y) h++; else a++;
        return h >= SetsToWin || a >= SetsToWin || r.MatchClock?.Phase == "FINISHED" && h != a ? (h, a) : null;
    }
}
