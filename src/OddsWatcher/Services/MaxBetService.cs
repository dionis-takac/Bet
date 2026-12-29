using System.Text.Json.Serialization;

namespace OddsWatcher.Services;

/// <summary>
/// MaxBet ponuda sa REST API-ja koji koristi i njihov sajt (/restapi/offer/sr/sport/{sport}/mob). Adrese nisu zvanično dokumentovane.
/// Kvote su po brojčanim kodovima tipova; ovde se uzimaju samo konačni ishod i golovi 0-2 / 3+.
/// </summary>
public class MaxBetService(IHttpClientFactory httpFactory, IConfiguration config, SettingsCache settings, TimeProvider clock) : OddsFeed(config, settings, clock)
{
    public const string Referer = "https://www.maxbet.rs/sr/sportsko-kladjenje/vremenska-ponuda";

    public override string Key => PulseScoreService.MaxBetKey;
    public override string Name => "MaxBet";

    /// <summary>Oznake sportova na MaxBet-u.</summary>
    static readonly Dictionary<Sport, string> Codes = new()
    {
        [Sport.Football] = "S", [Sport.Basketball] = "B", [Sport.Tennis] = "T", [Sport.Hockey] = "H", [Sport.TableTennis] = "TT",
    };
    public override IReadOnlyCollection<Sport> Sports => Codes.Keys;

    /// <summary>Kodovi konačnog ishoda kakav projekat poredi (Sport.WinnerLabel).</summary>
    static int[] WinnerCodes(Sport sport) =>
        sport == Sport.Basketball ? [50291, 50293] // pobednik sa produžecima
        : sport.ThreeWay ? [1, 2, 3]               // hokej: 60 minuta
        : [1, 3];
    static readonly int[] GoalCodes = [22, 24];    // ug 0-2, ug 3+

    record ApiMatch(long Id, string? Home, string? Away, long KickOffTime, bool Blocked, string? LeagueName, Dictionary<string, decimal>? Odds);
    record Offer([property: JsonPropertyName("esMatches")] List<ApiMatch>? Matches);

    protected override async Task<List<FeedMatch>> DownloadAsync(Sport sport, CancellationToken ct)
    {
        using var res = await httpFactory.CreateClient(nameof(MaxBetService)).GetAsync($"offer/sr/sport/{Codes[sport]}/mob?annex=0", ct);
        var offer = await ReadJsonAsync<Offer>(res, ct);
        return (offer.Matches ?? []).Where(m => !m.Blocked && m.Home is not null && m.Away is not null).Select(m =>
        {
            decimal? P(int code) => m.Odds?.GetValueOrDefault(code.ToString());
            return new FeedMatch(m.Id.ToString(), sport, m.LeagueName ?? "", m.Home!, m.Away!, DateTimeOffset.FromUnixTimeMilliseconds(m.KickOffTime).UtcDateTime,
                All(WinnerCodes(sport).Select(P).ToArray()), sport == Sport.Football ? All(GoalCodes.Select(P).ToArray()) : null);
        }).ToList();
    }
}
