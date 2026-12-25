using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Mozzart kvota koja je dovoljno dugo iznad Pinnacle fer kvote.</summary>
public record ValueSignal(OddsCurrent Sharp, OddsCurrent Domestic, Match Match, decimal Fair, decimal EvPct, DateTime SinceUtc);

/// <summary>
/// Traži ishode na kojima je Mozzart kvota bar MinDomesticEvPct iznad Pinnacle fer kvote.
/// Signal važi tek kad uslov potraje HoldMinutes (0 = odmah) i kad meč uđe u poslednjih AlertWindowHours.
/// Početak uslova se čuva u memoriji, pa posle restarta čekanje kreće ispočetka.
/// </summary>
public class ValueSignals(PulseScoreService pulse, TimeProvider clock)
{
    /// <summary>Kasnije od ovoga nema vremena da se odigra, pa se ne javlja i ne beleži.</summary>
    public static readonly TimeSpan MinBeforeKickoff = TimeSpan.FromMinutes(5);

    Dictionary<(string MatchId, string Market, string Selection), DateTime> _since = [];

    /// <summary>Signali iz poslednjeg ciklusa.</summary>
    public IReadOnlyList<ValueSignal> Current { get; private set; } = [];
    /// <summary>Ranije pre meča i sa većim pragom; samo za statistiku, bez alarma.</summary>
    public IReadOnlyList<ValueSignal> Early { get; private set; } = [];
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
                          where (o.Bookmaker == PulseScoreService.SharpKey || o.Bookmaker == PulseScoreService.MozzartKey)
                                && o.LastSeenUtc >= oldest && m.CommenceTimeUtc > now
                          select new { o, m }).ToListAsync(ct);

        var since = new Dictionary<(string, string, string), DateTime>();
        var held = new List<ValueSignal>();
        var early = new List<ValueSignal>();
        foreach (var g in rows.GroupBy(x => (x.o.MatchId, x.o.Market)))
        {
            var m = g.First().m;
            if (!fetched.TryGetValue(Sport.Of(m.SportKey), out var at)) continue;
            var sharp = g.Where(x => x.o.LastSeenUtc >= at && x.o.Bookmaker == PulseScoreService.SharpKey).Select(x => x.o).ToList();
            foreach (var o in sharp.Where(o => o.Price <= s.MaxOddsToTrack))
            {
                var dom = g.FirstOrDefault(x => x.o.LastSeenUtc >= at && x.o.Bookmaker == PulseScoreService.MozzartKey && x.o.Selection == o.Selection)?.o;
                if (dom is null || FairPrice(sharp, o.Selection, o.Market) is not decimal fair) continue;
                if (fair < o.Price) continue; // zbir ispod 100%: kvote su uhvaćene usred promene
                var ev = (dom.Price / fair - 1m) * 100m;
                if (s.EarlyStats && ev >= s.EarlyMinEvPct && m.CommenceTimeUtc > now.AddHours(s.AlertWindowHours) && m.CommenceTimeUtc <= now.AddHours(s.EarlyWindowHours))
                    early.Add(new ValueSignal(o, dom, m, fair, ev, at));
                if (ev < s.MinDomesticEvPct) continue;

                var key = (o.MatchId, o.Market, o.Selection);
                var start = since[key] = _since.TryGetValue(key, out var t) ? t : at;
                if (m.CommenceTimeUtc >= now + MinBeforeKickoff && m.CommenceTimeUtc <= now.AddHours(s.AlertWindowHours) && at - start >= TimeSpan.FromMinutes(s.HoldMinutes))
                    held.Add(new ValueSignal(o, dom, m, fair, ev, start));
            }
        }
        if (!partial) _since = since; // ishodi koji više ne ispunjavaju uslov kreću ispočetka
        Current = held;
        Early = early;
        Waiting = since.Count - held.Count;
    }

    /// <summary>
    /// Kvota bez marže, „power“ metoda: verovatnoće 1/kvota se dižu na isti stepen k tako da zbir bude 1.
    /// Autsajderima tako pripadne više marže nego favoritima; ravnomerna raspodela je visoke kvote prikazivala boljim nego što jesu.
    /// </summary>
    public static decimal? FairPrice(List<OddsCurrent> market, string selection, string marketKey)
    {
        if (market.Count < (marketKey == WatcherEngine.Market1X2 ? 3 : 2)) return null;
        var me = market.FirstOrDefault(m => m.Selection == selection);
        if (me is null || market.Any(m => m.Price <= 1m)) return null;

        // Njutnov metod; zbir je opadajuća konveksna funkcija od k, pa uvek konvergira.
        var logs = market.Select(m => -Math.Log((double)m.Price)).ToArray();
        var k = 1.0;
        for (var i = 0; i < 50; i++)
        {
            var step = (logs.Sum(l => Math.Exp(k * l)) - 1) / -logs.Sum(l => l * Math.Exp(k * l));
            k += step;
            if (Math.Abs(step) < 1e-10) break;
        }
        var fair = Math.Pow((double)me.Price, k);
        return double.IsFinite(fair) && fair < 100_000 ? Math.Round((decimal)fair, 3) : null;
    }
}
