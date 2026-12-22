using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class LeaguesModel(IDbContextFactory<AppDbContext> dbf, WatcherEngine engine) : PageModel
{
    public record Row(League League, int Upcoming, bool IsDefault);
    public List<Row> Rows { get; } = [];

    [BindProperty] public List<int> EnabledIds { get; set; } = [];
    [BindProperty] public Dictionary<int, int> Priorities { get; set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        var until = now.AddHours(s.LookaheadHours);
        var counts = await db.Matches.Where(m => m.StartedUtc == null && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= until)
            .GroupBy(m => m.SportKey).Select(g => new { g.Key, C = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.C, ct);
        var leagues = await db.Leagues.AsNoTracking().ToListAsync(ct);
        foreach (var l in leagues
                     .OrderByDescending(l => l.Enabled).ThenByDescending(l => l.AvailableInApi).ThenBy(l => l.Title))
            Rows.Add(new Row(l, counts.GetValueOrDefault(l.SportKey), DefaultLeagues.AllKeys.Contains(l.SportKey)));
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var set = EnabledIds.ToHashSet();
        foreach (var l in await db.Leagues.ToListAsync(ct))
        {
            l.Enabled = set.Contains(l.Id);
            if (Priorities.TryGetValue(l.Id, out var p)) l.Priority = Math.Clamp(p, 1, 3);
        }
        await db.SaveChangesAsync(ct);
        TempData["Msg"] = $"Sačuvano: {set.Count} liga uključeno.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDefaultsAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        foreach (var l in await db.Leagues.ToListAsync(ct))
            l.Enabled = DefaultLeagues.AllKeys.Contains(l.SportKey);
        await db.SaveChangesAsync(ct);
        TempData["Msg"] = "Uključene su podrazumevane lige.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostSyncAsync(CancellationToken ct)
    {
        try
        {
            var n = await engine.SyncLeaguesAsync(ct);
            TempData["Msg"] = $"PropLine nudi {n} fudbalskih takmičenja.";
        }
        catch (Exception ex) { TempData["Msg"] = "Sinhronizacija nije uspela: " + ex.Message; }
        return RedirectToPage();
    }
}
