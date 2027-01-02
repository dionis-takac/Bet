namespace OddsWatcher.Services;

/// <summary>
/// Soccerbet ponuda: isti sistem kao MaxBet (/restapi/offer/sr/sport/{sport}/mob, isti kodovi tipova i rezultati po danu),
/// samo su kvote u polju betMap. Sajt nije iza Cloudflare-a, pa zahtevi idu direktno sa servera (Proxy nije potreban).
/// </summary>
public class SoccerbetService(IHttpClientFactory httpFactory, IConfiguration config, SettingsCache settings, TimeProvider clock)
    : MaxBetService(httpFactory, config, settings, clock)
{
    public new const string Referer = "https://www.soccerbet.rs/";

    public override string Key => PulseScoreService.SoccerbetKey;
    public override string Name => "Soccerbet";
    protected override string ClientName => nameof(SoccerbetService);
}
