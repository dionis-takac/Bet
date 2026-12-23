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
    /// <summary>Ishodi koji ispunjavaju uslov, ali još čekaju potvrdu ili poslednje sate pred meč.</summary>
    public int Waiting { get; private set; }

    public async Task UpdateAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        Current = [];
        Waiting = 0;
        if (!pulse.Active || s.MinDomesticEvPct <= 0) { _since = []; return; }

        var now = clock.GetUtcNow().UtcDateTime;
        // Vreme preuzimanja, a ne ciklusa: bez novih kvota čekanje ne odmiče, a kvote van poslednjeg spiska se ne koriste.
        var at = pulse.LastFetchUtc;
        var rows = await (from o in db.OddsCurrent
                          join m in db.Matches on o.MatchId equals m.Id
                          where (o.Bookmaker == PulseScoreService.SharpKey || o.Bookmaker == PulseScoreService.MozzartKey)
                                && o.LastSeenUtc >= at && m.CommenceTimeUtc > now
                          select new { o, m }).ToListAsync(ct);

        var since = new Dictionary<(string, string, string), DateTime>();
        var held = new List<ValueSignal>();
        foreach (var g in rows.GroupBy(x => (x.o.MatchId, x.o.Market)))
        {
            var m = g.First().m;
            var sharp = g.Where(x => x.o.Bookmaker == PulseScoreService.SharpKey).Select(x => x.o).ToList();
            foreach (var o in sharp.Where(o => o.Price <= s.MaxOddsToTrack))
            {
                var dom = g.FirstOrDefault(x => x.o.Bookmaker == PulseScoreService.MozzartKey && x.o.Selection == o.Selection)?.o;
                if (dom is null || FairPrice(sharp, o.Selection, o.Market) is not decimal fair) continue;
                if (fair < o.Price) continue; // zbir ispod 100%: kvote su uhvaćene usred promene
                var ev = (dom.Price / fair - 1m) * 100m;
                if (ev < s.MinDomesticEvPct) continue;

                var key = (o.MatchId, o.Market, o.Selection);
                var start = since[key] = _since.TryGetValue(key, out var t) ? t : at;
                if (m.CommenceTimeUtc >= now + MinBeforeKickoff && m.CommenceTimeUtc <= now.AddHours(s.AlertWindowHours) && at - start >= TimeSpan.FromMinutes(s.HoldMinutes))
                    held.Add(new ValueSignal(o, dom, m, fair, ev, start));
            }
        }
        _since = since; // ishodi koji više ne ispunjavaju uslov kreću ispočetka
        Current = held;
        Waiting = since.Count - held.Count;
    }

    /// <summary>Fair kvota = 1 / (normalizovana implicitna verovatnoća), multiplikativno uklanjanje marže.</summary>
    public static decimal? FairPrice(List<OddsCurrent> market, string selection, string marketKey)
    {
        if (market.Count < (marketKey == WatcherEngine.Market1X2 ? 3 : 2)) return null;
        var me = market.FirstOrDefault(m => m.Selection == selection);
        return me is null ? null : Math.Round(me.Price * market.Sum(m => 1m / m.Price), 3);
    }
}
