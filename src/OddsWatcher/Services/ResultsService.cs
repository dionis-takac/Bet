using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Konačni rezultati sa LiveScore-a: jedan poziv vraća sve mečeve jednog sporta za ceo dan. Ne troši PulseScore pozive
/// i ne zauzima njegov red (na Starteru 1 poziv u minutu), pa rezultati ne usporavaju kvote.
/// Adresa nije zvanično dokumentovana: ako prestane da radi, opklade ostaju na čekanju, a alarmi rade i dalje.
/// </summary>
public class ResultsService(IHttpClientFactory httpFactory, TimeProvider clock)
{
    static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

    record Team([property: JsonPropertyName("Nm")] string? Name);
    record Event(
        [property: JsonPropertyName("T1")] List<Team>? Home, [property: JsonPropertyName("T2")] List<Team>? Away,
        [property: JsonPropertyName("Tr1")] string? HomeTotal, [property: JsonPropertyName("Tr2")] string? AwayTotal,
        [property: JsonPropertyName("Tr1OR")] string? HomeRegular, [property: JsonPropertyName("Tr2OR")] string? AwayRegular,
        [property: JsonPropertyName("Epr")] int Phase, [property: JsonPropertyName("Esd")] long Start);
    record Stage([property: JsonPropertyName("Cnm")] string? Country, [property: JsonPropertyName("Snm")] string? Name, [property: JsonPropertyName("Events")] List<Event>? Events);
    record Day([property: JsonPropertyName("Stages")] List<Stage>? Stages);

    /// <summary>Meč sa spiska; rezultat je null dok se ne završi.</summary>
    record Item(TeamMatcher.Team2 Key, (int Home, int Away)? Score);

    readonly Dictionary<(Sport, DateOnly), (DateTime FetchedUtc, List<Item> Items)> _days = [];

    /// <summary>Rezultati završenih mečeva po ID-u; meča nema u odgovoru dok se ne završi ili ako nije nađen.</summary>
    public async Task<Dictionary<string, (int Home, int Away)>> FindAsync(Sport sport, DateOnly dayUtc, IEnumerable<ValueBet> bets, CancellationToken ct)
    {
        var matches = bets.DistinctBy(b => b.MatchId).ToList();
        var items = await DayAsync(sport, dayUtc, ct);
        static TeamMatcher.Team2 Key(ValueBet b) => new(b.League, b.HomeTeam, b.AwayTeam, b.CommenceTimeUtc);
        var pairs = TeamMatcher.Pair(matches, Key, items, i => i.Key, sport.MaxTimeDiff, sport.People);
        if (!sport.People)
        {
            var free = items.Except(pairs.Select(p => p.B)).ToList();
            foreach (var m in matches.Except(pairs.Select(p => p.A)).ToList())
                if (free.Where(i => TeamMatcher.SharesTeam(Key(m), i.Key, sport.MaxTimeDiff)).Take(2).ToList() is [var only]) pairs.Add((m, only));
        }
        return pairs.Where(p => p.B.Score is not null).ToDictionary(p => p.A.MatchId, p => p.B.Score!.Value);
    }

    async Task<List<Item>> DayAsync(Sport sport, DateOnly day, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (_days.TryGetValue((sport, day), out var c) && now - c.FetchedUtc < RefreshEvery) return c.Items;

        var data = await httpFactory.CreateClient(nameof(ResultsService))
            .GetFromJsonAsync<Day>($"v1/api/app/date/{sport.ResultsPath ?? sport.Path}/{day:yyyyMMdd}/0?MD=1", ct);
        var items = (data?.Stages ?? throw new InvalidDataException("neočekivan odgovor"))
            .SelectMany(s => (s.Events ?? []).Select(e => Parse(sport, s, e))).OfType<Item>().ToList();

        foreach (var old in _days.Keys.Where(k => k.Item2 < day.AddDays(-7)).ToList()) _days.Remove(old);
        _days[(sport, day)] = (now, items);
        return items;
    }

    static Item? Parse(Sport sport, Stage s, Event e)
    {
        if (e.Home?.FirstOrDefault()?.Name is not { } home || e.Away?.FirstOrDefault()?.Name is not { } away) return null;
        if (!DateTime.TryParseExact(e.Start.ToString(CultureInfo.InvariantCulture), "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var start)) return null;

        // Fudbalske opklade važe za 90 minuta, hokejaške za 60, a košarkaške sa produžecima.
        var (h, a) = sport.ThreeWay ? (e.HomeRegular ?? e.HomeTotal, e.AwayRegular ?? e.AwayTotal) : (e.HomeTotal, e.AwayTotal);
        const int finished = 2; // 0 nije počeo, 1 u toku, 3+ odložen, otkazan ili prekinut
        (int, int)? score = e.Phase == finished && int.TryParse(h, out var x) && int.TryParse(a, out var y) ? (x, y) : null;
        return new(new($"{s.Country} {s.Name}", home, away, start), score);
    }
}
