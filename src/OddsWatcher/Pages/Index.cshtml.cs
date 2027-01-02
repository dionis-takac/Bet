using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class IndexModel(IDbContextFactory<AppDbContext> dbf, WatcherState state, TelegramNotifier telegram, PulseScoreService pulse, IEnumerable<OddsFeed> feeds) : PageModel
{
    /// <param name="Domestic">Mozzart kvote; po njima se računa plus i oznaka za igru, kao za alarm.</param>
    /// <param name="Best">Najveća domaća kvota (Mozzart, MaxBet, Starbet) po ishodu, samo za označavanje.</param>
    /// <param name="Books">Kvote svake domaće kladionice posebno, za prikaz jedne pored druge.</param>
    public record Row(Match Match, string League, DateTime KickoffLocal, Dictionary<string, OddsCurrent> Sharp, Dictionary<string, OddsCurrent> Domestic,
        Dictionary<string, OddsCurrent> Best, Dictionary<string, Dictionary<string, OddsCurrent>> Books)
    {
        public Sport Sport => Sport.Of(Match.SportKey);

        public decimal? Fair(string market, string sel) =>
            ValueSignals.FairPrice(Sharp.Values.Where(o => o.Market == market).ToList(), sel, market);

        /// <summary>Fer kvota po Shin metodu (za MaxBet, Starbet i Soccerbet u „Igraj sada“, kao njihovi Shin kanali).</summary>
        public decimal? ShinFair(string market, string sel) =>
            ValueSignals.ShinFair(Sharp.Values.Where(o => o.Market == market).ToList(), sel, market);

        /// <summary>Najmanja Mozzart kvota po kojoj se igra (fer + traženi %), zaokružena naviše.</summary>
        public decimal? MinPrice(string market, string sel, decimal minEv) =>
            Fair(market, sel) is { } fair ? Math.Ceiling(fair * (100m + minEv)) / 100m : null;

        /// <summary>Jedna kladionica više ne nudi ovaj ishod, pa njena stara kvota ne sme da se poredi sa svežom drugom.</summary>
        public bool Stale(string market, string sel) =>
            Sharp.TryGetValue(market + sel, out var p) && Domestic.TryGetValue(market + sel, out var d)
            && (p.LastSeenUtc - d.LastSeenUtc).Duration() > TimeSpan.FromMinutes(1);

        /// <summary>Najveći pad Pinnacle kvote među ishodima koji se za ovaj sport prikazuju, u %.</summary>
        public decimal MaxDrop() => Columns
            .Select(c => (Market: c.Market == WatcherEngine.Market1X2 ? Sport.WinnerMarket : c.Market, c.Sel))
            .Where(c => Sport.ThreeWay || c.Market == WatcherEngine.MarketWinner && c.Sel != "X")
            .Select(c => Sharp.TryGetValue(c.Market + c.Sel, out var p) ? ValueSignals.DropPct(p) : 0m)
            .DefaultIfEmpty(0m).Max();

        /// <summary>Koliko je Mozzart kvota iznad fer kvote, u %; null ako kvote nisu iz istog preuzimanja.</summary>
        public decimal? Ev(string market, string sel) =>
            !Stale(market, sel) && Domestic.TryGetValue(market + sel, out var d) && Fair(market, sel) is { } fair ? (d.Price / fair - 1m) * 100m : null;

        /// <summary>Isto za bilo koju domaću kladionicu (MaxBet i Starbet se samo prate, bez alarma).</summary>
        public decimal? EvOf(string book, string market, string sel) =>
            Books[book].TryGetValue(market + sel, out var d) && Sharp.TryGetValue(market + sel, out var p)
            && (p.LastSeenUtc - d.LastSeenUtc).Duration() <= TimeSpan.FromMinutes(1) && Fair(market, sel) is { } fair ? (d.Price / fair - 1m) * 100m : null;
    }

    public enum Mark { None, Early, Play }

    /// <summary>Kartica „Igraj sada“: Mozzart po pravilu alarma (ravnomerno), ostale kladionice po Shin metodu, kao njihovi kanali.</summary>
    public record Play(Row Row, string Market, string Sel, string Book, decimal Price, decimal Ev, decimal MinPrice, string? Method);

    public List<Play> Plays()
    {
        var list = new List<Play>();
        var at = (Sport sport) => pulse.LastFetchUtc(sport);
        foreach (var r in Rows)
        {
            foreach (var c in Columns)
            {
                var market = c.Market == WatcherEngine.Market1X2 ? r.Sport.WinnerMarket : c.Market;
                if (MarkOf(r, market, c.Sel) == Mark.Play)
                    list.Add(new Play(r, market, c.Sel, r.Domestic[market + c.Sel].Bookmaker, r.Domestic[market + c.Sel].Price, r.Ev(market, c.Sel) ?? 0m,
                        r.MinPrice(market, c.Sel, S.MinDomesticEvPct) ?? 0m, null));
            }
            var left = r.Match.CommenceTimeUtc - DateTime.UtcNow;
            if (left < ValueSignals.MinBeforeKickoff || left > TimeSpan.FromHours(S.AlertWindowHours) || at(r.Sport) is not { } fetched) continue;
            foreach (var book in PulseScoreService.TrackedKeys)
            {
                // Isti uslovi kao Shin signal: kvote iz poslednjeg preuzimanja, a domaća sveža (osim stonog tenisa); jedna igra po meču i kladionici.
                var best = r.Sharp.Values
                    .Where(p => p.Price <= S.MaxOddsToTrack && p.LastSeenUtc >= fetched && (r.Sport.ThreeWay || p.Market == WatcherEngine.MarketWinner))
                    .Select(p => (p, d: r.Books[book].GetValueOrDefault(p.Market + p.Selection), f: r.ShinFair(p.Market, p.Selection)))
                    .Where(x => x.d is not null && x.f is > 1m && x.d.LastSeenUtc >= fetched
                        && (!r.Sport.Recheck || (x.d.FetchedUtc ?? DateTime.MinValue) >= fetched - ValueSignals.FeedFreshness))
                    .Select(x => (x.p, x.d, f: x.f!.Value, ev: (x.d!.Price / x.f!.Value - 1m) * 100m))
                    .Where(x => x.ev >= S.MinDomesticEvPct)
                    .OrderByDescending(x => x.ev)
                    .FirstOrDefault(); // prazno: default, bez izuzetka (MaxBy na praznom spisku baca)
                if (best.d is { } d)
                    list.Add(new Play(r, best.p.Market, best.p.Selection, book, d.Price, best.ev, Math.Ceiling(best.f * (100m + S.MinDomesticEvPct)) / 100m, "Shin"));
            }
        }
        return list.OrderBy(x => x.Row.Match.CommenceTimeUtc).ToList();
    }

    /// <summary>Isti uslovi kao za alarm: dovoljno iznad fer, kvote iz poslednjeg preuzimanja i dovoljno blizu početka.</summary>
    public Mark MarkOf(Row r, string market, string sel)
    {
        var mark = Qualifies(r, market, sel);
        if (mark != Mark.Play) return mark;
        // Jedna igra po meču: ona za koju je alarm već poslat, a pre alarma ona sa najvećim plusom.
        if (_alerted.TryGetValue(r.Match.Id, out var a)) return a == market + sel ? Mark.Play : Mark.None;
        var best = r.Domestic.Values.Where(d => Qualifies(r, d.Market, d.Selection) == Mark.Play).MaxBy(d => r.Ev(d.Market, d.Selection));
        return best is not null && best.Market == market && best.Selection == sel ? Mark.Play : Mark.None;
    }

    Dictionary<string, string> _alerted = [];

    Mark Qualifies(Row r, string market, string sel)
    {
        if (r.Ev(market, sel) is not { } ev || ev < S.MinDomesticEvPct) return Mark.None;
        var (p, d) = (r.Sharp[market + sel], r.Domestic[market + sel]);
        if (p.Price > S.MaxOddsToTrack || r.Fair(market, sel) < p.Price) return Mark.None;
        if (pulse.LastFetchUtc(r.Sport) is not { } at || p.LastSeenUtc < at || d.LastSeenUtc < at) return Mark.None;
        var left = r.Match.CommenceTimeUtc - DateTime.UtcNow;
        return left < ValueSignals.MinBeforeKickoff ? Mark.None : left <= TimeSpan.FromHours(S.AlertWindowHours) ? Mark.Play : Mark.Early;
    }

    /// <summary>Menja se posle svake preuzete strane i svakog ciklusa; strana po tome zna kada da se osveži.</summary>
    public IActionResult OnGetVersion() => Content(Version);
    public string Version => $"{Math.Max(state.LastCycleUtc?.Ticks ?? 0, state.LastUpdateUtc?.Ticks ?? 0)}";

    public AppSettings S { get; private set; } = new();
    public WatcherState State => state;
    public PulseScoreService Pulse => pulse;
    public IEnumerable<OddsFeed> Feeds => feeds;
    /// <summary>Poslednje stvarno preuzimanje kvota (PulseScore strana, MaxBet ili Starbet), a ne svaki ciklus: u noćnoj pauzi ciklus radi bez poziva.</summary>
    public DateTime? LastFetchUtc => feeds.Select(f => f.LastSuccessUtc).Append(state.LastUpdateUtc).Max();
    public int PulseCalls { get; private set; }
    public List<Row> Rows { get; } = [];
    /// <summary>Imena timova kod domaće kladionice, po (meč, kladionica).</summary>
    public Dictionary<(string MatchId, string Book), BookEvent> Names { get; private set; } = [];
    public bool TelegramOk => telegram.IsConfigured;
    public TimeZoneInfo Tz { get; private set; } = TimeZoneInfo.Local;

    public static readonly (string Market, string Sel, string Label)[] Columns =
    [
        (WatcherEngine.Market1X2, "1", "1"), (WatcherEngine.Market1X2, "X", "X"), (WatcherEngine.Market1X2, "2", "2"),
        (WatcherEngine.MarketGoals, "U", "0-2"), (WatcherEngine.MarketGoals, "O", "3+"),
    ];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        S = await db.Settings.AsNoTracking().SingleAsync(ct);
        Tz = TimeHelper.Zone(S.TimeZoneId);
        PulseCalls = await pulse.CallsThisMonthAsync(db, ct);

        var now = DateTime.UtcNow;
        var until = now.AddHours(S.LookaheadHours);
        var leagues = await db.Leagues.AsNoTracking().ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var matches = await db.Matches.AsNoTracking()
            .Where(m => m.Id.StartsWith(PulseScoreService.Prefix) && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= until)
            .OrderBy(m => m.CommenceTimeUtc).Take(300).ToListAsync(ct);
        var ids = matches.Select(m => m.Id).ToList();
        var odds = (await db.OddsCurrent.AsNoTracking().Where(o => ids.Contains(o.MatchId)).ToListAsync(ct)).ToLookup(o => (o.MatchId, o.Bookmaker));
        Names = (await db.BookEvents.AsNoTracking().Where(e => ids.Contains(e.MatchId)).ToListAsync(ct)).ToDictionary(e => (e.MatchId, e.Bookmaker));

        _alerted = (await db.AlertsSent.AsNoTracking().Where(a => ids.Contains(a.MatchId) && a.ThresholdPct == 0).OrderBy(a => a.SentUtc).ToListAsync(ct))
            .GroupBy(a => a.MatchId).ToDictionary(g => g.Key, g => g.First().Market + g.First().Selection);

        foreach (var m in matches)
            Rows.Add(new Row(m, leagues.GetValueOrDefault(m.SportKey, m.SportKey), TimeHelper.ToLocal(m.CommenceTimeUtc, Tz),
                odds[(m.Id, Sport.Of(m.SportKey).SharpBook)].ToDictionary(o => o.Market + o.Selection),
                odds[(m.Id, PulseScoreService.MozzartKey)].ToDictionary(o => o.Market + o.Selection),
                BestDomestic(PulseScoreService.DomesticKeys.SelectMany(k => odds[(m.Id, k)])),
                PulseScoreService.DomesticKeys.ToDictionary(k => k, k => odds[(m.Id, k)].ToDictionary(o => o.Market + o.Selection))));
    }

    /// <summary>Po ishodu najveća domaća kvota; kvota koju kladionica u poslednjem preuzimanju nije ponudila ne ulazi.</summary>
    static Dictionary<string, OddsCurrent> BestDomestic(IEnumerable<OddsCurrent> odds) =>
        odds.GroupBy(o => o.Market + o.Selection).ToDictionary(g => g.Key, g =>
        {
            var last = g.Max(o => o.LastSeenUtc);
            return g.Where(o => last - o.LastSeenUtc <= TimeSpan.FromMinutes(1)).MaxBy(o => o.Price)!;
        });

    public IActionResult OnPostRunNow()
    {
        state.TriggerNow();
        TempData["Msg"] = "Provera je pokrenuta. Strana se sama osvežava kad stignu nove kvote.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTogglePauseAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.SingleAsync(ct);
        s.Paused = !s.Paused;
        await db.SaveChangesAsync(ct);
        TempData["Msg"] = s.Paused ? "Praćenje je pauzirano." : "Praćenje je nastavljeno.";
        return RedirectToPage();
    }
}
