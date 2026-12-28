using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;

namespace OddsWatcher.Services;

/// <summary>Kvota sa MaxBet-a; Line je granica ili hendikep (npr. 220.5) za tipove koji ga imaju.</summary>
/// <param name="Code">MaxBet kod tipa, npr. 1/2/3 za 1/X/2, 50291/50293 za pobednika košarke sa produžecima.</param>
/// <param name="Tip">Oznaka sa sajta, npr. „1", „FTOT1", „OT-".</param>
public record MaxBetOdd(int Code, string Tip, string? Description, decimal? Line, decimal Price);

public record MaxBetMatch(long Id, int MatchCode, Sport Sport, string League, string Home, string Away, DateTime KickoffUtc, List<MaxBetOdd> Odds)
{
    public decimal? Price(int code) => Odds.FirstOrDefault(o => o.Code == code)?.Price;
}

/// <summary>
/// Ponuda sa MaxBet REST API-ja koji koristi i njihov sajt. Adrese nisu zvanično dokumentovane.
/// API je javan, ali stoji iza Cloudflare-a: zahtevi nose zaglavlja pregledača, a kad Cloudflare traži proveru
/// (JavaScript koji HttpClient ne može da izvrši), ne pokušavamo da je zaobiđemo nego MaxBetWorker pauzira.
/// Isključeno dok se u podešavanjima ne postavi MaxBet:Enabled = true; tada se API uopšte ne zove.
/// </summary>
public class MaxBetService(IHttpClientFactory httpFactory, IConfiguration config, TimeProvider clock)
{
    public bool Enabled => config.GetValue<bool>("MaxBet:Enabled");

    /// <summary>MaxBet se zove samo od FromHour do ToHour po beogradskom vremenu (podrazumevano 10–23 h), i to bez obzira na računar sa tunelom.</summary>
    public int FromHour => config.GetValue("MaxBet:FromHour", 10);
    public int ToHour => config.GetValue("MaxBet:ToHour", 23);
    static readonly TimeZoneInfo Belgrade = TimeHelper.Zone("Europe/Belgrade");
    public bool InHours => TimeHelper.InHourRange(TimeHelper.ToLocal(clock.GetUtcNow().UtcDateTime, Belgrade).Hour, FromHour, ToHour);

    /// <summary>Sledeći početak dozvoljenog perioda (FromHour:00), u UTC.</summary>
    public DateTime NextStartUtc()
    {
        var local = TimeHelper.ToLocal(clock.GetUtcNow().UtcDateTime, Belgrade);
        var start = local.Date.AddHours(FromHour);
        return TimeHelper.ToUtc(start > local ? start : start.AddDays(1), Belgrade);
    }

    public const string Referer = "https://www.maxbet.rs/sr/sportsko-kladjenje/vremenska-ponuda";
    static readonly TimeSpan DictionaryEvery = TimeSpan.FromHours(12);

    /// <summary>Oznake sportova na MaxBet-u.</summary>
    public static readonly IReadOnlyDictionary<Sport, string> Codes = new Dictionary<Sport, string>
    {
        [Sport.Football] = "S", [Sport.Basketball] = "B", [Sport.Tennis] = "T", [Sport.Hockey] = "H",
    };

    /// <summary>Kodovi konačnog ishoda kakav projekat poredi (Sport.WinnerLabel): 1/X/2, odnosno pobednik.</summary>
    public static int[] WinnerCodes(Sport sport) =>
        sport == Sport.Basketball ? [50291, 50293] // sa produžecima
        : sport.ThreeWay ? [1, 2, 3]               // hokej: 60 minuta
        : [1, 3];

    /// <summary>Cloudflare je umesto podataka vratio proveru ili zabranu.</summary>
    public class BlockedException(HttpStatusCode status, string reason) : Exception($"MaxBet/Cloudflare: {(int)status} {reason}")
    {
        public HttpStatusCode Status { get; } = status;
    }

    public record Snapshot(DateTime FetchedUtc, List<MaxBetMatch> Matches);

    readonly ConcurrentDictionary<Sport, Snapshot> _latest = new();
    /// <summary>Poslednja uspešno preuzeta ponuda po sportu.</summary>
    public IReadOnlyDictionary<Sport, Snapshot> Latest => _latest;

    record Pick([property: JsonPropertyName("caption")] string? Caption, [property: JsonPropertyName("label")] string? Label);
    record PickGroup([property: JsonPropertyName("sport")] string? Sport, [property: JsonPropertyName("handicapParam")] string? HandicapParam,
        [property: JsonPropertyName("tipTypes")] List<int>? TipTypes);
    record Dict([property: JsonPropertyName("betPickMap")] Dictionary<string, Pick>? Picks,
        [property: JsonPropertyName("betPickGroupMap")] Dictionary<string, PickGroup>? Groups);
    record ApiMatch(long Id, int MatchCode, string? Home, string? Away, long KickOffTime, bool Blocked, string? LeagueName,
        Dictionary<string, decimal>? Odds, Dictionary<string, System.Text.Json.JsonElement>? Params);
    record Offer([property: JsonPropertyName("esMatches")] List<ApiMatch>? Matches);

    /// <summary>Naziv i parametar granice po (sport, kod tipa); grupe tipova ponekad imaju drugu oznaku sporta (npr. „BB"), pa postoji i rezerva samo po kodu.</summary>
    (DateTime FetchedUtc, Dictionary<string, Pick> Picks, Dictionary<(string, int), string> Lines, Dictionary<int, string> AnyLine)? _dict;
    readonly SemaphoreSlim _dictLock = new(1, 1);

    readonly SemaphoreSlim _fetchLock = new(1, 1);

    public DateTime? LastSuccessUtc { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Posle blokade se do ovog trenutka ne šalju zahtevi (postavlja MaxBetWorker).</summary>
    public DateTime BlockedUntilUtc { get; set; }

    /// <summary>Za prikaz u tehničkim detaljima.</summary>
    public string Status(TimeZoneInfo tz)
    {
        if (!Enabled) return "MaxBet: isključen (MaxBet:Enabled), API se ne zove";
        var hours = $" · radi {FromHour:00}–{ToHour:00} h" + (InHours ? "" : ", sada miruje");
        string L(DateTime utc) => TimeHelper.ToLocal(utc, tz).ToString("dd.MM. HH:mm");
        var counts = string.Join(", ", Codes.Keys.Where(_latest.ContainsKey).Select(x => $"{x.Icon} {_latest[x].Matches.Count}"));
        var ok = LastSuccessUtc is { } t ? $"poslednje preuzimanje {L(t)} ({counts})" : "još nije preuzeto";
        var blocked = BlockedUntilUtc > clock.GetUtcNow().UtcDateTime ? $", pauza do {L(BlockedUntilUtc)}" : "";
        var via = config["MaxBet:Proxy"] is { Length: > 0 } p ? $" · preko {p}" : "";
        return $"MaxBet: {ok}{hours}{via}{(LastError is null ? "" : $" · greška: {LastError}")}{blocked}";
    }

    /// <summary>Poslednja ponuda sporta, ili prazno ako je starija od maxAge (preuzimanje ne radi ili je blokirano).</summary>
    public List<MaxBetMatch> Fresh(Sport sport, TimeSpan maxAge) =>
        _latest.TryGetValue(sport, out var x) && clock.GetUtcNow().UtcDateTime - x.FetchedUtc <= maxAge ? x.Matches : [];

    /// <summary>
    /// Kao Fresh, ali bez sveže ponude (npr. odmah posle pokretanja, pre prvog kruga MaxBetWorker-a) je preuzima odmah,
    /// da Pinnacle preuzimanje ne prođe bez MaxBet-a. Za vreme blokade i posle greške vraća prazno umesto da obori Pinnacle.
    /// </summary>
    public async Task<List<MaxBetMatch>> FreshOrFetchAsync(Sport sport, TimeSpan maxAge, CancellationToken ct)
    {
        if (!Enabled || !InHours) return [];
        if (_latest.TryGetValue(sport, out var c) && clock.GetUtcNow().UtcDateTime - c.FetchedUtc <= maxAge) return c.Matches;
        if (clock.GetUtcNow().UtcDateTime < BlockedUntilUtc) return [];
        await _fetchLock.WaitAsync(ct);
        try
        {
            if (_latest.TryGetValue(sport, out var x) && clock.GetUtcNow().UtcDateTime - x.FetchedUtc <= maxAge) return x.Matches;
            return await FetchCoreAsync(sport, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; } // greška je upisana u LastError
        finally { _fetchLock.Release(); }
    }

    /// <summary>Kvote konačnog ishoda redom kao kod Pinnacle-a (1, X, 2 ili 1, 2); null ako neki ishod nije ponuđen.</summary>
    public static decimal[]? Winner(MaxBetMatch m) => All(m, WinnerCodes(m.Sport));

    /// <summary>Ista tržišta kao kod Mozzarta (PulseScoreService.Prices). Golovi samo za granicu 2.5, jer MaxBet tu ima 0-2 i 3+.</summary>
    public static IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> Prices(Sport sport, MaxBetMatch m, Data.AppSettings s)
    {
        if (!sport.ThreeWay)
        {
            if (Winner(m) is not { } w) yield break;
            yield return (WatcherEngine.MarketWinner, "1", null, w[0]);
            yield return (WatcherEngine.MarketWinner, "2", null, w[1]);
            yield break;
        }
        if ((sport != Sport.Football || s.Track1X2) && Winner(m) is { } r)
        {
            yield return (WatcherEngine.Market1X2, "1", null, r[0]);
            yield return (WatcherEngine.Market1X2, "X", null, r[1]);
            yield return (WatcherEngine.Market1X2, "2", null, r[2]);
        }
        if (sport == Sport.Football && s.TrackGoals && s.GoalsLine == 2.5m && All(m, [22, 24]) is { } g) // ug 0-2, ug 3+
        {
            yield return (WatcherEngine.MarketGoals, "U", s.GoalsLine, g[0]);
            yield return (WatcherEngine.MarketGoals, "O", s.GoalsLine, g[1]);
        }
    }

    static decimal[]? All(MaxBetMatch m, int[] codes)
    {
        var p = codes.Select(c => m.Price(c) ?? 0m).ToArray();
        return p.All(x => x > 1m) ? p : null;
    }

    public async Task<List<MaxBetMatch>> FetchAsync(Sport sport, CancellationToken ct)
    {
        await _fetchLock.WaitAsync(ct);
        try { return await FetchCoreAsync(sport, ct); }
        finally { _fetchLock.Release(); }
    }

    async Task<List<MaxBetMatch>> FetchCoreAsync(Sport sport, CancellationToken ct)
    {
        try
        {
            var matches = await DownloadAsync(sport, ct);
            LastSuccessUtc = clock.GetUtcNow().UtcDateTime;
            LastError = null;
            return matches;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastError = ex.Message;
            throw;
        }
    }

    async Task<List<MaxBetMatch>> DownloadAsync(Sport sport, CancellationToken ct)
    {
        var code = Codes[sport];
        var dict = await DictionaryAsync(ct);
        var offer = await GetAsync<Offer>($"offer/sr/sport/{code}/mob?annex=0", ct);

        var matches = (offer.Matches ?? []).Where(m => !m.Blocked && m.Home is not null && m.Away is not null).Select(m =>
        {
            var odds = (m.Odds ?? []).Select(kv =>
            {
                if (!int.TryParse(kv.Key, out var tip) || kv.Value <= 1) return null;
                dict.Picks.TryGetValue($"{tip}_{code}", out var pick);
                var param = dict.Lines.GetValueOrDefault((code, tip)) ?? dict.AnyLine.GetValueOrDefault(tip);
                decimal? line = param is not null && m.Params?.TryGetValue(param, out var p) == true && p.ToString() is { Length: > 0 } s
                    && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var l) ? l : null;
                var description = pick?.Label?.Replace("$h", m.Home).Replace("$a", m.Away).Trim();
                return new MaxBetOdd(tip, pick?.Caption ?? kv.Key, description, line, kv.Value);
            }).OfType<MaxBetOdd>().OrderBy(o => o.Code).ToList();
            return new MaxBetMatch(m.Id, m.MatchCode, sport, m.LeagueName ?? "", m.Home!, m.Away!,
                DateTimeOffset.FromUnixTimeMilliseconds(m.KickOffTime).UtcDateTime, odds);
        }).ToList();

        _latest[sport] = new Snapshot(clock.GetUtcNow().UtcDateTime, matches);
        return matches;
    }

    async Task<(DateTime FetchedUtc, Dictionary<string, Pick> Picks, Dictionary<(string, int), string> Lines, Dictionary<int, string> AnyLine)> DictionaryAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (_dict is { } d && now - d.FetchedUtc < DictionaryEvery) return d;
        await _dictLock.WaitAsync(ct);
        try
        {
            if (_dict is { } d2 && now - d2.FetchedUtc < DictionaryEvery) return d2;
            var data = await GetAsync<Dict>("offer/sr/ttg_lang", ct);
            var lines = new Dictionary<(string, int), string>();
            var any = new Dictionary<int, string>();
            foreach (var g in (data.Groups ?? []).Values.Where(g => g.HandicapParam is not null))
                foreach (var tip in g.TipTypes ?? [])
                {
                    if (g.Sport is not null) lines.TryAdd((g.Sport, tip), g.HandicapParam!);
                    any.TryAdd(tip, g.HandicapParam!);
                }
            _dict = (now, data.Picks ?? [], lines, any);
            return _dict.Value;
        }
        finally { _dictLock.Release(); }
    }

    async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var res = await httpFactory.CreateClient(nameof(MaxBetService)).GetAsync(path, ct);
        // Cloudflare proveru vraća kao HTML (403/503 sa cf-mitigated), a odbijanje zbog broja zahteva kao 429.
        if (res.Headers.TryGetValues("cf-mitigated", out var mitigated))
            throw new BlockedException(res.StatusCode, "provera (" + string.Join(",", mitigated) + ")");
        if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new BlockedException(res.StatusCode, res.ReasonPhrase ?? "");
        res.EnsureSuccessStatusCode();
        if (res.Content.Headers.ContentType?.MediaType != "application/json")
            throw new BlockedException(res.StatusCode, "odgovor nije JSON (" + res.Content.Headers.ContentType?.MediaType + ")");
        return await res.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidDataException("prazan odgovor");
    }
}
