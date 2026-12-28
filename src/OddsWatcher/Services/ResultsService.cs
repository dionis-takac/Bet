using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Trenutni rezultat meča u toku; Status je minut ili deo igre sa LiveScore-a (npr. „74'“, „HT“, „Q3“).</summary>
public record LiveScore(int Home, int Away, string Status);

/// <summary>Stanje meča na LiveScore-u: Phase 0 nije počeo, 1 u toku, 2 završen, 3+ odložen, otkazan ili prekinut; Final je rezultat za opkladu.</summary>
public record MatchState(int Phase, LiveScore? Live, (int Home, int Away)? Final);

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
        [property: JsonPropertyName("Epr")] int Phase, [property: JsonPropertyName("Esd")] long Start, [property: JsonPropertyName("Eps")] string? Status);
    record Stage([property: JsonPropertyName("Cnm")] string? Country, [property: JsonPropertyName("Snm")] string? Name, [property: JsonPropertyName("Events")] List<Event>? Events);
    record Day([property: JsonPropertyName("Stages")] List<Stage>? Stages);

    /// <summary>Meč sa spiska; rezultat je null dok se ne završi, a Live je trenutni rezultat i stanje (npr. „74'“, „HT“) dok traje.</summary>
    record Item(TeamMatcher.Team2 Key, (int Home, int Away)? Score, LiveScore? Live, int Phase);

    readonly Dictionary<(Sport, DateOnly), (DateTime FetchedUtc, List<Item> Items)> _days = [];
    // Konačne rezultate traži ciklus, a uživo LiveScoresWorker, pa keš dele.
    readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Rezultati završenih mečeva po ID-u; meča nema u odgovoru dok se ne završi ili ako nije nađen.</summary>
    public async Task<Dictionary<string, (int Home, int Away)>> FindAsync(Sport sport, DateOnly dayUtc, IEnumerable<ValueBet> bets, CancellationToken ct) =>
        Match(sport, bets, await DayAsync(sport, dayUtc, RefreshEvery, ct)).Where(p => p.Value.Score is not null).ToDictionary(p => p.Key, p => p.Value.Score!.Value);

    /// <summary>Stanje uparenih mečeva po ID-u, sa spiska starog najviše maxAge (jedan zahtev po sportu i danu); meča koji nije nađen nema.</summary>
    public async Task<Dictionary<string, MatchState>> StatesAsync(Sport sport, DateOnly dayUtc, IEnumerable<ValueBet> bets, TimeSpan maxAge, CancellationToken ct) =>
        Match(sport, bets, await DayAsync(sport, dayUtc, maxAge, ct)).ToDictionary(p => p.Key, p => new MatchState(p.Value.Phase, p.Value.Live, p.Value.Score));

    static Dictionary<string, Item> Match(Sport sport, IEnumerable<ValueBet> bets, List<Item> items)
    {
        var matches = bets.DistinctBy(b => b.MatchId).ToList();
        static TeamMatcher.Team2 Key(ValueBet b) => new(b.League, b.HomeTeam, b.AwayTeam, b.CommenceTimeUtc);
        var pairs = TeamMatcher.Pair(matches, Key, items, i => i.Key, sport.MaxTimeDiff, sport.People);
        if (!sport.People)
        {
            var free = items.Except(pairs.Select(p => p.B)).ToList();
            foreach (var m in matches.Except(pairs.Select(p => p.A)).ToList())
                if (free.Where(i => TeamMatcher.SharesTeam(Key(m), i.Key, sport.MaxTimeDiff)).Take(2).ToList() is [var only]) pairs.Add((m, only));
        }
        return pairs.ToDictionary(p => p.A.MatchId, p => p.B);
    }

    async Task<List<Item>> DayAsync(Sport sport, DateOnly day, TimeSpan maxAge, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { return await DayCoreAsync(sport, day, maxAge, ct); }
        finally { _lock.Release(); }
    }

    async Task<List<Item>> DayCoreAsync(Sport sport, DateOnly day, TimeSpan maxAge, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (_days.TryGetValue((sport, day), out var c) && now - c.FetchedUtc < maxAge) return c.Items;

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
        const int live = 1;
        (int, int)? score = e.Phase == finished && int.TryParse(h, out var x) && int.TryParse(a, out var y) ? (x, y) : null;
        // Uživo ukupan rezultat (sa produžecima, ako ih ima); konačan za opkladu je gore.
        var current = e.Phase == live && int.TryParse(e.HomeTotal, out var lh) && int.TryParse(e.AwayTotal, out var la) ? new LiveScore(lh, la, e.Status ?? "") : null;
        return new(new($"{s.Country} {s.Name}", home, away, start), score, current, e.Phase);
    }
}
