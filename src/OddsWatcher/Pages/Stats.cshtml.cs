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
    /// <summary>Deo imena tima ili lige.</summary>
    [BindProperty(SupportsGet = true)] public string? Tim { get; set; }
    /// <summary>Pinnacle kvota u trenutku pronalaska.</summary>
    [BindProperty(SupportsGet = true)] public decimal? PinOd { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? PinDo { get; set; }

    // Filteri po onome što se zna tek posle meča važe samo za tabelu: zbirna zarada „samo dobitnih“ ne bi značila ništa.
    /// <summary>"dobitna", "gubitna", "ceka", "ponistena" ili "izbacena".</summary>
    [BindProperty(SupportsGet = true)] public string? Rez { get; set; }
    /// <summary>Prednost prema završnoj fer kvoti, u %.</summary>
    [BindProperty(SupportsGet = true)] public decimal? ZavOd { get; set; }
    [BindProperty(SupportsGet = true)] public decimal? ZavDo { get; set; }
    /// <summary>Koliko je bar minuta kvota ostala iznad fer; zna se tek posle pronalaska, pa važi samo za tabelu.</summary>
    [BindProperty(SupportsGet = true)] public int? TrajeOd { get; set; }
    /// <summary>Kolona po kojoj se ređa tabela (SortKeys); minus ispred znači opadajuće. Prazno: najnoviji prvo.</summary>
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }

    /// <summary>Tabela „Zabeleženi mečevi“: koliko po strani (15, 50 ili 100) i koja strana.</summary>
    [BindProperty(SupportsGet = true)] public int Prikaz { get; set; } = 15;
    [BindProperty(SupportsGet = true)] public int Strana { get; set; } = 1;
    public static readonly int[] PageSizes = [15, 50, 100];
    public int PageCount => Math.Max(1, (Table.Count + Prikaz - 1) / Prikaz);
    public IEnumerable<ValueBet> PageBets => Table.Skip((Strana - 1) * Prikaz).Take(Prikaz);

    public AppSettings S { get; private set; } = new();
    public TimeZoneInfo Tz { get; private set; } = TimeZoneInfo.Local;
    public List<ValueBet> Bets { get; private set; } = [];
    /// <summary>Opklade u tabeli: Bets uz filtere samo za tabelu, poređane po Sort.</summary>
    public List<ValueBet> Table { get; private set; } = [];
    /// <summary>„Mirno“ (kolačić statsCalm): ništa ne otkriva ishod, a tabela ima samo opklade na čekanju.</summary>
    public bool Calm => Request.Cookies["statsCalm"] == "1";
    /// <summary>Zbir završenih opklada iz tabele (sve strane), sa svim filterima, i onima koji važe samo za tabelu.</summary>
    public BetStats TableTotal { get; private set; } = BetStats.From([]);
    public int TablePending { get; private set; }
    public int AllCount { get; private set; }
    public BetStats Total { get; private set; } = BetStats.From([]);
    public List<(string Title, List<(string Name, BetStats Stats)> Rows)> Groups { get; } = [];
    /// <summary>Zarada kad bi se igralo N minuta posle pronalaska, i iste te opklade odigrane odmah: mečevi koji su do tada počeli ispadaju, pa se samo ta dva broja smeju porediti.</summary>
    public List<(int Minutes, BetStats Late, BetStats Now)> Delayed { get; } = [];
    /// <summary>Isti ulog na sve i ulog prema kvoti (StakePlan), za iste opklade; ulog 1 je Ulog.</summary>
    public StakeResult FlatStake { get; private set; } = StakeResult.From([], _ => 1m);
    public StakeResult PlanStake { get; private set; } = StakeResult.From([], _ => 1m);
    public List<(string Label, decimal Stake, StakeResult Result)> StakeSteps { get; private set; } = [];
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
                            || PromenaOd is not null || PromenaDo is not null || FerOd is not null || FerDo is not null || !string.IsNullOrEmpty(Liga) || !string.IsNullOrWhiteSpace(Tim) || PinOd is not null || PinDo is not null;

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
        Table = Sorted(Bets.Where(InTable).Where(b => !Calm || b.Result == BetResult.Pending)).ToList();
        TableTotal = BetStats.From(Table.Where(b => !b.Excluded && b.Result is BetResult.Won or BetResult.Lost).ToList());
        TablePending = Table.Count(b => !b.Excluded && b.Result == BetResult.Pending);
        if (!PageSizes.Contains(Prikaz)) Prikaz = PageSizes[0];
        Strana = Math.Clamp(Strana, 1, PageCount);
        OddsNow = await OddsNowAsync(db, PageBets.ToList(), ct);
        Pending = Bets.Count(b => b.Result == BetResult.Pending && !b.Excluded);

        var settled = Bets.Where(b => !b.Excluded && b.Result is BetResult.Won or BetResult.Lost).ToList();
        Total = BetStats.From(settled);
        BuildCurve(settled);
        (FlatStake, PlanStake) = (StakeResult.From(settled, _ => 1m), StakeResult.From(settled, b => StakePlan.For(b.DomesticPrice)));
        StakeSteps = StakePlan.Steps.Select(s => (s.Label, s.Stake, StakeResult.From(settled.Where(b => StakePlan.For(b.DomesticPrice) == s.Stake), _ => s.Stake))).ToList();
        foreach (var (min, price) in new (int, Func<ValueBet, decimal?>)[] { (5, b => b.Price5), (10, b => b.Price10), (15, b => b.Price15), (30, b => b.Price30) })
        {
            var known = settled.Where(b => price(b) is not null).ToList();
            if (known.Count > 0) Delayed.Add((min, BetStats.FromAt(known.Select(b => (b, price(b)!.Value))), BetStats.From(known)));
        }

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
        AddGroup("Po trajanju iznad fer", settled, b => b.AboveMinutes switch
        {
            null => (9, "nepoznato"), < 5 => (0, "ispod 5 min"), < 10 => (1, "bar 5 min"), < 15 => (2, "bar 10 min"), < 20 => (3, "bar 15 min"),
            < 30 => (4, "bar 20 min"), < 45 => (5, "bar 30 min"), < 60 => (6, "bar 45 min"), _ => (7, "bar 60 min"),
        });
        AddGroup("Po vremenu do početka", settled, b => (b.CommenceTimeUtc - b.FoundUtc).TotalMinutes switch
        {
            <= 20 => (0, "do 20 min"), <= 40 => (1, "20–40 min"), <= 60 => (2, "40–60 min"), <= 120 => (3, "1–2 h"), _ => (4, "preko 2 h"),
        });
        AddGroup("Po danu u nedelji", settled, b => Local(b.CommenceTimeUtc).DayOfWeek is var d ? (((int)d + 6) % 7, DayNames[(int)d]) : default);
        AddGroup("Po satu početka", settled, b => Local(b.CommenceTimeUtc).Hour / 3 is var h ? (h, $"{h * 3:00}–{h * 3 + 2:00} h") : default);
        AddGroup("Po ligi", settled, b => (0, b.League));
    }

    /// <summary>Opis uz kvotu kladionice (na prelaz mišem) za opklade na ovoj strani tabele.</summary>
    public Dictionary<long, string> OddsNow { get; private set; } = [];

    /// <summary>Kvota starija od ovoga više se ne prikazuje kao trenutna: preuzimanje kasni ili kladionica više ne nudi ishod.</summary>
    static readonly TimeSpan CurrentFor = TimeSpan.FromMinutes(20);

    /// <summary>Poslednja preuzeta kvota iste kladionice za isti ishod, sa vremenom preuzimanja. Mečevi se brišu posle 3 dana, pa starije opklade nemaju podatak.</summary>
    async Task<Dictionary<long, string>> OddsNowAsync(AppDbContext db, List<ValueBet> bets, CancellationToken ct)
    {
        var ids = bets.Select(b => b.MatchId).Distinct().ToList();
        var odds = (await db.OddsCurrent.AsNoTracking().Where(o => ids.Contains(o.MatchId)).ToListAsync(ct))
            .ToDictionary(o => (o.MatchId, o.Bookmaker, o.Market, o.Selection));
        var now = DateTime.UtcNow;
        return bets.ToDictionary(b => b.Id, b =>
        {
            var found = $"Pri pronalasku: {b.DomesticPrice:0.00} ({Local(b.FoundUtc):dd.MM HH:mm})";
            // Druga granica golova je druga opklada, pa njena kvota ne sme da se poredi.
            if (!odds.TryGetValue((b.MatchId, b.DomesticBookmaker, b.Market, b.Selection), out var o) || o.Point != b.Point)
                return $"Trenutna kvota nije dostupna\n{found}";
            var label = b.CommenceTimeUtc <= now ? "Poslednja kvota pre početka" : now - o.LastSeenUtc <= CurrentFor ? "Trenutna kvota" : "Poslednja poznata kvota";
            return $"{label}: {o.Price:0.00}\nPreuzeto: {Local(o.FetchedUtc ?? o.LastSeenUtc):dd.MM HH:mm}\n{found}";
        });
    }

    /// <summary>Isti opisi za opklade koje su već na strani: osvežavaju se na minut, bez ponovnog učitavanja.</summary>
    public async Task<IActionResult> OnGetOddsAsync(long[] id, CancellationToken ct)
    {
        id = id.Take(PageSizes[^1]).ToArray();
        await using var db = await dbf.CreateDbContextAsync(ct);
        Tz = TimeHelper.Zone((await db.Settings.AsNoTracking().SingleAsync(ct)).TimeZoneId);
        var bets = await db.ValueBets.AsNoTracking().Where(b => id.Contains(b.Id)).ToListAsync(ct);
        return new JsonResult(await OddsNowAsync(db, bets, ct));
    }

    /// <summary>Bez obzira na velika slova i kvačice.</summary>
    static bool Contains(string text, string part) => System.Globalization.CultureInfo.InvariantCulture.CompareInfo
        .IndexOf(text, part, System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;

    /// <summary>Koliko je kvota bila iznad završne fer kvote, u %; null dok je nema.</summary>
    public static decimal? VsClosing(ValueBet b) => ClosingFairOf(b) is { } fair and > 1m ? (b.DomesticPrice / fair - 1m) * 100m : null;

    /// <summary>Završna fer kvota po metodu liste u kojoj je opklada: Shin, power ili ravnomerno.</summary>
    public static decimal? ClosingFairOf(ValueBet b) => BetKinds.Method(b.Kind) switch { "Shin" => b.ClosingFairShin, "Power" => b.ClosingFairPower, _ => b.ClosingFair };

    /// <summary>Koliko dugo je kvota bila iznad granice: „bar 10 min“ (u koracima od 5), a „oko 10 min“ kad je procena; null ako nije praćeno.</summary>
    public static string? AboveLabel(ValueBet b) => b.AboveMinutes is not { } m ? null
        : m >= 5 ? $"{(b.AboveEstimated ? "oko" : "bar")} {(int)(m / 5) * 5} min" : b.AboveEnded || b.CommenceTimeUtc <= DateTime.UtcNow ? "ispod 5 min" : "prati se";

    bool InTable(ValueBet b)
    {
        if (TrajeOd is { } tr && !(b.AboveMinutes >= tr)) return false;
        if ((ZavOd is not null || ZavDo is not null) && VsClosing(b) is null) return false;
        if (ZavOd is { } zo && VsClosing(b) < zo) return false;
        if (ZavDo is { } zd && VsClosing(b) > zd) return false;
        return Rez switch
        {
            "dobitna" => !b.Excluded && b.Result == BetResult.Won, "gubitna" => !b.Excluded && b.Result == BetResult.Lost,
            "ceka" => !b.Excluded && b.Result == BetResult.Pending, "ponistena" => !b.Excluded && b.Result == BetResult.Void,
            "izbacena" => b.Excluded, _ => true,
        };
    }

    static readonly Dictionary<string, Func<ValueBet, object?>> SortKeys = new()
    {
        ["pocetak"] = b => b.CommenceTimeUtc, ["mec"] = b => b.HomeTeam, ["ishod"] = OutcomeLabel, ["pinnacle"] = b => b.SharpPrice, ["promena"] = b => Change(b),
        ["kvota"] = b => b.DomesticPrice, ["fer"] = b => b.EvPct, ["zavrsna"] = b => b.ClosingSharp, ["zavrsnafer"] = b => ClosingFairOf(b),
        ["premazavrsnoj"] = b => VsClosing(b), ["rezultat"] = b => b.Result, ["zarada"] = b => b.Result is BetResult.Won or BetResult.Lost ? b.Profit : null,
    };

    /// <summary>Prazne vrednosti idu na kraj u oba smera; jednake ostaju po vremenu, najnovije prvo.</summary>
    IEnumerable<ValueBet> Sorted(IEnumerable<ValueBet> bets)
    {
        if (Sort is null || !SortKeys.TryGetValue(Sort.TrimStart('-'), out var key)) return bets;
        var order = bets.OrderBy(b => key(b) is null);
        return Sort.StartsWith('-') ? order.ThenByDescending(key) : order.ThenBy(key);
    }

    /// <summary>Prvi klik ređa opadajuće (imena rastuće), drugi obrnuto, treći vraća podrazumevani redosled.</summary>
    public string SortLink(string key)
    {
        var (a, b) = key is "mec" or "ishod" ? (key, "-" + key) : ("-" + key, key);
        return Link(("Sort", Sort == a ? b : Sort == b ? null : a), ("Strana", null)) + "#meci";
    }

    /// <summary>Uključeni filteri za prikaz: naziv, parametri koje × briše i da li važe samo za tabelu.</summary>
    public IEnumerable<(string Label, string[] Keys, bool TableOnly)> ActiveFilters()
    {
        static string N(decimal? v) => v?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        static string Range(string od, string to) => od == "" ? $"do {to}" : to == "" ? $"od {od}" : $"{od} do {to}";
        if (Od is not null || Do is not null) yield return (Range(Od?.ToString("dd.MM.yyyy") ?? "", Do?.ToString("dd.MM.yyyy") ?? ""), ["Od", "Do"], false);
        if (!string.IsNullOrWhiteSpace(Tim)) yield return ($"„{Tim.Trim()}“", ["Tim"], false);
        if (!string.IsNullOrEmpty(Sport)) yield return (Services.Sport.All.FirstOrDefault(s => s.Path == Sport)?.Name ?? Sport, ["Sport"], false);
        if (!string.IsNullOrEmpty(Liga)) yield return (Liga, ["Liga"], false);
        if (!string.IsNullOrEmpty(Ishod)) yield return ("Ishod " + (Outcomes.FirstOrDefault(o => o.Value == Ishod).Label ?? Ishod), ["Ishod"], false);
        if (PinOd is not null || PinDo is not null) yield return ("Pinnacle " + Range(N(PinOd), N(PinDo)), ["PinOd", "PinDo"], false);
        if (PromenaOd is not null || PromenaDo is not null) yield return ($"Promena {Range(N(PromenaOd), N(PromenaDo))} %", ["PromenaOd", "PromenaDo"], false);
        if (KvotaOd is not null || KvotaDo is not null) yield return ("Kvota " + Range(N(KvotaOd), N(KvotaDo)), ["KvotaOd", "KvotaDo"], false);
        if (FerOd is not null || FerDo is not null) yield return ($"Iznad fer {Range(N(FerOd), N(FerDo))} %", ["FerOd", "FerDo"], false);
        if (TrajeOd is { } tr) yield return ($"Iznad fer bar {tr} min", ["TrajeOd"], true);
        if (ZavOd is not null || ZavDo is not null) yield return ($"Prema završnoj fer {Range(N(ZavOd), N(ZavDo))} %", ["ZavOd", "ZavDo"], true);
        if (Results.FirstOrDefault(r => r.Value == Rez) is { Label: { } l }) yield return (l, ["Rez"], true);
    }

    public static readonly (string Value, string Label)[] Results =
        [("dobitna", "Dobitne"), ("gubitna", "Gubitne"), ("ceka", "Na čekanju"), ("ponistena", "Poništene"), ("izbacena", "Izbačene")];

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
        if (PinOd is { } pio && b.SharpPrice < pio) return false;
        if (PinDo is { } pid && b.SharpPrice > pid) return false;
        if (!string.IsNullOrWhiteSpace(Tim) && !Contains($"{b.HomeTeam} {b.AwayTeam} {b.League}", Tim.Trim())) return false;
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
