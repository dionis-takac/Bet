using System.Collections.Concurrent;
using System.Net.Http.Headers;

namespace OddsWatcher.Services;

/// <summary>
/// Starbet ponuda preko istih poziva koje koristi njihov sajt (ASP.NET „page methods“ na /Oblozuvanje.aspx). Adrese nisu zvanično dokumentovane.
/// Pozivi traže sesijski kolačić, pa se strana za klađenje otvara pre njih, kao u pregledaču. Spisak liga po sportu daje GetSportoviSoLigi,
/// a ponudu svih liga jednog sporta GetLiga. Zbirna ponuda za košarku nema pobednika sa produžecima, pa se on uzima
/// iz svih igara meča (GetTipoviV2), i to samo za mečeve uparene sa Pinnacle-om u poslednjem satu pred početak (CompleteAsync).
/// Ponovo se traži tek kad se promene kvote meča iz zbirne ponude, a najkasnije posle WinnerMax.
/// </summary>
public class StarbetService(IHttpClientFactory httpFactory, IConfiguration config, SettingsCache settings, TimeProvider clock, ILogger<StarbetService> log) : OddsFeed(config, settings, clock)
{
    public const string Page = "https://starbet.rs/Oblozuvanje.aspx";
    static readonly TimeSpan SessionEvery = TimeSpan.FromMinutes(20);
    static readonly TimeSpan MenuEvery = TimeSpan.FromMinutes(30);
    /// <summary>Do WinnerFresh se pobednik ne traži ponovo; posle toga samo ako su se promenile kvote meča iz zbirne ponude, a najkasnije posle WinnerMax.</summary>
    static readonly TimeSpan WinnerFresh = TimeSpan.FromMinutes(4), WinnerMax = TimeSpan.FromMinutes(30);
    /// <summary>Kvote iz zbirne ponude koje se prate za promenu: 1/X/2 bez produžetaka i hendikep.</summary>
    static readonly int[] RegularCodes = [1, 2, 10, 121, 123];

    public override string Key => PulseScoreService.StarbetKey;
    public override string Name => "Starbet";

    /// <summary>Nazivi sportova u Starbet meniju (oznake SID nisu stalne kao nazivi).</summary>
    static readonly Dictionary<string, Sport> SportNames = new()
    {
        ["Fudbal"] = Sport.Football, ["Košarka"] = Sport.Basketball, ["Tenis"] = Sport.Tennis, ["Hokej"] = Sport.Hockey,
    };
    public override IReadOnlyCollection<Sport> Sports => SportNames.Values;

    // Kodovi tipova (TID): 1/X/2 = 1, 2, 10; 0-2 gola = 70, 3+ = 74; pobednik košarke sa produžecima = 927, 928.
    // Tenis trenutno nije u ponudi, pa su 1 i 10 za pobednika pretpostavka po fudbalu i hokeju (bez X).
    static readonly int[] ThreeWay = [1, 2, 10], TwoWay = [1, 10], GoalCodes = [70, 74], BasketballWinner = [927, 928];

    record MenuLeague(int LID);
    record MenuSport(int SID, string? SN, List<MenuLeague>? L);
    record Tip(int TID, decimal? K);
    record Pair(long PID, string? PN, DateTimeOffset DI, string? LN, List<Tip>? T);
    record League(int LID, string? LN, List<Pair>? P);
    record GameTip(int TipID, decimal? Kvota);
    record Game(List<GameTip>? T);

    DateTime _sessionUtc = DateTime.MinValue;
    (DateTime FetchedUtc, Dictionary<Sport, List<int>> Leagues)? _menu;
    readonly ConcurrentDictionary<string, (DateTime FetchedUtc, string Regular, decimal[]? Winner)> _winners = new();
    /// <summary>Kvote iz poslednje zbirne ponude po meču, za proveru da li se meč promenio.</summary>
    readonly ConcurrentDictionary<string, string> _regular = new();

    bool Valid(string id, out decimal[]? winner, out DateTime fetched)
    {
        (winner, fetched) = (null, default);
        if (!_winners.TryGetValue(id, out var c)) return false;
        fetched = c.FetchedUtc;
        var age = Now - c.FetchedUtc;
        if (age >= WinnerMax || age >= WinnerFresh && _regular.GetValueOrDefault(id) != c.Regular) return false;
        winner = c.Winner;
        return true;
    }
    readonly SemaphoreSlim _winnerLock = new(1, 1);

    HttpClient Http => httpFactory.CreateClient(nameof(StarbetService));
    /// <summary>Server traži tačna imena polja (LigaID, parId), a ne camelCase.</summary>
    static readonly System.Text.Json.JsonSerializerOptions ExactNames = new();

    protected override async Task<List<FeedMatch>> DownloadAsync(Sport sport, CancellationToken ct)
    {
        var leagues = (await MenuAsync(ct)).GetValueOrDefault(sport);
        if (leagues is not { Count: > 0 }) return [];
        var data = await PostAsync<List<League>>("GetLiga", new { LigaID = leagues, filter = "0", parId = 0 }, ct);
        // Prazan odgovor za lige koje meni ima znači da je sesija istekla: nova sesija pa još jednom.
        if (data.Count == 0)
        {
            _sessionUtc = DateTime.MinValue;
            data = await PostAsync<List<League>>("GetLiga", new { LigaID = leagues, filter = "0", parId = 0 }, ct);
        }

        var list = new List<FeedMatch>();
        foreach (var l in data)
            foreach (var p in l.P ?? [])
            {
                // „Domaćin : Gost“; ponuda pobednika takmičenja i igrača nema ovakav naziv ili Pinnacle meč za uparivanje.
                if (p.PN?.Split(" : ", 2) is not [var home, var away]) continue;
                decimal? P(int tid) => p.T?.FirstOrDefault(t => t.TID == tid)?.K;
                DateTime fetched = default;
                var winner = sport == Sport.Basketball ? null : All((sport.ThreeWay ? ThreeWay : TwoWay).Select(P).ToArray());
                if (sport == Sport.Basketball)
                {
                    _regular[p.PID.ToString()] = string.Join("|", RegularCodes.Select(P));
                    if (Valid(p.PID.ToString(), out var w, out var at)) (winner, fetched) = (w, at);
                }
                list.Add(new FeedMatch(p.PID.ToString(), sport, p.LN ?? l.LN ?? "", home.Trim(), away.Trim(), p.DI.UtcDateTime,
                    winner, sport == Sport.Football ? All(GoalCodes.Select(P).ToArray()) : null) { FetchedUtc = fetched });
            }
        return list;
    }

    /// <summary>Rezultat sa strane „Rezultati“ (/av1/Results/GetAllFlatSkr): KT konačan (fudbal 90 min), SET po delovima („19:27,26:16,…“),
    /// HET/ETPT produžeci, SMK stanje (makedonski: „Крај“ kraj, „Одложен“ odložen, prazno nije počeo, ostalo u toku).</summary>
    record ResultRow(string? T1, string? T2, string? LN, string? SP, DateTimeOffset P2, string? KT1, string? KT2, string? SET, bool? HET, int? ETPT1, int? ETPT2, string? SMK);

    static readonly Dictionary<string, Sport> ResultSports = new()
    {
        ["Фудбал"] = Sport.Football, ["Кошарка"] = Sport.Basketball, ["Тенис"] = Sport.Tennis, ["Хокеј"] = Sport.Hockey, ["Пинг Понг"] = Sport.TableTennis,
    };

    /// <summary>
    /// Svi rezultati dana jednim pozivom, i uživo. Za opkladu: fudbal KT (90 min), košarka zbir delova sa produžecima,
    /// hokej zbir prve tri trećine (60 min), tenis i stoni tenis KT (setovi).
    /// </summary>
    public override async Task<List<BookResult>> ResultsAsync(DateOnly day, CancellationToken ct)
    {
        await SessionAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"av1/Results/GetAllFlatSkr?DatumParovi={day:MM/dd/yyyy}");
        req.Headers.Add("X-Requested-With", "XMLHttpRequest");
        using var res = await Http.SendAsync(req, ct);
        var rows = await ReadJsonAsync<List<ResultRow>>(res, ct);
        var list = new List<BookResult>();
        foreach (var r in rows)
        {
            if (r.T1 is null || r.T2 is null || r.SP is null || !ResultSports.TryGetValue(r.SP, out var sport)) continue;
            var postponed = r.SMK == "Одложен";
            var done = r.SMK == "Крај";
            var parts = (r.SET ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split(':')).Where(x => x.Length == 2 && int.TryParse(x[0], out _) && int.TryParse(x[1], out _))
                .Select(x => (H: int.Parse(x[0]), A: int.Parse(x[1]))).ToList();
            (int, int)? kt = int.TryParse(r.KT1, out var k1) && int.TryParse(r.KT2, out var k2) ? (k1, k2) : null;
            (int, int)? final = !done ? null
                : sport == Sport.Hockey ? parts.Count >= 3 ? (parts.Take(3).Sum(x => x.H), parts.Take(3).Sum(x => x.A)) : null
                : sport == Sport.Basketball ? parts.Count >= 4 ? (parts.Sum(x => x.H) + (r.HET == true && parts.Count == 4 ? r.ETPT1 ?? 0 : 0), parts.Sum(x => x.A) + (r.HET == true && parts.Count == 4 ? r.ETPT2 ?? 0 : 0)) : kt
                : kt;
            var live = !done && !postponed && r.SMK is { Length: > 0 } && kt is { } c ? $"{c.Item1}:{c.Item2}" : null;
            list.Add(new(Name, sport, r.LN ?? "", r.T1, r.T2, r.P2.UtcDateTime, final, live, postponed));
        }
        return list;
    }

    /// <summary>Pobednik košarke sa produžecima iz svih igara meča; ostali sportovi već imaju sve iz zbirne ponude.</summary>
    public override async Task<FeedMatch> CompleteAsync(FeedMatch m, CancellationToken ct, bool anyHour = false)
    {
        if (m.Sport != Sport.Basketball || m.Winner is not null || !Enabled || !(InHours || anyHour) || Now < BlockedUntilUtc) return m;
        if (Valid(m.Id, out var cached, out var at)) return m with { Winner = cached, FetchedUtc = at };
        await _winnerLock.WaitAsync(ct);
        try
        {
            if (Valid(m.Id, out cached, out at)) return m with { Winner = cached, FetchedUtc = at };
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(800, 2500)), ct); // ne u rafalu
            var games = await PostAsync<List<Game>>("GetTipoviV2", new { PairId = long.Parse(m.Id) }, ct);
            var tips = games.SelectMany(g => g.T ?? []).ToList();
            var winner = All(BasketballWinner.Select(id => tips.FirstOrDefault(t => t.TipID == id)?.Kvota).ToArray());
            _winners[m.Id] = (Now, _regular.GetValueOrDefault(m.Id) ?? "", winner);
            foreach (var old in _winners.Where(x => Now - x.Value.FetchedUtc > TimeSpan.FromHours(3)).Select(x => x.Key).ToList())
            {
                _winners.TryRemove(old, out _);
                _regular.TryRemove(old, out _);
            }
            return m with { Winner = winner, FetchedUtc = Now };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Starbet pobednik za {Match}: {Message}", $"{m.Home} – {m.Away}", ex.Message);
            return m;
        }
        finally { _winnerLock.Release(); }
    }

    async Task<Dictionary<Sport, List<int>>> MenuAsync(CancellationToken ct)
    {
        if (_menu is { } c && Now - c.FetchedUtc < MenuEvery) return c.Leagues;
        var sports = await PostAsync<List<MenuSport>>("GetSportoviSoLigi", new { filter = "0", activeStyle = "img" }, ct);
        var leagues = sports.Where(s => s.SN is not null && SportNames.ContainsKey(s.SN))
            .ToDictionary(s => SportNames[s.SN!], s => (s.L ?? []).Select(l => l.LID).ToList());
        _menu = (Now, leagues);
        return leagues;
    }

    async Task<T> PostAsync<T>(string method, object body, CancellationToken ct)
    {
        await SessionAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"Oblozuvanje.aspx/{method}") { Content = JsonContent.Create(body, options: ExactNames) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        req.Headers.Add("X-Requested-With", "XMLHttpRequest");
        req.Headers.Add("Origin", "https://starbet.rs");
        using var res = await Http.SendAsync(req, ct);
        return await ReadJsonAsync<T>(res, ct);
    }

    /// <summary>Otvara stranu za klađenje kao pregledač, da server da sesijski kolačić (ASP.NET_SessionId).</summary>
    async Task SessionAsync(CancellationToken ct)
    {
        if (Now - _sessionUtc < SessionEvery) return;
        using var req = new HttpRequestMessage(HttpMethod.Get, "Oblozuvanje.aspx");
        req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        using var res = await Http.SendAsync(req, ct);
        if (res.Headers.TryGetValues("cf-mitigated", out var mitigated))
            throw new FeedBlockedException(Name, res.StatusCode, "provera (" + string.Join(",", mitigated) + ")");
        res.EnsureSuccessStatusCode();
        _sessionUtc = Now;
    }
}
