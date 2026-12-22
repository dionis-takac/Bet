using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class IndexModel(IDbContextFactory<AppDbContext> dbf, QuotaManager quota, WatcherEngine engine, WatcherState state,
    PropLineClient propLine, TelegramNotifier telegram) : PageModel
{
    public record Row(Match Match, string League, DateTime KickoffLocal, Dictionary<string, OddsCurrent> Sharp, Dictionary<string, OddsCurrent> Domestic);

    public AppSettings S { get; private set; } = new();
    public QuotaStatus Quota { get; private set; } = default!;
    public WatcherEngine.Plan? Plan { get; private set; }
    public WatcherState State => state;
    public List<Row> Rows { get; } = [];
    public int EnabledLeagues { get; private set; }
    public bool PropLineOk => propLine.IsConfigured;
    public bool TelegramOk => telegram.IsConfigured;
    public TimeZoneInfo Tz { get; private set; } = TimeZoneInfo.Local;

    public static readonly (string Market, string Sel, string Label)[] Columns =
    [
        (WatcherEngine.Market1X2, "1", "1"), (WatcherEngine.Market1X2, "X", "X"), (WatcherEngine.Market1X2, "2", "2"),
        (WatcherEngine.MarketGoals, "U", "0-2"), (WatcherEngine.MarketGoals, "O", "3+"),
    ];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        S = await db.Settings.AsNoTracking().SingleAsync(ct);
        Tz = TimeHelper.Zone(S.TimeZoneId);
        Quota = await quota.GetStatusAsync(ct);
        Plan = await engine.BuildPlanAsync(db, S, ct);
        EnabledLeagues = await db.Leagues.CountAsync(l => l.Enabled && l.AvailableInApi, ct);

        var now = DateTime.UtcNow;
        var until = now.AddHours(S.LookaheadHours);
        var leagues = await db.Leagues.AsNoTracking().ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var matches = await db.Matches.AsNoTracking()
            .Where(m => m.StartedUtc == null && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= until)
            .OrderBy(m => m.CommenceTimeUtc).Take(300).ToListAsync(ct);
        var ids = matches.Select(m => m.Id).ToList();
        var odds = await db.OddsCurrent.AsNoTracking().Where(o => ids.Contains(o.MatchId)).ToListAsync(ct);
        var byMatch = odds.ToLookup(o => o.MatchId);

        foreach (var m in matches)
        {
            var mo = byMatch[m.Id].ToList();
            Rows.Add(new Row(m, leagues.GetValueOrDefault(m.SportKey, m.SportKey), TimeHelper.ToLocal(m.CommenceTimeUtc, Tz),
                mo.Where(o => o.Bookmaker == S.SharpBookmaker).ToDictionary(o => o.Market + o.Selection),
                mo.Where(o => o.Bookmaker == S.DomesticBookmaker).ToDictionary(o => o.Market + o.Selection)));
        }
    }

    public IActionResult OnPostRunNow()
    {
        state.TriggerNow();
        TempData["Msg"] = "Ciklus je pokrenut – osveži stranicu za par sekundi.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTogglePauseAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.SingleAsync(ct);
        s.Paused = !s.Paused;
        await db.SaveChangesAsync(ct);
        TempData["Msg"] = s.Paused ? "Praćenje je pauzirano." : "Praćenje je nastavljeno.";
        return RedirectToPage();
    }
}
