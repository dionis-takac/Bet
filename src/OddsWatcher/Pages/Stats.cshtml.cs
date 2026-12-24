using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class StatsModel(IDbContextFactory<AppDbContext> dbf) : PageModel
{
    public const int MinSample = 200;

    [BindProperty(SupportsGet = true)] public decimal Ulog { get; set; } = 1000;
    /// <summary>Alarm i rano praćenje su dva pravila, pa se ne sabiraju.</summary>
    [BindProperty(SupportsGet = true)] public BetKind Vrsta { get; set; }
    public AppSettings S { get; private set; } = new();
    public TimeZoneInfo Tz { get; private set; } = TimeZoneInfo.Local;
    public List<ValueBet> Bets { get; private set; } = [];
    public BetStats Total { get; private set; } = BetStats.From([]);
    public List<(string Title, List<(string Name, BetStats Stats)> Rows)> Groups { get; } = [];
    public int Pending { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (Ulog <= 0) Ulog = 1000;
        await using var db = await dbf.CreateDbContextAsync(ct);
        S = await db.Settings.AsNoTracking().SingleAsync(ct);
        Tz = TimeHelper.Zone(S.TimeZoneId);
        Bets = await db.ValueBets.AsNoTracking().Where(v => v.Kind == Vrsta).OrderByDescending(v => v.CommenceTimeUtc).ToListAsync(ct);
        Pending = Bets.Count(b => b.Result == BetResult.Pending && !b.Excluded);

        var settled = Bets.Where(b => !b.Excluded && b.Result is BetResult.Won or BetResult.Lost).ToList();
        Total = BetStats.From(settled);
        AddGroup("Po sportu", settled, b => Sport.Of(b.SportKey).Name);
        AddGroup("Po ishodu", settled, b => (b.Market == WatcherEngine.MarketWinner ? "pobednik " : "") + AlertService.SelectionLabel(b.Market, b.Selection));
        AddGroup("Po visini kvote", settled, b => b.DomesticPrice < 2 ? "do 2.00" : b.DomesticPrice < 3 ? "2.00–2.99" : b.DomesticPrice < 5 ? "3.00–4.99" : "5.00 i više");
        AddGroup("Po padu Pinnacle kvote", settled, b => b.DropPct >= 5 ? "pad bar 5%" : b.DropPct >= 2 ? "pad 2–5%" : "bez pada (ispod 2%)");
        AddGroup("Po vremenu do početka", settled, b => (b.CommenceTimeUtc - b.FoundUtc).TotalMinutes switch { <= 20 => "do 20 min", <= 40 => "20–40 min", <= 60 => "40–60 min", <= 120 => "1–2 h", _ => "preko 2 h" });
        AddGroup("Po ligi", settled, b => b.League);
    }

    void AddGroup(string title, List<ValueBet> bets, Func<ValueBet, string> key) =>
        Groups.Add((title, bets.GroupBy(key).Select(g => (g.Key, BetStats.From(g.ToList()))).OrderByDescending(x => x.Item2.Count).ToList()));

    /// <summary>Ručno upisan ishod; Pending vraća opkladu na automatsko obračunavanje. Upisan ishod aplikacija više ne menja.</summary>
    public async Task<IActionResult> OnPostResultAsync(long id, BetResult ishod, CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest();
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.ValueBets.FindAsync([id], ct) is { } bet && bet.CommenceTimeUtc <= DateTime.UtcNow && bet.Result != ishod)
        {
            bet.Result = ishod;
            bet.SettledUtc = ishod == BetResult.Pending ? null : DateTime.UtcNow;
            // Stari rezultat bi protivrečio ručno upisanom ishodu.
            (bet.HomeScore, bet.AwayScore) = (null, null);
            await db.SaveChangesAsync(ct);
        }
        return RedirectToPage(null, null, new { Ulog, Vrsta }, $"o{id}");
    }

    public async Task<IActionResult> OnPostExcludeAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.ValueBets.FindAsync([id], ct) is { } bet)
        {
            bet.Excluded = !bet.Excluded;
            await db.SaveChangesAsync(ct);
        }
        return RedirectToPage(new { Ulog, Vrsta });
    }
}
