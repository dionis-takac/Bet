using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Domaća kvota (Mozzart, MaxBet ili Starbet) koja je dovoljno dugo iznad Pinnacle fer kvote.</summary>
public record ValueSignal(OddsCurrent Sharp, OddsCurrent Domestic, Match Match, decimal Fair, decimal EvPct, DateTime SinceUtc);

/// <summary>
/// Traži ishode na kojima je Mozzart kvota bar MinDomesticEvPct iznad Pinnacle fer kvote; samo za njih stiže alarm.
/// MaxBet i Starbet se po istom pravilu samo beleže (Tracked), bez alarma, da se vidi koliko često su iznad.
/// Signal važi tek kad uslov potraje HoldMinutes (0 = odmah) i kad meč uđe u poslednjih AlertWindowHours.
/// Početak uslova se čuva u memoriji, pa posle restarta čekanje kreće ispočetka.
/// </summary>
public class ValueSignals(PulseScoreService pulse, TimeProvider clock)
{
    /// <summary>Kasnije od ovoga nema vremena da se odigra, pa se ne javlja i ne beleži.</summary>
    public static readonly TimeSpan MinBeforeKickoff = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Kvota dodatne kladionice (MaxBet, Starbet, Soccerbet) ulazi u tip i statistiku samo ako je preuzeta posle Pinnacle kvote, ili najviše ovoliko pre nje.
    /// Starija čeka da je worker te kladionice ponovo preuzme (OddsFeed.RequestRecheck), pa tip ode tek sa proverenom kvotom.
    /// </summary>
    public static readonly TimeSpan FeedFreshness = TimeSpan.FromMinutes(1);

    static bool Fresh(Sport sport, OddsCurrent d, DateTime at) =>
        !sport.Recheck || !PulseScoreService.TrackedKeys.Contains(d.Bookmaker) || (d.FetchedUtc ?? DateTime.MinValue) >= at - FeedFreshness;

    /// <summary>Od ovolikog pada Pinnacle kvote meč se posebno označava na strani i u poruci.</summary>
    public const decimal BigDropPct = 5m;

    /// <summary>Pad Pinnacle kvote od prve preuzete do trenutne, u % (plus je pad, minus rast).</summary>
    public static decimal DropPct(OddsCurrent o) => o.OpeningPrice > 1m ? (1m - o.Price / o.OpeningPrice) * 100m : 0m;
    public static bool BigDrop(OddsCurrent o) => DropPct(o) >= BigDropPct;

    Dictionary<(string MatchId, string Market, string Selection, string Book), DateTime> _since = [];

    /// <summary>Signali iz poslednjeg ciklusa.</summary>
    public IReadOnlyList<ValueSignal> Current { get; private set; } = [];
    /// <summary>Ranije pre meča i sa većim pragom; samo za statistiku, bez alarma.</summary>
    public IReadOnlyList<ValueSignal> Early { get; private set; } = [];
    /// <summary>Kladionice koje se samo prate (PulseScoreService.TrackedKeys), po istom pravilu kao alarm, ali samo za evidenciju (bez Telegram poruke).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<ValueSignal>> Tracked { get; private set; } = new Dictionary<string, IReadOnlyList<ValueSignal>>();
    /// <summary>Domaća kvota (svaka kladionica posebno) bar MinDomesticEvPct iznad Pinnacle fer kvote po Shin, odnosno power metodu; samo evidencija, Fair je fer kvota po tom metodu.</summary>
    public IReadOnlyList<ValueSignal> Shin { get; private set; } = [];
    public IReadOnlyList<ValueSignal> Power { get; private set; } = [];
    /// <summary>Posle naglog pada Pinnacle kvote (bar BigDropPct od prve preuzete), dok je domaća kvota i dalje iznad fer: kladionica još nije pratila pad. Samo evidencija.</summary>
    public IReadOnlyList<ValueSignal> Drop { get; private set; } = [];
    /// <summary>Ishodi koji ispunjavaju uslov, ali još čekaju potvrdu ili poslednje sate pred meč.</summary>
    public int Waiting { get; private set; }

    /// <summary>Posle svake preuzete strane: samo mečevi tog sporta koji su u ovom preuzimanju već stigli.</summary>
    public Task UpdatePartialAsync(AppDbContext db, AppSettings s, Sport sport, DateTime fetchedUtc, CancellationToken ct) =>
        UpdateAsync(db, s, new() { [sport] = fetchedUtc }, true, ct);

    public Task UpdateAsync(AppDbContext db, AppSettings s, CancellationToken ct) =>
        UpdateAsync(db, s, Sport.All.Where(x => pulse.LastFetchUtc(x) is not null).ToDictionary(x => x, x => pulse.LastFetchUtc(x)!.Value), false, ct);

    async Task UpdateAsync(AppDbContext db, AppSettings s, Dictionary<Sport, DateTime> fetched, bool partial, CancellationToken ct)
    {
        Current = [];
        Early = [];
        Tracked = new Dictionary<string, IReadOnlyList<ValueSignal>>();
        Shin = [];
        Power = [];
        Drop = [];
        Waiting = 0;
        if (fetched.Count == 0 || s.MinDomesticEvPct <= 0) 
        {
            if (!partial) _since = [];
            return;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        // Vreme preuzimanja, a ne ciklusa: bez novih kvota čekanje ne odmiče, a kvote van poslednjeg spiska se ne koriste.
        var oldest = fetched.Values.Min();
        var rows = await (from o in db.OddsCurrent
                          join m in db.Matches on o.MatchId equals m.Id
                          where (PulseScoreService.SharpKeys.Contains(o.Bookmaker) || PulseScoreService.DomesticKeys.Contains(o.Bookmaker))
                                && o.LastSeenUtc >= oldest && m.CommenceTimeUtc > now
                          select new { o, m }).ToListAsync(ct);

        var since = new Dictionary<(string, string, string, string), DateTime>();
        var held = new List<ValueSignal>();
        var early = new List<ValueSignal>();
        var tracked = new List<ValueSignal>();
        var shinList = new List<ValueSignal>();
        var powerList = new List<ValueSignal>();
        var dropList = new List<ValueSignal>();
        foreach (var g in rows.GroupBy(x => (x.o.MatchId, x.o.Market)))
        {
            var m = g.First().m;
            if (!fetched.TryGetValue(Sport.Of(m.SportKey), out var at)) continue;
            // Osnova je Pinnacle, a za sportove koje on nema (stoni tenis) bet365.
            var sharpBook = Sport.Of(m.SportKey).SharpBook;
            var sharp = g.Where(x => x.o.LastSeenUtc >= at && x.o.Bookmaker == sharpBook).Select(x => x.o).ToList();
            foreach (var o in sharp.Where(o => o.Price <= s.MaxOddsToTrack))
            {
                if (FairPrice(sharp, o.Selection, o.Market) is not decimal fair) continue;
                if (fair < o.Price) continue; // zbir ispod 100%: kvote su uhvaćene usred promene
                var inWindow = m.CommenceTimeUtc >= now + MinBeforeKickoff && m.CommenceTimeUtc <= now.AddHours(s.AlertWindowHours);
                foreach (var (fairBy, list, tag) in new[] { (ShinFair(sharp, o.Selection, o.Market), shinList, ":shin"), (PowerFair(sharp, o.Selection, o.Market), powerList, ":power") })
                    foreach (var book in PulseScoreService.DomesticKeys)
                    {
                        if (fairBy is not decimal f || g.FirstOrDefault(x => x.o.LastSeenUtc >= at && x.o.Bookmaker == book && x.o.Selection == o.Selection)?.o is not { } d) continue;
                        var evBy = (d.Price / f - 1m) * 100m;
                        if (evBy < s.MinDomesticEvPct) continue;
                        var k = (o.MatchId, o.Market, o.Selection, book + tag);
                        var from = since[k] = _since.TryGetValue(k, out var t0) ? t0 : at;
                        if (inWindow && Fresh(Sport.Of(m.SportKey), d, at) && at - from >= TimeSpan.FromMinutes(s.HoldMinutes)) list.Add(new ValueSignal(o, d, m, f, evBy, from));
                    }
                if (inWindow && BigDrop(o))
                    foreach (var book in PulseScoreService.DomesticKeys)
                        if (g.FirstOrDefault(x => x.o.LastSeenUtc >= at && x.o.Bookmaker == book && x.o.Selection == o.Selection)?.o is { } d && d.Price > fair && Fresh(Sport.Of(m.SportKey), d, at))
                            dropList.Add(new ValueSignal(o, d, m, fair, (d.Price / fair - 1m) * 100m, at));
                foreach (var book in PulseScoreService.DomesticKeys)
                {
                    var dom = g.FirstOrDefault(x => x.o.LastSeenUtc >= at && x.o.Bookmaker == book && x.o.Selection == o.Selection)?.o;
                    if (dom is null) continue;
                    var mozzart = book == PulseScoreService.MozzartKey;
                    var ev = (dom.Price / fair - 1m) * 100m;
                    var key = (o.MatchId, o.Market, o.Selection, book);
                    var start = ev >= s.MinDomesticEvPct && _since.TryGetValue(key, out var t) ? t : at;
                    if (mozzart && s.EarlyStats && ev >= s.EarlyMinEvPct && m.CommenceTimeUtc > now.AddHours(s.AlertWindowHours) && m.CommenceTimeUtc <= now.AddHours(s.EarlyWindowHours))
                        early.Add(new ValueSignal(o, dom, m, fair, ev, start));
                    if (ev < s.MinDomesticEvPct) continue;

                    since[key] = start;
                    if (m.CommenceTimeUtc >= now + MinBeforeKickoff && m.CommenceTimeUtc <= now.AddHours(s.AlertWindowHours) && at - start >= TimeSpan.FromMinutes(s.HoldMinutes)
                        && (mozzart || Fresh(Sport.Of(m.SportKey), dom, at)))
                        (mozzart ? held : tracked).Add(new ValueSignal(o, dom, m, fair, ev, start));
                }
            }
        }
        if (!partial) _since = since; // ishodi koji više ne ispunjavaju uslov kreću ispočetka
        Current = held;
        Early = early;
        Tracked = tracked.GroupBy(x => x.Domestic.Bookmaker).ToDictionary(g => g.Key, g => (IReadOnlyList<ValueSignal>)g.ToList());
        Shin = shinList;
        Power = powerList;
        Drop = dropList;
        Waiting = since.Keys.Count(k => k.Item4 == PulseScoreService.MozzartKey) - held.Count;
    }

    /// <summary>Fair kvota = 1 / (normalizovana implicitna verovatnoća), multiplikativno uklanjanje marže.</summary>
    public static decimal? FairPrice(List<OddsCurrent> market, string selection, string marketKey)
    {
        if (market.Count < (marketKey == WatcherEngine.Market1X2 ? 3 : 2)) return null;
        var me = market.FirstOrDefault(m => m.Selection == selection);
        return me is null ? null : Math.Round(me.Price * market.Sum(m => 1m / m.Price), 3);
    }

    /// <summary>
    /// Fer kvota po power metodu: verovatnoće (1/kvota)^k, sa k tako da im je zbir 1. Veći deo marže ide na autsajdera,
    /// što bolje odgovara stvarnim ishodima kod visokih kvota (pristrasnost prema autsajderima); samo za statistiku.
    /// </summary>
    public static decimal? PowerFair(IReadOnlyList<decimal> prices, int index)
    {
        if (prices.Count < 2 || prices.Any(p => p <= 1m) || index < 0 || index >= prices.Count) return null;
        var q = prices.Select(p => 1.0 / (double)p).ToArray();
        double lo = 0.5, hi = 3;
        for (var i = 0; i < 60; i++)
        {
            var k = (lo + hi) / 2;
            if (q.Sum(x => Math.Pow(x, k)) > 1) lo = k; else hi = k;
        }
        return Math.Round((decimal)(1 / Math.Pow(q[index], (lo + hi) / 2)), 3);
    }

    /// <summary>
    /// Fer kvota po Shin metodu: deo uplata z dolazi od „insajdera“, pa je p = (√(z² + 4(1−z)q²/S) − z) / (2(1−z)), q = 1/kvota, S = Σq,
    /// sa z tako da je Σp = 1. Marža ide više na autsajdera nego ravnomerno, a manje nego po power metodu; samo za statistiku.
    /// </summary>
    public static decimal? ShinFair(IReadOnlyList<decimal> prices, int index)
    {
        if (prices.Count < 2 || prices.Any(p => p <= 1m) || index < 0 || index >= prices.Count) return null;
        var q = prices.Select(p => 1.0 / (double)p).ToArray();
        var sum = q.Sum();
        if (sum <= 1) return prices[index]; // bez marže nema šta da se skida
        double P(double z, double x) => (Math.Sqrt(z * z + 4 * (1 - z) * x * x / sum) - z) / (2 * (1 - z));
        double lo = 0, hi = 0.5;
        for (var i = 0; i < 60; i++)
        {
            var z = (lo + hi) / 2;
            if (q.Sum(x => P(z, x)) > 1) lo = z; else hi = z;
        }
        return Math.Round((decimal)(1 / P((lo + hi) / 2, q[index])), 3);
    }

    public static decimal? ShinFair(List<OddsCurrent> market, string selection, string marketKey) =>
        market.Count < (marketKey == WatcherEngine.Market1X2 ? 3 : 2) ? null
            : ShinFair(market.Select(m => m.Price).ToList(), market.FindIndex(m => m.Selection == selection));

    public static decimal? PowerFair(List<OddsCurrent> market, string selection, string marketKey) =>
        market.Count < (marketKey == WatcherEngine.Market1X2 ? 3 : 2) ? null
            : PowerFair(market.Select(m => m.Price).ToList(), market.FindIndex(m => m.Selection == selection));
}
