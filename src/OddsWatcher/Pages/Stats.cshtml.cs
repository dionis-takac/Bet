using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class StatsModel(IDbContextFactory<AppDbContext> dbf, LiveScoresWorker live, Bet365ResultsWorker bet365, BookResultsWorker books) : PageModel
{
    public const int MinSample = 200;

    [BindProperty(SupportsGet = true)] public decimal Ulog { get; set; } = 1000;
    /// <summary>Alarm i rano praćenje su dva pravila, pa se ne sabiraju.</summary>
    [BindProperty(SupportsGet = true)] public BetKind Vrsta { get; set; }

    // Filteri; prazno = bez ograničenja. Datum je dan početka po lokalnom vremenu.
    [BindProperty(SupportsGet = true)] public DateOnly? Od { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Do { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sport { get; set; }
    /// <summary>"tržište:ishod", npr. "1X2:X".</summary>
    [BindProperty(SupportsGet = true)] public string? Ishod { get; set; }
    /// <summary>Mozzart kvota, a u evidenciji MaxBet-a ili Starbet-a njihova kvota.</summary>
    [BindProperty(SupportsGet = true)] public decimal? KvotaOd { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? KvotaDo { get; set; }
    /// <summary>Promena Pinnacle kvote od otvaranja, u %: minus je pad.</summary>
    [BindProperty(SupportsGet = true)] public decimal? PromenaOd { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? PromenaDo { get; set; }
    /// <summary>Koliko je kvota bila iznad fer kvote, u %.</summary>
    [BindProperty(SupportsGet = true)] public decimal? FerOd { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? FerDo { get; set; }
    [BindProperty(SupportsGet = true)] public string? Liga { get; set; }
    /// <summary>Tabela „Zabeleženi mečevi“: koliko po strani (15, 50 ili 100) i koja strana.</summary>
    [BindProperty(SupportsGet = true)] public int Prikaz { get; set; } = 15;
    [BindProperty(SupportsGet = true)] public int Strana { get; set; } = 1;
    public static readonly int[] PageSizes = [15, 50, 100];
    public int PageCount => Math.Max(1, (Bets.Count + Prikaz - 1) / Prikaz);
    public IEnumerable<ValueBet> PageBets => Bets.Skip((Strana - 1) * Prikaz).Take(Prikaz);

    public AppSettings S { get; private set; } = new();
    public TimeZoneInfo Tz { get; private set; } = TimeZoneInfo.Local;
    public List<ValueBet> Bets { get; private set; } = [];
    public int AllCount { get; private set; }
    public BetStats Total { get; private set; } = BetStats.From([]);
    public List<(string Title, List<(string Name, BetStats Stats)> Rows)> Groups { get; } = [];
    public int Pending { get; private set; }
    public List<(string Value, string Label)> Outcomes { get; private set; } = [];
    public List<string> Leagues { get; private set; } = [];

    /// <summary>Kriva zarade po završenim opkladama, hronološki (ulog 1).</summary>
    public List<(ValueBet Bet, decimal Cumulative)> Curve { get; } = [];
    public decimal MaxDrawdown { get; private set; }
    public int LongestLosing { get; private set; }
    /// <summary>Najduža serija gubitaka koja se očekuje čistom srećom: log(n·p) / -log(1 - p), p = verovatnoća dobitka.</summary>
    public int ExpectedLosingStreak => Total.Count < 2 || Total.AvgOdds <= 1m ? 0
        : 1 / (double)Total.AvgOdds is var p ? Math.Max(1, (int)Math.Round(Math.Log(Total.Count * p) / -Math.Log(1 - p))) : 0;
    public List<(DateOnly Day, BetStats Stats, decimal Cumulative)> Days { get; } = [];

    public bool Filtered => Od is not null || Do is not null || !string.IsNullOrEmpty(Sport) || !string.IsNullOrEmpty(Ishod) || KvotaOd is not null || KvotaDo is not null
                            || PromenaOd is not null || PromenaDo is not null || FerOd is not null || FerDo is not null || !string.IsNullOrEmpty(Liga);

    static readonly string[] DayNames = ["nedelja", "ponedeljak", "utorak", "sreda", "četvrtak", "petak", "subota"];

    public static string OutcomeKey(ValueBet b) => $"{b.Market}:{b.Selection}";
    public static string OutcomeLabel(ValueBet b) => (b.Market == WatcherEngine.MarketWinner ? "pobednik " : "") + AlertService.SelectionLabel(b.Market, b.Selection);
    /// <summary>Promena Pinnacle kvote od otvaranja do pronalaska, u %: minus je pad.</summary>
    public static decimal Change(ValueBet b) => -b.DropPct;
    public DateTime Local(DateTime utc) => TimeHelper.ToLocal(utc, Tz);

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (Ulog <= 0) Ulog = 1000;
        await using var db = await dbf.CreateDbContextAsync(ct);
        S = await db.Settings.AsNoTracking().SingleAsync(ct);
        Tz = TimeHelper.Zone(S.TimeZoneId);
        var all = await db.ValueBets.AsNoTracking().Where(v => v.Kind == Vrsta).OrderByDescending(v => v.CommenceTimeUtc).ToListAsync(ct);
        AllCount = all.Count;
        Outcomes = all.DistinctBy(OutcomeKey).Select(b => (OutcomeKey(b), OutcomeLabel(b))).OrderBy(x => x.Item1).ToList();
        Leagues = all.Select(b => b.League).Distinct().Order().ToList();

        Bets = all.Where(Matches).ToList();
        if (!PageSizes.Contains(Prikaz)) Prikaz = PageSizes[0];
        Strana = Math.Clamp(Strana, 1, PageCount);
        Pending = Bets.Count(b => b.Result == BetResult.Pending && !b.Excluded);

        var settled = Bets.Where(b => !b.Excluded && b.Result is BetResult.Won or BetResult.Lost).ToList();
        Total = BetStats.From(settled);
        BuildCurve(settled);

        AddGroup("Po sportu", settled, b => Services.Sport.Of(b.SportKey).Name);
        AddGroup("Po ishodu", settled, OutcomeLabel);
        AddGroup($"Po kvoti ({(BetKinds.Book(Vrsta) is { } tb ? PulseScoreService.BookName(tb) : "Mozzart")})", settled, b => b.DomesticPrice switch
        {
            < 1.7m => (0, "do 1.69"), < 2m => (1, "1.70–1.99"), < 2.5m => (2, "2.00–2.49"), < 3m => (3, "2.50–2.99"),
            < 4m => (4, "3.00–3.99"), < 5m => (5, "4.00–4.99"), _ => (6, "5.00 i više"),
        });
        AddGroup("Po promeni Pinnacle kvote", settled, b => Change(b) switch
        {
            <= -10 => (0, "pad 10% i više"), <= -5 => (1, "pad 5–10%"), <= -2 => (2, "pad 2–5%"),
            < 2 => (3, "bez promene (±2%)"), < 5 => (4, "rast 2–5%"), _ => (5, "rast 5% i više"),
        });
        AddGroup("Po plusu iznad fer", settled, b => b.EvPct switch
        {
            null => (9, "nepoznato"), < 5 => (0, "ispod 5%"), < 7 => (1, "5–7%"), < 10 => (2, "7–10%"), < 15 => (3, "10–15%"), _ => (4, "15% i više"),
        });
        AddGroup("Po vremenu do početka", settled, b => (b.CommenceTimeUtc - b.FoundUtc).TotalMinutes switch
        {
            <= 20 => (0, "do 20 min"), <= 40 => (1, "20–40 min"), <= 60 => (2, "40–60 min"), <= 120 => (3, "1–2 h"), _ => (4, "preko 2 h"),
        });
        AddGroup("Po danu u nedelji", settled, b => Local(b.CommenceTimeUtc).DayOfWeek is var d ? (((int)d + 6) % 7, DayNames[(int)d]) : default);
        AddGroup("Po satu početka", settled, b => Local(b.CommenceTimeUtc).Hour / 3 is var h ? (h, $"{h * 3:00}–{h * 3 + 2:00} h") : default);
        AddGroup("Po ligi", settled, b => (0, b.League));
    }

    bool Matches(ValueBet b)
    {
        var day = DateOnly.FromDateTime(Local(b.CommenceTimeUtc));
        if (Od is { } od && day < od) return false;
        if (Do is { } dt && day > dt) return false;
        if (!string.IsNullOrEmpty(Sport) && Services.Sport.Of(b.SportKey).Path != Sport) return false;
        if (!string.IsNullOrEmpty(Ishod) && OutcomeKey(b) != Ishod) return false;
        if (KvotaOd is { } ko && b.DomesticPrice < ko) return false;
        if (KvotaDo is { } kd && b.DomesticPrice > kd) return false;
        if (PromenaOd is { } po && Change(b) < po) return false;
        if (PromenaDo is { } pd && Change(b) > pd) return false;
        if ((FerOd is not null || FerDo is not null) && b.EvPct is null) return false;
        if (FerOd is { } fo && b.EvPct < fo) return false;
        if (FerDo is { } fd && b.EvPct > fd) return false;
        if (!string.IsNullOrEmpty(Liga) && b.League != Liga) return false;
        return true;
    }

    void BuildCurve(List<ValueBet> settled)
    {
        decimal sum = 0, peak = 0;
        var losing = 0;
        foreach (var b in settled.OrderBy(b => b.CommenceTimeUtc).ThenBy(b => b.Id))
        {
            sum += b.Profit;
            Curve.Add((b, sum));
            peak = Math.Max(peak, sum);
            MaxDrawdown = Math.Max(MaxDrawdown, peak - sum);
            losing = b.Result == BetResult.Lost ? losing + 1 : 0;
            LongestLosing = Math.Max(LongestLosing, losing);
        }
        decimal cum = 0;
        foreach (var g in settled.GroupBy(b => DateOnly.FromDateTime(Local(b.CommenceTimeUtc))).OrderBy(g => g.Key))
        {
            var st = BetStats.From(g.ToList());
            cum += st.Profit;
            Days.Add((g.Key, st, cum));
        }
        Days.Reverse(); // najnoviji gore
    }

    /// <summary>Grupe idu prirodnim redom (po Order), a liga po broju opklada.</summary>
    void AddGroup(string title, List<ValueBet> bets, Func<ValueBet, (int Order, string Name)> key) =>
        Groups.Add((title, bets.GroupBy(key)
            .OrderBy(g => g.Key.Order).ThenByDescending(g => g.Count())
            .Select(g => (g.Key.Name, BetStats.From(g.ToList()))).ToList()));
    void AddGroup(string title, List<ValueBet> bets, Func<ValueBet, string> key) => AddGroup(title, bets, b => (0, key(b)));

    /// <summary>Trenutna adresa sa izmenjenim parametrima (null briše parametar).</summary>
    public string Link(params (string Key, string? Value)[] changes)
    {
        var q = Request.Query.Where(x => x.Key != "handler").ToDictionary(x => x.Key, x => x.Value.ToString());
        foreach (var (k, v) in changes)
            if (string.IsNullOrEmpty(v)) q.Remove(k); else q[k] = v;
        var qb = new QueryBuilder(q.Where(x => x.Value != ""));
        return Request.Path + qb.ToQueryString().Value;
    }

    /// <summary>Posle izmene se vraća na istu stranu sa istim filterima.</summary>
    IActionResult Back(long id)
    {
        var referer = Request.Headers.Referer.ToString();
        var back = Uri.TryCreate(referer, UriKind.Absolute, out var u) ? u.PathAndQuery : "/Stats";
        if (!Url.IsLocalUrl(back) || !back.StartsWith("/Stats", StringComparison.OrdinalIgnoreCase)) back = "/Stats";
        return Redirect($"{back}#o{id}");
    }

    /// <summary>Ručno upisan ishod; Pending vraća opkladu na automatsko obračunavanje. Kad automatski rezultat stigne (do 7 dana posle meča), on zamenjuje ručni.</summary>
    /// <summary>Šta piše uz opkladu na čekanju čiji je meč počeo (npr. „uživo 2:1 · 74'“); null ako meč nije počeo.</summary>
    public LiveView? Live(string matchId) => live.Current.GetValueOrDefault(matchId) is { Live: true } l ? l : books.Current.GetValueOrDefault(matchId) ?? live.Current.GetValueOrDefault(matchId);

    /// <summary>Isto za osvežavanje strane bez ponovnog učitavanja (na minut).</summary>
    public IActionResult OnGetLive() => new JsonResult(live.Current.Keys.Union(books.Current.Keys).ToDictionary(id => id, id => Live(id) is { } x ? new { text = x.Text, live = x.Live } : null));

    /// <summary>LiveScore, MaxBet i Starbet: gotovi za nekoliko sekundi.</summary>
    public bool RefreshingMain => live.Refresh.Busy || books.Refresh.Busy;
    /// <summary>bet365 (stoni tenis): jedan poziv u minutu, pa može da potraje.</summary>
    public bool RefreshingBet365 => bet365.Refresh.Busy;
    /// <summary>Kad je završeno poslednje osvežavanje na dugme.</summary>
    public DateTime? RefreshedUtc => new[] { live.Refresh.DoneUtc, books.Refresh.DoneUtc, bet365.Refresh.DoneUtc }.Max();

    /// <summary>Strana ovo pita dok osvežavanje traje, pa se na kraju ponovo učita.</summary>
    public IActionResult OnGetRefreshStatus() => new JsonResult(new { main = RefreshingMain, bet365 = RefreshingBet365 });

    /// <summary>Dugme „Osveži rezultate“: LiveScore odmah, MaxBet i Starbet rezultati (samo na ovo dugme) i bet365 rezultati stonog tenisa.</summary>
    public IActionResult OnPostRefreshLive()
    {
        live.RefreshNow();
        bet365.RefreshNow();
        books.RefreshNow();
        return Redirect(Request.Headers.Referer.ToString() is { Length: > 0 } back ? back : "/Stats");
    }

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
        return Back(id);
    }

    public async Task<IActionResult> OnPostExcludeAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        if (await db.ValueBets.FindAsync([id], ct) is { } bet)
        {
            bet.Excluded = !bet.Excluded;
            await db.SaveChangesAsync(ct);
        }
        return Back(id);
    }
}
