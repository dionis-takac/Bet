using System.ComponentModel.DataAnnotations;

namespace OddsWatcher.Data;

/// <summary>Liga; služi samo za naziv.</summary>
public class League
{
    public int Id { get; set; }
    [MaxLength(100)] public string SportKey { get; set; } = "";
    [MaxLength(200)] public string Title { get; set; } = "";
    // Kolone iz ranije verzije; ostaju jer su u bazi obavezne.
    public bool Enabled { get; set; }
    public int Priority { get; set; } = 1;
    public bool AvailableInApi { get; set; }
}

/// <summary>Meč koji ima PS3838 i bar jedna domaća kladionica (Mozzart, MaxBet, Starbet).</summary>
public class Match
{
    [MaxLength(100)] public string Id { get; set; } = "";
    [MaxLength(100)] public string SportKey { get; set; } = "";
    [MaxLength(200)] public string HomeTeam { get; set; } = "";
    [MaxLength(200)] public string AwayTeam { get; set; } = "";
    public DateTime CommenceTimeUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>Trenutna i početna kvota po (meč, kladionica, tržište, ishod).</summary>
/// <summary>Kako se meč zove kod domaće kladionice (za kopiranje imena i pretragu na njenom sajtu); briše se zajedno sa mečom.</summary>
public class BookEvent
{
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(50)] public string Bookmaker { get; set; } = "";
    [MaxLength(100)] public string EventId { get; set; } = "";
    [MaxLength(200)] public string HomeTeam { get; set; } = "";
    [MaxLength(200)] public string AwayTeam { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
}

public class OddsCurrent
{
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(50)] public string Bookmaker { get; set; } = "";
    /// <summary>"1X2", "OU" (golovi 0-2 / 3+) ili "ML" (pobednik u košarci i tenisu).</summary>
    [MaxLength(10)] public string Market { get; set; } = "";
    /// <summary>"1","X","2" ili "U" (0-2), "O" (3+).</summary>
    [MaxLength(5)] public string Selection { get; set; } = "";
    public decimal? Point { get; set; }
    public decimal OpeningPrice { get; set; }
    public DateTime OpeningUtc { get; set; }
    public decimal Price { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>Preuzimanje u kom je ishod poslednji put bio u ponudi; isto za sve kladionice tog kruga, jer se po njemu porede.</summary>
    public DateTime LastSeenUtc { get; set; }
    /// <summary>Kad je kvota stvarno preuzeta sa kladionice (ponuda MaxBet-a i Starbet-a može biti starija od kruga); null za redove iz ranije verzije.</summary>
    public DateTime? FetchedUtc { get; set; }
}

/// <summary>Istorija promena kvota (upisuje se samo kad se kvota promeni).</summary>
public class OddsSnapshot
{
    public long Id { get; set; }
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(50)] public string Bookmaker { get; set; } = "";
    [MaxLength(10)] public string Market { get; set; } = "";
    [MaxLength(5)] public string Selection { get; set; } = "";
    public decimal? Point { get; set; }
    public decimal Price { get; set; }
    public DateTime CapturedUtc { get; set; }
}

/// <summary>Poslata notifikacija (sprečava duplo slanje za isti ishod).</summary>
public class AlertSent
{
    public long Id { get; set; }
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(10)] public string Market { get; set; } = "";
    [MaxLength(5)] public string Selection { get; set; } = "";
    /// <summary>Uvek 0; veće vrednosti (i Direction) su stari alarmi na pad kvote.</summary>
    public int ThresholdPct { get; set; }
    public int Direction { get; set; }
    public decimal ReferencePrice { get; set; }
    public decimal SharpPrice { get; set; }
    public decimal? DomesticPrice { get; set; }
    [MaxLength(50)] public string? DomesticBookmaker { get; set; }
    public decimal ChangePct { get; set; }
    public DateTime SentUtc { get; set; }
    public bool Delivered { get; set; }
    /// <summary>null = Mozzart alarm; "shin-maxbet" / "shin-soccerbet" = poseban kanal za tu kladionicu po Shin metodu.</summary>
    [MaxLength(20)] public string? Channel { get; set; }
    /// <summary>Čet i ID poslate poruke, da rezultat posle meča stigne kao odgovor ispod nje (TipResultsWorker).</summary>
    [MaxLength(100)] public string? ChatId { get; set; }
    public long? MessageId { get; set; }
    public DateTime? ResultSentUtc { get; set; }
}

/// <summary>Po kom pravilu je opklada zabeležena: kao Mozzart alarm, rano (bez alarma), ili MaxBet/Starbet po pravilu alarma, samo za evidenciju.</summary>
/// <remarks>Shin… i Power…: kvota te kladionice bar MinDomesticEvPct iznad Pinnacle fer kvote po tom metodu, samo evidencija (svaka kladionica posebno).</remarks>
public enum BetKind
{
    Alarm = 0, Early = 1, MaxBet = 2, Starbet = 3,
    ShinMozzart = 4, PowerMozzart = 5, ShinMaxBet = 6, PowerMaxBet = 7, ShinStarbet = 8, PowerStarbet = 9,
    /// <summary>Posle naglog pada Pinnacle kvote (bar ValueSignals.BigDropPct), dok je kvota kladionice i dalje iznad Pinnacle fer kvote.</summary>
    DropMozzart = 10, DropMaxBet = 11, DropStarbet = 12,
    Soccerbet = 13, ShinSoccerbet = 14, PowerSoccerbet = 15, DropSoccerbet = 16,
}

public static class BetKinds
{
    /// <summary>Evidencija kladionice koja se samo prati.</summary>
    public static BetKind Of(string book) => book switch
    {
        Services.PulseScoreService.MaxBetKey => BetKind.MaxBet,
        Services.PulseScoreService.StarbetKey => BetKind.Starbet,
        Services.PulseScoreService.SoccerbetKey => BetKind.Soccerbet,
        _ => throw new ArgumentOutOfRangeException(nameof(book), book, "nije kladionica koja se samo prati"),
    };

    /// <summary>Kladionica za evidenciju, ili null za Mozzart (alarm i rano).</summary>
    public static string? Book(BetKind kind) => kind switch
    {
        BetKind.MaxBet or BetKind.ShinMaxBet or BetKind.PowerMaxBet or BetKind.DropMaxBet => Services.PulseScoreService.MaxBetKey,
        BetKind.Starbet or BetKind.ShinStarbet or BetKind.PowerStarbet or BetKind.DropStarbet => Services.PulseScoreService.StarbetKey,
        BetKind.Soccerbet or BetKind.ShinSoccerbet or BetKind.PowerSoccerbet or BetKind.DropSoccerbet => Services.PulseScoreService.SoccerbetKey,
        BetKind.ShinMozzart or BetKind.PowerMozzart or BetKind.DropMozzart => Services.PulseScoreService.MozzartKey,
        _ => null,
    };

    /// <summary>"Shin", "Power" ili "Drop" za te liste, inače null.</summary>
    public static string? Method(BetKind kind) => kind switch
    {
        BetKind.ShinMozzart or BetKind.ShinMaxBet or BetKind.ShinStarbet or BetKind.ShinSoccerbet => "Shin",
        BetKind.PowerMozzart or BetKind.PowerMaxBet or BetKind.PowerStarbet or BetKind.PowerSoccerbet => "Power",
        BetKind.DropMozzart or BetKind.DropMaxBet or BetKind.DropStarbet or BetKind.DropSoccerbet => "Drop",
        _ => null,
    };

    /// <summary>Lista Shin, Power ili Drop za kladionicu.</summary>
    public static BetKind Of(string method, string book) => (method, book) switch
    {
        ("Drop", Services.PulseScoreService.MaxBetKey) => BetKind.DropMaxBet,
        ("Drop", Services.PulseScoreService.StarbetKey) => BetKind.DropStarbet,
        ("Drop", Services.PulseScoreService.SoccerbetKey) => BetKind.DropSoccerbet,
        ("Drop", _) => BetKind.DropMozzart,
        ("Shin", Services.PulseScoreService.MaxBetKey) => BetKind.ShinMaxBet,
        ("Shin", Services.PulseScoreService.StarbetKey) => BetKind.ShinStarbet,
        ("Shin", Services.PulseScoreService.SoccerbetKey) => BetKind.ShinSoccerbet,
        ("Shin", _) => BetKind.ShinMozzart,
        (_, Services.PulseScoreService.MaxBetKey) => BetKind.PowerMaxBet,
        (_, Services.PulseScoreService.StarbetKey) => BetKind.PowerStarbet,
        (_, Services.PulseScoreService.SoccerbetKey) => BetKind.PowerSoccerbet,
        _ => BetKind.PowerMozzart,
    };
}

public enum BetResult { Pending = 0, Won = 1, Lost = 2, Void = 3 }

/// <summary>Zamišljena opklada za statistiku. Podaci o meču su kopirani jer se stari mečevi brišu.</summary>
public class ValueBet
{
    public long Id { get; set; }
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(100)] public string SportKey { get; set; } = "";
    [MaxLength(200)] public string League { get; set; } = "";
    [MaxLength(200)] public string HomeTeam { get; set; } = "";
    [MaxLength(200)] public string AwayTeam { get; set; } = "";
    public DateTime CommenceTimeUtc { get; set; }
    [MaxLength(10)] public string Market { get; set; } = "";
    [MaxLength(5)] public string Selection { get; set; } = "";
    public decimal? Point { get; set; }
    public BetKind Kind { get; set; }
    public DateTime FoundUtc { get; set; }
    /// <summary>Pinnacle otvaranje, pa Pinnacle i domaća kvota u trenutku pronalaska.</summary>
    public decimal OpeningPrice { get; set; }
    public decimal SharpPrice { get; set; }
    public decimal DomesticPrice { get; set; }
    /// <summary>Kladionica sa najvećom kvotom u trenutku pronalaska.</summary>
    [MaxLength(50)] public string DomesticBookmaker { get; set; } = "";
    public decimal? FairPrice { get; set; }
    public decimal DropPct { get; set; }
    public decimal EdgePct { get; set; }
    /// <summary>Koliko je domaća kvota iznad Pinnacle kvote bez marže, u %.</summary>
    public decimal? EvPct => FairPrice is > 1m ? (DomesticPrice / FairPrice.Value - 1m) * 100m : null;
    /// <summary>
    /// Od kad do kad je kvota neprekidno bila bar MinDomesticEvPct iznad fer: prva i poslednja provera na kojoj je uslov potvrđen, pa je stvarno trajanje bar toliko.
    /// Null za opklade iz ranije verzije.
    /// </summary>
    public DateTime? AboveSinceUtc { get; set; }
    public DateTime? AboveUntilUtc { get; set; }
    /// <summary>Kvota je u međuvremenu pala ispod granice (ili dugo nije proverena), pa se trajanje više ne produžava.</summary>
    public bool AboveEnded { get; set; }
    /// <summary>Granica (MinDomesticEvPct) u trenutku pronalaska; trajanje se do kraja meri po njoj, i kad se podešavanje promeni.</summary>
    public decimal? AboveMinPct { get; set; }
    /// <summary>Trajanje nije praćeno uživo, nego naknadno procenjeno iz istorije kvota (opklade pre 30.12.2026).</summary>
    public bool AboveEstimated { get; set; }
    public double? AboveMinutes => (AboveUntilUtc - AboveSinceUtc)?.TotalMinutes;
    /// <summary>
    /// Kvota iste kladionice 5, 10, 15 i 30 min posle pronalaska, za pitanje „šta ako se odigra kasnije“. Null ako je meč do tada počeo ili kvota nije poznata.
    /// Upisuje se jednom, posle početka meča (DelayDone), jer se istorija kvota briše posle 30 dana.
    /// </summary>
    public decimal? Price5 { get; set; }
    public decimal? Price10 { get; set; }
    public decimal? Price15 { get; set; }
    public decimal? Price30 { get; set; }
    public bool DelayDone { get; set; }
    /// <summary>Poslednja Pinnacle kvota pre početka i ista bez marže.</summary>
    public decimal? ClosingSharp { get; set; }
    public decimal? ClosingFair { get; set; }
    /// <summary>Ista završna kvota bez marže po power metodu: veći deo marže ide na autsajdera, pa je fer kvota za njega viša nego ravnomerno.</summary>
    public decimal? ClosingFairPower { get; set; }
    /// <summary>Ista završna kvota bez marže po Shin metodu (marža srazmerna „insajderskom“ delu uplata; više na autsajdera, manje nego power).</summary>
    public decimal? ClosingFairShin { get; set; }
    public int? HomeScore { get; set; }
    public int? AwayScore { get; set; }
    public BetResult Result { get; set; }
    public DateTime? SettledUtc { get; set; }
    /// <summary>Ručno izbačeno iz statistike.</summary>
    public bool Excluded { get; set; }

    /// <summary>Dobitak za ulog 1.</summary>
    public decimal Profit => Result switch { BetResult.Won => DomesticPrice - 1m, BetResult.Lost => -1m, _ => 0m };
}

/// <summary>Brojač PulseScore poziva po UTC danu.</summary>
public class ApiKeyUsage
{
    public DateOnly DateUtc { get; set; }
    [MaxLength(16)] public string KeyId { get; set; } = "";
    public int Calls { get; set; }
    public int? HeaderRemaining { get; set; }
    public int? HeaderLimit { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>Podešavanja koja se menjaju iz web interfejsa (jedan red, Id = 1).</summary>
public class AppSettings
{
    public int Id { get; set; } = 1;
    public bool Paused { get; set; }

    // Telegram
    [MaxLength(100)] public string TelegramChatId { get; set; } = "";
    /// <summary>Poseban kanal za MaxBet kvote bar MinDomesticEvPct iznad Pinnacle fer kvote po Shin metodu (lista „Shin · MaxBet“); prazno = ne šalje se.</summary>
    [MaxLength(100)] public string TelegramChatIdShinMaxBet { get; set; } = "";
    /// <summary>Isto za Soccerbet (lista „Shin · Soccerbet“); prazno = ne šalje se.</summary>
    [MaxLength(100)] public string TelegramChatIdShinSoccerbet { get; set; } = "";
    /// <summary>Nedelja (ISO, npr. 2027-W02) za koju je nedeljni presek već poslat.</summary>
    [MaxLength(10)] public string WeeklySummaryWeek { get; set; } = "";

    // Tržišta
    public bool Track1X2 { get; set; } = true;
    public bool TrackGoals { get; set; } = true;
    public decimal GoalsLine { get; set; } = 2.5m;
    public bool TrackBasketball { get; set; } = true;
    public bool TrackTennis { get; set; } = true;
    /// <summary>Stoni tenis: bet365 (PulseScore) prema MaxBet-u, samo evidencija.</summary>
    public bool TrackTableTennis { get; set; } = true;
    public bool TrackHockey { get; set; } = true;

    // Alarm
    /// <summary>Koliko % Mozzart kvota (za evidenciju MaxBet-a i Starbet-a isto, ali bez alarma) mora da bude iznad Pinnacle kvote bez marže.</summary>
    public decimal MinDomesticEvPct { get; set; } = 5m;
    /// <summary>Koliko minuta uslov mora da traje pre alarma, 0 = odmah.</summary>
    public int HoldMinutes { get; set; }
    /// <summary>Javljaj samo u poslednjih N sati pre meča; toliko unapred se i preuzimaju kvote.</summary>
    public int AlertWindowHours { get; set; } = 1;
    /// <summary>Ignoriši kvote veće od ovoga (autsajderi prave šum).</summary>
    public decimal MaxOddsToTrack { get; set; } = 8m;

    // Rano praćenje, samo za statistiku (bez alarma): od EarlyWindowHours do AlertWindowHours pre meča
    public bool EarlyStats { get; set; } = true;
    public decimal EarlyMinEvPct { get; set; } = 10m;
    public int EarlyWindowHours { get; set; } = 3;

    // PulseScore
    /// <summary>Najviše poziva mesečno (besplatno 500, Starter 30.000).</summary>
    public int PulseMonthlyCalls { get; set; } = 500;
    public int PollIntervalMinutes { get; set; } = 5;
    public int LookaheadHours { get; set; } = 12;

    // Noćna pauza (lokalno vreme)
    [MaxLength(64)] public string TimeZoneId { get; set; } = "Europe/Belgrade";
    public int QuietFromHour { get; set; } = 0;
    public int QuietToHour { get; set; } = 9;
}
