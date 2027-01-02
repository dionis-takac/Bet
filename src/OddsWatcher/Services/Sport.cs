namespace OddsWatcher.Services;

/// <summary>Sport koji se prati. Fudbal u ključu lige nema oznaku, jer su tako upisani raniji mečevi.</summary>
/// <param name="Path">Deo adrese na PulseScore-u.</param>
/// <param name="ThreeWay">Da li postoji nerešen ishod (1/X/2); inače se poredi samo pobednik meča.</param>
/// <param name="WinnerLabel">Tačan naziv tržišta, da se na Mozzartu ne odigra slično.</param>
/// <param name="MaxTimeDiff">Koliko se vreme početka sme razlikovati između kladionica.</param>
/// <param name="MaxPages">Najviše strana (po 30 mečeva) u jednom preuzimanju, da gužva ne uspori alarme; prednost imaju mečevi koji pre počinju.</param>
/// <param name="People">Imena igrača: kladionice različito ređaju ime i prezime.</param>
/// <param name="Period">Period konačnog ishoda na PulseScore-u.</param>
/// <param name="ResultsPath">Deo adrese na LiveScore-u, ako se razlikuje od PulseScore-a.</param>
/// <param name="MinInterval">Najmanji razmak između dva preuzimanja, da sport ne troši previše poziva.</param>
/// <param name="SharpBook">Kladionica na PulseScore-u čija je kvota osnova (fer kvota): Pinnacle (ps3838), a gde ga nema bet365.</param>
/// <param name="Mozzart">Da li se preuzima i Mozzart (alarm); bez njega sport ide samo u evidenciju dodatnih kladionica.</param>
/// <param name="HasResults">Da li LiveScore ima rezultate; bez njih se ishod upisuje samo ručno.</param>
/// <param name="Recheck">Kvota dodatne kladionice mora da bude sveža (ValueSignals.FeedFreshness) i pre tipa se ponovo preuzima; stoni tenis ne, jer tamo domaće kladionice ionako kasne za osnovom.</param>
/// <param name="SaveCalls">Preskače se kad PulseScore potrošnja ide iznad proseka za taj deo meseca, da Mozzart alarmi ne ostanu bez poziva.</param>
public record Sport(string Path, string Name, string Icon, bool ThreeWay, string WinnerLabel, TimeSpan MaxTimeDiff, int MaxPages, bool People = false,
    string Period = "FULL_TIME", string? ResultsPath = null, TimeSpan? MinInterval = null,
    string SharpBook = PulseScoreService.SharpKey, bool Mozzart = true, bool HasResults = true, bool SaveCalls = false, bool Recheck = true)
{
    public static readonly Sport Football = new("soccer", "Fudbal", "⚽", true, "Konačan ishod", TimeSpan.FromMinutes(20), 2);
    /// <summary>Samo pobednik sa produžecima: poene i hendikep Mozzart računa bez produžetaka, a Pinnacle sa njima.</summary>
    public static readonly Sport Basketball = new("basketball", "Košarka", "🏀", false, "Pobednik meča sa ev. produžecima", TimeSpan.FromMinutes(20), 1);
    public static readonly Sport Tennis = new("tennis", "Tenis", "🎾", false, "Pobednik meča", TimeSpan.FromHours(3), 1, People: true);
    /// <summary>Samo 1/X/2 za 60 minuta: Mozzart nema pobednika sa produžecima, a Pinnacle ima oba.</summary>
    public static readonly Sport Hockey = new("ice-hockey", "Hokej", "🏒", true, "Konačan ishod (60 min, bez produžetaka)", TimeSpan.FromMinutes(20), 1,
        Period: "REGULAR_TIME", ResultsPath: "hockey", MinInterval: TimeSpan.FromMinutes(10));
    /// <summary>
    /// Pinnacle (PS3838) na PulseScore-u nema stoni tenis, pa je osnova bet365, a domaća kvota MaxBet; samo evidencija, bez alarma.
    /// Jedna strana (30 mečeva) pokriva ~50 min, što je dovoljno za period alarma. LiveScore nema stoni tenis.
    /// </summary>
    public static readonly Sport TableTennis = new("table-tennis", "Stoni tenis", "🏓", false, "Pobednik meča", TimeSpan.FromMinutes(15), 1, People: true,
        SharpBook: PulseScoreService.Bet365Key, Mozzart: false, HasResults: false, SaveCalls: true, Recheck: false);

    public static readonly Sport[] All = [Football, Basketball, Tennis, Hockey, TableTennis];

    /// <summary>Naziv i kratka oznaka kladionice čija je kvota osnova.</summary>
    public string SharpName => SharpBook == PulseScoreService.Bet365Key ? "bet365" : "Pinnacle";
    public string SharpLabel => SharpBook == PulseScoreService.Bet365Key ? "B365" : "Pin";

    public string WinnerMarket => ThreeWay ? WatcherEngine.Market1X2 : WatcherEngine.MarketWinner;
    public string LeaguePrefix => this == Football ? PulseScoreService.Prefix : $"{PulseScoreService.Prefix}{Path}:";

    public static Sport Of(string sportKey) =>
        All.FirstOrDefault(x => x != Football && sportKey.StartsWith(x.LeaguePrefix, StringComparison.Ordinal)) ?? Football;
}
