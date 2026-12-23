using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class IndexModel(IDbContextFactory<AppDbContext> dbf, WatcherState state, TelegramNotifier telegram, PulseScoreService pulse) : PageModel
{
    public record Row(Match Match, string League, DateTime KickoffLocal, Dictionary<string, OddsCurrent> Sharp, Dictionary<string, OddsCurrent> Domestic)
    {
        /// <summary>Najmanja Mozzart kvota po kojoj se igra (fer + traženi %), zaokružena naviše.</summary>
        public decimal? MinPrice(string market, string sel, decimal minEv)
        {
            var fair = ValueSignals.FairPrice(Sharp.Values.Where(o => o.Market == market).ToList(), sel, market);
            return fair is null ? null : Math.Ceiling(fair.Value * (100m + minEv)) / 100m;
        }
    }

    public AppSettings S { get; private set; } = new();
    public WatcherState State => state;
    public PulseScoreService Pulse => pulse;
    public int PulseCalls { get; private set; }
    public List<Row> Rows { get; } = [];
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
        PulseCalls = await pulse.CallsThisMonthAsync(db, ct);

        var now = DateTime.UtcNow;
        var until = now.AddHours(S.LookaheadHours);
        var leagues = await db.Leagues.AsNoTracking().ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var matches = await db.Matches.AsNoTracking()
            .Where(m => m.Id.StartsWith(PulseScoreService.Prefix) && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= until)
            .OrderBy(m => m.CommenceTimeUtc).Take(300).ToListAsync(ct);
        var ids = matches.Select(m => m.Id).ToList();
        var odds = (await db.OddsCurrent.AsNoTracking().Where(o => ids.Contains(o.MatchId)).ToListAsync(ct)).ToLookup(o => (o.MatchId, o.Bookmaker));

        foreach (var m in matches)
            Rows.Add(new Row(m, leagues.GetValueOrDefault(m.SportKey, m.SportKey), TimeHelper.ToLocal(m.CommenceTimeUtc, Tz),
                odds[(m.Id, PulseScoreService.SharpKey)].ToDictionary(o => o.Market + o.Selection),
                odds[(m.Id, PulseScoreService.MozzartKey)].ToDictionary(o => o.Market + o.Selection)));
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
