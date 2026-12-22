using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace OddsWatcher.Services;

public class PropLineOptions
{
    public string BaseUrl { get; set; } = "https://api.prop-line.com";
    public string ApiKey { get; set; } = "";
    /// <summary>Dodatni ključevi (PropLine:ApiKeys:0, :1 ...); rezerva, koriste se redom tek kad se prethodni potroši.</summary>
    public List<string> ApiKeys { get; set; } = [];

    public IReadOnlyList<string> AllKeys =>
        ApiKeys.Prepend(ApiKey).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct().ToList();
}

// --- DTO (podskup PropLine šeme koji nam treba) ---
public record PlSport(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("active")] bool Active);

public record PlEvent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sport_key")] string SportKey,
    [property: JsonPropertyName("home_team")] string HomeTeam,
    [property: JsonPropertyName("away_team")] string AwayTeam,
    [property: JsonPropertyName("commence_time")] DateTime CommenceTime,
    [property: JsonPropertyName("live")] bool? Live,
    [property: JsonPropertyName("is_outright")] bool? IsOutright,
    [property: JsonPropertyName("bookmakers")] List<PlBookmaker>? Bookmakers);

public record PlScore(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("live")] bool? Live,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("home_score")] int? HomeScore,
    [property: JsonPropertyName("away_score")] int? AwayScore)
{
    static readonly string[] StartedWords = ["live", "progress", "inplay", "half", "final", "finished", "complete", "ended"];

    /// <summary>Meč je počeo (ili završen). Vrednosti statusa nisu dokumentovane, pa se gleda i rezultat.</summary>
    [JsonIgnore]
    public bool HasStarted =>
        Live == true || HomeScore > 0 || AwayScore > 0 ||
        (Status is not null && StartedWords.Any(w => Status.Replace("_", "").Replace("-", "").Contains(w, StringComparison.OrdinalIgnoreCase)));
}

public record PlBookmaker(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("markets")] List<PlMarket> Markets);

public record PlMarket(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("period")] string? Period,
    [property: JsonPropertyName("suspended_at")] DateTime? SuspendedAt,
    [property: JsonPropertyName("outcomes")] List<PlOutcome> Outcomes,
    /// <summary>Popunjeno kod golova pojedinačnog tima (team totals) – njih preskačemo.</summary>
    [property: JsonPropertyName("team")] string? Team = null,
    [property: JsonPropertyName("description")] string? Description = null);

public record PlOutcome(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("price")] decimal? Price,
    [property: JsonPropertyName("price_decimal")] decimal? PriceDecimal,
    [property: JsonPropertyName("point")] decimal? Point,
    /// <summary>"home" / "draw" / "away" kod h2h.</summary>
    [property: JsonPropertyName("side")] string? Side = null)
{
    /// <summary>PropLine vraća američke kvote; pretvaramo u decimalne.</summary>
    public decimal? Decimal
    {
        get
        {
            if (PriceDecimal is > 1m) return Math.Round(PriceDecimal.Value, 3);
            if (Price is null || Price == 0) return null;
            var p = Price.Value;
            var d = p > 0 ? 1m + p / 100m : 1m + 100m / Math.Abs(p);
            return Math.Round(d, 3);
        }
    }
}

public class PropLineQuotaException(string message) : Exception(message);

/// <summary>
/// Tanak HTTP klijent ka PropLine API-ju. Svaki poziv se broji u <see cref="QuotaManager"/>
/// i čitaju se X-Daily-* zaglavlja da bi budžet bio tačan.
/// </summary>
public class PropLineClient(HttpClient http, IOptionsMonitor<PropLineOptions> options, QuotaManager quota, ILogger<PropLineClient> log)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsConfigured => options.CurrentValue.AllKeys.Count > 0;

    public Task<List<PlSport>> GetSportsAsync(CancellationToken ct) =>
        GetAsync<List<PlSport>>("/v1/sports", ct);

    public Task<List<PlEvent>> GetEventsAsync(string sportKey, CancellationToken ct) =>
        GetAsync<List<PlEvent>>($"/v1/sports/{Uri.EscapeDataString(sportKey)}/events", ct);

    /// <summary>Rezultati i status mečeva lige (1 poziv).</summary>
    public Task<List<PlScore>> GetScoresAsync(string sportKey, CancellationToken ct) =>
        GetAsync<List<PlScore>>($"/v1/sports/{Uri.EscapeDataString(sportKey)}/scores?days_from=1", ct);

    /// <summary>
    /// Jedan poziv = sve utakmice lige, oba tržišta, obe kladionice.
    /// </summary>
    public Task<List<PlEvent>> GetOddsAsync(string sportKey, IEnumerable<string> markets, IEnumerable<string> bookmakers, CancellationToken ct)
    {
        var q = $"markets={Uri.EscapeDataString(string.Join(',', markets))}" +
                $"&bookmakers={Uri.EscapeDataString(string.Join(',', bookmakers))}";
        return GetAsync<List<PlEvent>>($"/v1/sports/{Uri.EscapeDataString(sportKey)}/odds?{q}", ct);
    }

    async Task<T> GetAsync<T>(string pathAndQuery, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!IsConfigured)
            throw new InvalidOperationException("PropLine:ApiKey nije podešen.");

        // Potrošen ili neispravan ključ se isključuje do reseta, pa se isti poziv ponavlja sledećim ključem.
        while (true)
        {
            var key = await quota.TryReserveAsync(ct)
                ?? throw new PropLineQuotaException("Dnevni budžet PropLine poziva je potrošen (ili nijedan ključ nije ispravan).");
            var (ok, result) = await SendAsync<T>(o, key, pathAndQuery, ct);
            if (ok) return result!;
        }
    }

    /// <summary>Vraća Ok = false ako ključ više nije upotrebljiv danas i treba probati sledeći.</summary>
    async Task<(bool Ok, T? Result)> SendAsync<T>(PropLineOptions o, string key, string pathAndQuery, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, o.BaseUrl.TrimEnd('/') + pathAndQuery);
        req.Headers.Add("X-API-Key", key);
        using var resp = await http.SendAsync(req, ct);

        await quota.RecordHeadersAsync(key,
            HeaderInt(resp, "X-Daily-Remaining"),
            HeaderInt(resp, "X-Daily-Limit"),
            HeaderInt(resp, "X-Daily-Used"), ct);

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            if (body.Contains("daily_limit_exceeded"))
            {
                await quota.MarkExhaustedAsync(key, ct);
                return (false, default);
            }
            throw new PropLineQuotaException($"PropLine 429: {Trim(body)}");
        }
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            log.LogWarning("PropLine je odbio ključ br. {Number} (401), ne koristi se do reseta.", o.AllKeys.ToList().IndexOf(key) + 1);
            await quota.MarkExhaustedAsync(key, ct);
            return (false, default);
        }
        if (!resp.IsSuccessStatusCode)
        {
            log.LogWarning("PropLine {Status} za {Path}: {Body}", (int)resp.StatusCode, pathAndQuery, Trim(body));
            throw new HttpRequestException($"PropLine {(int)resp.StatusCode}: {Trim(body)}", null, resp.StatusCode);
        }
        return (true, JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("Prazan odgovor PropLine."));
    }

    static int? HeaderInt(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) &&
        int.TryParse(v.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;
}
