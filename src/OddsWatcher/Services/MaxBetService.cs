using System.Text.Json.Serialization;

namespace OddsWatcher.Services;

/// <summary>
/// MaxBet ponuda sa REST API-ja koji koristi i njihov sajt (/restapi/offer/sr/sport/{sport}/mob). Adrese nisu zvanično dokumentovane.
/// Kvote su po brojčanim kodovima tipova; ovde se uzimaju samo konačni ishod i golovi 0-2 / 3+.
/// </summary>
public class MaxBetService(IHttpClientFactory httpFactory, IConfiguration config, SettingsCache settings, TimeProvider clock) : OddsFeed(config, settings, clock)
{
    /// <summary>Imenovani HttpClient (Program.cs); Soccerbet ima svoj.</summary>
    protected virtual string ClientName => nameof(MaxBetService);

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

    /// <summary>Kvote su u Odds (MaxBet) ili u BetMap[kod]["NULL"].ov (Soccerbet, starija verzija istog sistema).</summary>
    record ApiMatch(long Id, string? Home, string? Away, long KickOffTime, bool Blocked, string? LeagueName, Dictionary<string, decimal>? Odds,
        Dictionary<string, Dictionary<string, BetPick>>? BetMap);
    record BetPick([property: JsonPropertyName("ov")] decimal? Ov);
    /// <summary>Rezultat po delu igre (hs domaćin, as gost; -1/-2 = nema), p stanje („END“ završen, „DELAYED“ odložen).</summary>
    record MatchResult([property: JsonPropertyName("p")] string? Phase, [property: JsonPropertyName("hs")] Dictionary<string, int>? Home, [property: JsonPropertyName("as")] Dictionary<string, int>? Away);
    record ResultMatch(string? Home, string? Away, long KickOffTime, string? Sport, string? LeagueName, MatchResult? MatchResult);
    record Results(Dictionary<string, List<ResultMatch>>? ResultsMap);

    /// <summary>
    /// /restapi/results/sr/day/dd.MM.yyyy. — svi rezultati dana. Za opkladu: fudbal FULLTIME (90 min), košarka OVERTIME (sa produžecima),
    /// hokej END_OF_THIRD_PERIOD (60 min), tenis i stoni tenis FULLTIME_SETS. Rezultat uživo se odavde ne uzima (polja tokom meča nisu jasna).
    /// </summary>
    public override async Task<List<BookResult>> ResultsAsync(DateOnly day, CancellationToken ct)
    {
        using var res = await httpFactory.CreateClient(ClientName).GetAsync($"results/sr/day/{day:dd.MM.yyyy}.", ct);
        var data = await ReadJsonAsync<Results>(res, ct);
        var codes = Codes.ToDictionary(x => x.Value, x => x.Key);
        var list = new List<BookResult>();
        foreach (var (code, matches) in data.ResultsMap ?? [])
        {
            if (!codes.TryGetValue(code, out var sport)) continue;
            var key = sport == Sport.Football ? "FULLTIME" : sport == Sport.Basketball ? "OVERTIME" : sport == Sport.Hockey ? "END_OF_THIRD_PERIOD" : "FULLTIME_SETS";
            foreach (var m in matches)
            {
                if (m.Home is null || m.Away is null || m.MatchResult is not { } r) continue;
                int h = r.Home?.GetValueOrDefault(key, -1) ?? -1, a = r.Away?.GetValueOrDefault(key, -1) ?? -1;
                (int, int)? final = r.Phase == "END" && h >= 0 && a >= 0 ? (h, a) : null;
                list.Add(new(Name, sport, m.LeagueName ?? "", m.Home, m.Away, DateTimeOffset.FromUnixTimeMilliseconds(m.KickOffTime).UtcDateTime, final, null, r.Phase == "DELAYED"));
            }
        }
        return list;
    }
    record Offer([property: JsonPropertyName("esMatches")] List<ApiMatch>? Matches);

    protected override async Task<List<FeedMatch>> DownloadAsync(Sport sport, CancellationToken ct)
    {
        using var res = await httpFactory.CreateClient(ClientName).GetAsync($"offer/sr/sport/{Codes[sport]}/mob?annex=0", ct);
        var offer = await ReadJsonAsync<Offer>(res, ct);
        return (offer.Matches ?? []).Where(m => !m.Blocked && m.Home is not null && m.Away is not null).Select(m =>
        {
            decimal? P(int code) => m.Odds?.GetValueOrDefault(code.ToString()) is decimal d and > 0 ? d
                : m.BetMap?.GetValueOrDefault(code.ToString())?.GetValueOrDefault("NULL")?.Ov;
            return new FeedMatch(m.Id.ToString(), sport, m.LeagueName ?? "", m.Home!, m.Away!, DateTimeOffset.FromUnixTimeMilliseconds(m.KickOffTime).UtcDateTime,
                All(WinnerCodes(sport).Select(P).ToArray()), sport == Sport.Football ? All(GoalCodes.Select(P).ToArray()) : null);
        }).ToList();
    }
}
