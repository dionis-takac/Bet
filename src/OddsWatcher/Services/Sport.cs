namespace OddsWatcher.Services;

/// <summary>Sport koji se prati. Fudbal u ključu lige nema oznaku, jer su tako upisani raniji mečevi.</summary>
/// <param name="Path">Deo adrese na PulseScore-u.</param>
/// <param name="ThreeWay">Da li postoji nerešen ishod (1/X/2); inače se poredi samo pobednik meča.</param>
/// <param name="WinnerLabel">Tačan naziv tržišta, da se na Mozzartu ne odigra slično.</param>
/// <param name="MaxTimeDiff">Koliko se vreme početka sme razlikovati između kladionica.</param>
/// <param name="MaxPages">Najviše strana (po 30 mečeva) u jednom preuzimanju, da gužva ne uspori alarme; prednost imaju mečevi koji pre počinju.</param>
/// <param name="People">Imena igrača: kladionice različito ređaju ime i prezime.</param>
public record Sport(string Path, string Name, string Icon, bool ThreeWay, string WinnerLabel, TimeSpan MaxTimeDiff, int MaxPages, bool People = false)
{
    public static readonly Sport Football = new("soccer", "Fudbal", "⚽", true, "Konačan ishod", TimeSpan.FromMinutes(20), 3);
    /// <summary>Samo pobednik sa produžecima: poene i hendikep Mozzart računa bez produžetaka, a Pinnacle sa njima.</summary>
    public static readonly Sport Basketball = new("basketball", "Košarka", "🏀", false, "Pobednik meča sa ev. produžecima", TimeSpan.FromMinutes(20), 1);
    public static readonly Sport Tennis = new("tennis", "Tenis", "🎾", false, "Pobednik meča", TimeSpan.FromHours(3), 1, People: true);

    public static readonly Sport[] All = [Football, Basketball, Tennis];

    public string WinnerMarket => ThreeWay ? WatcherEngine.Market1X2 : WatcherEngine.MarketWinner;
    public string LeaguePrefix => this == Football ? PulseScoreService.Prefix : $"{PulseScoreService.Prefix}{Path}:";

    public static Sport Of(string sportKey) =>
        All.FirstOrDefault(x => x != Football && sportKey.StartsWith(x.LeaguePrefix, StringComparison.Ordinal)) ?? Football;
}
