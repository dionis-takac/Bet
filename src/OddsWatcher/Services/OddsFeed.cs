using System.Collections.Concurrent;
using System.Net;

namespace OddsWatcher.Services;

/// <summary>Meč sa dodatne kladionice, sa kvotama koje projekat poredi.</summary>
/// <param name="Winner">Konačni ishod redom kao kod Pinnacle-a (1, X, 2 ili 1, 2), po pravilu iz Sport.WinnerLabel; null ako nije ponuđen.</param>
/// <param name="Goals">0-2 i 3+ gola (fudbal, granica 2.5); null ako nije ponuđeno.</param>
public record FeedMatch(string Id, Sport Sport, string League, string Home, string Away, DateTime KickoffUtc, decimal[]? Winner, decimal[]? Goals)
{
    /// <summary>Kad su kvote preuzete sa sajta; DownloadAsync ga popunjava samo ako je neka kvota iz ranijeg preuzimanja.</summary>
    public DateTime FetchedUtc { get; init; }
}

/// <summary>Rezultat meča sa sajta kladionice: Final je rezultat za opkladu (po istom pravilu kao LiveScore) kad je meč završen, a Live trenutni dok traje.</summary>
/// <param name="Start">Početak, UTC.</param>
public record BookResult(string Book, Sport Sport, string League, string Home, string Away, DateTime Start, (int Home, int Away)? Final, string? Live, bool Postponed);

/// <summary>Cloudflare je umesto podataka vratio proveru ili zabranu.</summary>
public class FeedBlockedException(string feed, HttpStatusCode status, string reason) : Exception($"{feed}/Cloudflare: {(int)status} {reason}");

/// <summary>
/// Dodatna kladionica čije se kvote uzimaju sa API-ja njenog sajta (MaxBet, Starbet): samo za prikaz i evidenciju, bez alarma.
/// Sajtovi stoje iza Cloudflare-a, koji odbija adrese iz data centra, pa zahtevi sa servera idu kroz tunel do kućnog računara (Proxy).
/// Kad Cloudflare ipak traži proveru, ne zaobilazi se nego OddsFeedWorker pauzira.
/// Podešavanja su u odeljku sa imenom kladionice: Enabled (podrazumevano isključeno, tada nema nijednog zahteva) i Proxy.
/// U noćnoj pauzi iz Podešavanja (kao i PulseScore) nema nijednog zahteva, osim na „Proveri sada“.
/// </summary>
public abstract class OddsFeed(IConfiguration config, SettingsCache settings, TimeProvider clock)
{
    /// <summary>Ključ u bazi (OddsCurrent.Bookmaker) i naziv odeljka podešavanja.</summary>
    public abstract string Key { get; }
    public abstract string Name { get; }
    /// <summary>Sportovi koje kladionica ima.</summary>
    public abstract IReadOnlyCollection<Sport> Sports { get; }

    protected IConfiguration Config => config;
    protected TimeProvider Clock => clock;
    protected DateTime Now => clock.GetUtcNow().UtcDateTime;

    public bool Enabled => config.GetValue<bool>($"{Name}:Enabled");
    public string? Proxy => config[$"{Name}:Proxy"] is { Length: > 0 } p ? p : null;

    /// <summary>Van noćne pauze iz Podešavanja (ista kao za PulseScore), bez obzira na računar sa tunelom.</summary>
    public bool InHours => !settings.Quiet(Now);

    /// <summary>Kraj noćne pauze, u UTC.</summary>
    public DateTime NextStartUtc() => settings.QuietEndUtc(Now);

    public record Snapshot(DateTime FetchedUtc, List<FeedMatch> Matches);
    readonly ConcurrentDictionary<Sport, Snapshot> _latest = new();
    readonly SemaphoreSlim _fetchLock = new(1, 1);

    public DateTime? LastSuccessUtc { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Posle blokade se do ovog trenutka ne šalju zahtevi (postavlja OddsFeedWorker).</summary>
    public DateTime BlockedUntilUtc { get; set; }

    /// <summary>Za prikaz u tehničkim detaljima.</summary>
    public string Status(TimeZoneInfo tz)
    {
        if (!Enabled) return $"{Name}: isključen ({Name}:Enabled), API se ne zove";
        string L(DateTime utc) => TimeHelper.ToLocal(utc, tz).ToString("dd.MM. HH:mm");
        var counts = string.Join(", ", Sports.Where(_latest.ContainsKey).Select(x => $"{x.Icon} {_latest[x].Matches.Count}"));
        var ok = LastSuccessUtc is { } t ? $"poslednje preuzimanje {L(t)} ({counts})" : "još nije preuzeto";
        var s = settings.Get();
        var hours = $" · noćna pauza {s.QuietFromHour:00}–{s.QuietToHour:00} h" + (InHours ? "" : ", sada miruje");
        var via = Proxy is { } p ? $" · preko {p}" : "";
        var blocked = BlockedUntilUtc > Now ? $", pauza do {L(BlockedUntilUtc)}" : "";
        return $"{Name}: {ok}{hours}{via}{(LastError is null ? "" : $" · greška: {LastError}")}{blocked}";
    }

    readonly ConcurrentDictionary<Sport, string> _recheck = new();
    readonly SemaphoreSlim _recheckSignal = new(0);

    /// <summary>
    /// Pinnacle krug je našao kandidata za tip, a ova ponuda nije sveža: OddsFeedWorker ove kladionice je odmah, sam za sebe, preuzima ponovo
    /// (WatcherEngine.FeedRecheckedAsync), a Pinnacle krug ne čeka. Isti sport na čekanju se ne dodaje dvaput.
    /// </summary>
    public void RequestRecheck(Sport sport, string why)
    {
        if (_recheck.TryAdd(sport, why)) _recheckSignal.Release();
    }

    /// <summary>Sledeći traženi sport i razlog, ili null kad istekne timeout.</summary>
    public async Task<(Sport Sport, string Why)?> WaitRecheckAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero || !await _recheckSignal.WaitAsync(timeout, ct)) return null;
        foreach (var sport in _recheck.Keys)
            if (_recheck.TryRemove(sport, out var why)) return (sport, why);
        return null;
    }

    /// <summary>Kad je ponuda sporta poslednji put preuzeta, ili null ako još nije.</summary>
    public DateTime? LastFetchUtc(Sport sport) => _latest.TryGetValue(sport, out var x) ? x.FetchedUtc : null;

    /// <summary>Poslednja ponuda sporta, ili prazno ako je starija od maxAge (preuzimanje ne radi ili je blokirano).</summary>
    public List<FeedMatch> Fresh(Sport sport, TimeSpan maxAge) =>
        _latest.TryGetValue(sport, out var x) && Now - x.FetchedUtc <= maxAge ? x.Matches : [];

    /// <summary>
    /// Kao Fresh, ali bez sveže ponude (npr. odmah posle pokretanja, pre prvog kruga OddsFeedWorker-a) je preuzima odmah,
    /// da Pinnacle preuzimanje ne prođe bez nje. Van radnog vremena, za vreme blokade i posle greške vraća prazno umesto da obori Pinnacle.
    /// anyHour: „Proveri sada“ preuzima i van radnog vremena, jer ga pokreće korisnik.
    /// </summary>
    public async Task<List<FeedMatch>> FreshOrFetchAsync(Sport sport, TimeSpan maxAge, CancellationToken ct, bool anyHour = false)
    {
        if (!Enabled || !(InHours || anyHour) || !Sports.Contains(sport)) return [];
        if (_latest.TryGetValue(sport, out var c) && Now - c.FetchedUtc <= maxAge) return c.Matches;
        if (Now < BlockedUntilUtc) return [];
        await _fetchLock.WaitAsync(ct);
        try
        {
            if (_latest.TryGetValue(sport, out var x) && Now - x.FetchedUtc <= maxAge) return x.Matches;
            return await FetchCoreAsync(sport, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; } // greška je upisana u LastError
        finally { _fetchLock.Release(); }
    }

    public async Task<List<FeedMatch>> FetchAsync(Sport sport, CancellationToken ct)
    {
        await _fetchLock.WaitAsync(ct);
        try { return await FetchCoreAsync(sport, ct); }
        finally { _fetchLock.Release(); }
    }

    /// <summary>
    /// Dopuna za mečeve koji su upareni sa Pinnacle-om, kad zbirna ponuda nema sve (Starbet: pobednik košarke sa produžecima).
    /// Zove se samo za njih, da ne ide po jedan zahtev za svaki meč iz ponude.
    /// anyHour: kao u FreshOrFetchAsync, „Proveri sada“ važi i u noćnoj pauzi.
    /// </summary>
    public virtual Task<FeedMatch> CompleteAsync(FeedMatch m, CancellationToken ct, bool anyHour = false) => Task.FromResult(m);

    async Task<List<FeedMatch>> FetchCoreAsync(Sport sport, CancellationToken ct)
    {
        try
        {
            var now = Now; // pre preuzimanja, da kvota ne izgleda svežije nego što jeste
            var matches = (await DownloadAsync(sport, ct)).Select(m => m.FetchedUtc == default ? m with { FetchedUtc = now } : m).ToList();
            _latest[sport] = new Snapshot(Now, matches);
            LastSuccessUtc = Now;
            LastError = null;
            return matches;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastError = ex.Message;
            throw;
        }
    }

    protected abstract Task<List<FeedMatch>> DownloadAsync(Sport sport, CancellationToken ct);

    /// <summary>Svi rezultati jednog dana (po beogradskom vremenu) sa sajta kladionice, jednim pozivom; BookResultsWorker.</summary>
    public abstract Task<List<BookResult>> ResultsAsync(DateOnly day, CancellationToken ct);

    /// <summary>JSON iz odgovora; Cloudflare proveru vraća kao HTML (403/503 sa cf-mitigated), a odbijanje zbog broja zahteva kao 429.</summary>
    protected async Task<T> ReadJsonAsync<T>(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.Headers.TryGetValues("cf-mitigated", out var mitigated))
            throw new FeedBlockedException(Name, res.StatusCode, "provera (" + string.Join(",", mitigated) + ")");
        if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new FeedBlockedException(Name, res.StatusCode, res.ReasonPhrase ?? "");
        res.EnsureSuccessStatusCode();
        if (res.Content.Headers.ContentType?.MediaType != "application/json")
            throw new FeedBlockedException(Name, res.StatusCode, "odgovor nije JSON (" + res.Content.Headers.ContentType?.MediaType + ")");
        return await res.Content.ReadFromJsonAsync<T>(ct) ?? throw new InvalidDataException("prazan odgovor");
    }

    /// <summary>Kvote redom, ili null ako neka nije ponuđena.</summary>
    protected static decimal[]? All(params decimal?[] prices) =>
        prices.All(p => p > 1m) ? prices.Select(p => p!.Value).ToArray() : null;

    /// <summary>Ista tržišta kao kod Mozzarta (PulseScoreService.Prices); golovi samo za granicu 2.5 (0-2 i 3+).</summary>
    public static IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> Prices(Sport sport, FeedMatch m, Data.AppSettings s)
    {
        if (!sport.ThreeWay)
        {
            if (m.Winner is not [var w1, var w2]) yield break;
            yield return (WatcherEngine.MarketWinner, "1", null, w1);
            yield return (WatcherEngine.MarketWinner, "2", null, w2);
            yield break;
        }
        if ((sport != Sport.Football || s.Track1X2) && m.Winner is [var r1, var rx, var r2])
        {
            yield return (WatcherEngine.Market1X2, "1", null, r1);
            yield return (WatcherEngine.Market1X2, "X", null, rx);
            yield return (WatcherEngine.Market1X2, "2", null, r2);
        }
        if (sport == Sport.Football && s.TrackGoals && s.GoalsLine == 2.5m && m.Goals is [var under, var over])
        {
            yield return (WatcherEngine.MarketGoals, "U", s.GoalsLine, under);
            yield return (WatcherEngine.MarketGoals, "O", s.GoalsLine, over);
        }
    }
}
