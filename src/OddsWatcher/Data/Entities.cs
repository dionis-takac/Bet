using System.ComponentModel.DataAnnotations;

namespace OddsWatcher.Data;

/// <summary>Fudbalska liga (PropLine sport_key, npr. soccer_epl).</summary>
public class League
{
    public int Id { get; set; }
    [MaxLength(100)] public string SportKey { get; set; } = "";
    [MaxLength(200)] public string Title { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>1 = normalan, 2 = visok, 3 = najviši prioritet pri raspodeli poziva.</summary>
    public int Priority { get; set; } = 1;
    /// <summary>Da li PropLine trenutno nudi ovu ligu (iz /v1/sports).</summary>
    public bool AvailableInApi { get; set; } = true;
    public DateTime? LastScheduleSyncUtc { get; set; }
    public DateTime? LastOddsPollUtc { get; set; }
}

/// <summary>Meč (PropLine event).</summary>
public class Match
{
    [MaxLength(100)] public string Id { get; set; } = "";
    [MaxLength(100)] public string SportKey { get; set; } = "";
    [MaxLength(200)] public string HomeTeam { get; set; } = "";
    [MaxLength(200)] public string AwayTeam { get; set; } = "";
    public DateTime CommenceTimeUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    /// <summary>Kad smo otkrili da je meč već počeo (i pre zvaničnog vremena); null = nije počeo.</summary>
    public DateTime? StartedUtc { get; set; }
}

/// <summary>Trenutna i početna kvota po (meč, kladionica, tržište, ishod).</summary>
public class OddsCurrent
{
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(50)] public string Bookmaker { get; set; } = "";
    /// <summary>"1X2" ili "OU" (golovi 0-2 / 3+).</summary>
    [MaxLength(10)] public string Market { get; set; } = "";
    /// <summary>"1","X","2" ili "U" (0-2), "O" (3+).</summary>
    [MaxLength(5)] public string Selection { get; set; } = "";
    public decimal? Point { get; set; }
    public decimal OpeningPrice { get; set; }
    public DateTime OpeningUtc { get; set; }
    public decimal Price { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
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

/// <summary>Poslata notifikacija (sprečava duplo slanje za isti prag).</summary>
public class AlertSent
{
    public long Id { get; set; }
    [MaxLength(100)] public string MatchId { get; set; } = "";
    [MaxLength(10)] public string Market { get; set; } = "";
    [MaxLength(5)] public string Selection { get; set; } = "";
    public int ThresholdPct { get; set; }
    /// <summary>-1 = pad kvote, +1 = rast kvote.</summary>
    public int Direction { get; set; }
    public decimal ReferencePrice { get; set; }
    public decimal SharpPrice { get; set; }
    public decimal? DomesticPrice { get; set; }
    public decimal ChangePct { get; set; }
    public DateTime SentUtc { get; set; }
    public bool Delivered { get; set; }
}

/// <summary>Brojač poziva ka PropLine API-ju po UTC danu i API ključu.</summary>
public class ApiKeyUsage
{
    public DateOnly DateUtc { get; set; }
    /// <summary>Skraćeni SHA-256 ključa (sam ključ se ne čuva).</summary>
    [MaxLength(16)] public string KeyId { get; set; } = "";
    public int Calls { get; set; }
    public int? HeaderRemaining { get; set; }
    public int? HeaderLimit { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public enum ReferenceMode
{
    /// <summary>Poredi sa prvom kvotom koju smo videli (otvaranje).</summary>
    Opening = 0,
    /// <summary>Poredi sa kvotom od pre N minuta.</summary>
    Window = 1,
}

/// <summary>Podešavanja koja se menjaju iz web interfejsa (jedan red, Id = 1).</summary>
public class AppSettings
{
    public int Id { get; set; } = 1;
    public bool Paused { get; set; }

    // Telegram
    [MaxLength(100)] public string TelegramChatId { get; set; } = "";

    // Kladionice
    [MaxLength(50)] public string SharpBookmaker { get; set; } = "pinnacle";
    [MaxLength(50)] public string DomesticBookmaker { get; set; } = "mozzart";

    // Tržišta
    public bool Track1X2 { get; set; } = true;
    public bool TrackGoals { get; set; } = true;
    public decimal GoalsLine { get; set; } = 2.5m;

    // Pragovi
    [MaxLength(200)] public string ThresholdsCsv { get; set; } = "10,20,30";
    public ReferenceMode ReferenceMode { get; set; } = ReferenceMode.Opening;
    public int WindowMinutes { get; set; } = 120;
    public bool AlertOnRise { get; set; }
    /// <summary>Šalji samo ako je domaća kvota veća od trenutne Pinnacle kvote.</summary>
    public bool OnlyWhenDomesticHigher { get; set; }
    /// <summary>Minimalni EV domaće kvote naspram Pinnacle "fair" kvote (u %), 0 = isključeno.</summary>
    public decimal MinDomesticEvPct { get; set; }
    /// <summary>Ignoriši kvote veće od ovoga (autsajderi prave šum).</summary>
    public decimal MaxOddsToTrack { get; set; } = 8m;

    // Raspored / budžet
    public int LookaheadHours { get; set; } = 24;
    public int PollIntervalMinutes { get; set; } = 5;
    public int ScheduleRefreshHours { get; set; } = 6;
    /// <summary>Dnevni limit poziva po jednom API ključu.</summary>
    public int DailyCallBudget { get; set; } = 1000;
    /// <summary>Koliko poziva uvek ostaviti neiskorišćeno (sigurnosna rezerva).</summary>
    public int SafetyReserveCalls { get; set; } = 20;

    // Noćna pauza (lokalno vreme)
    [MaxLength(64)] public string TimeZoneId { get; set; } = "Europe/Belgrade";
    public int QuietFromHour { get; set; } = 0;
    public int QuietToHour { get; set; } = 9;
    /// <summary>U noćnoj pauzi radi samo ako neki meč počinje pre ovog sata (lokalno).</summary>
    public int QuietUnlessKickoffBeforeHour { get; set; } = 12;

    public int[] ParseThresholds() =>
        ThresholdsCsv.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim().TrimEnd('%'), out var v) ? v : 0)
            .Where(v => v > 0 && v < 100)
            .Distinct()
            .OrderBy(v => v)
            .ToArray();
}
