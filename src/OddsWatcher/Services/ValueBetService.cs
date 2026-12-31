using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Beleži zamišljene opklade za iste signale kao alarm, za rano praćenje i za evidenciju MaxBet-a i Starbet-a (ValueSignals), prati završnu kvotu do početka meča
/// i posle meča upisuje ishod, da bi se videlo da li se takva igra isplati.
/// </summary>
public class ValueBetService(ResultsService results, ValueSignals signals, WatcherState state, TimeProvider clock)
{
    static readonly TimeSpan MaxPriceAge = TimeSpan.FromMinutes(20);
    static readonly TimeSpan SettleAfter = TimeSpan.FromMinutes(110);
    static readonly TimeSpan SettleRetry = TimeSpan.FromMinutes(15);
    static readonly TimeSpan GiveUp = TimeSpan.FromHours(24);
    /// <summary>
    /// Ishod bez rezultata meča (upisan ručno ili poništen jer meč nije nađen) zamenjuje automatski čim rezultat stigne, ako meč nije stariji od ovoga.
    /// LiveScore ima rezultate i nekoliko meseci unazad, ali posle nedelju dana se meč koji nije nađen skoro sigurno ni neće naći.
    /// </summary>
    static readonly TimeSpan RecheckFor = TimeSpan.FromDays(7);
    /// <summary>Takvi ishodi se ne proveravaju na 15 min kao neobračunati, nego ređe.</summary>
    static readonly TimeSpan RecheckRetry = TimeSpan.FromHours(3);

    /// <summary>Posle ovolike rupe između dve potvrde ne zna se šta je bilo, pa se trajanje iznad fer ne produžava. Starbet pobednik košarke sme da bude star 30 min.</summary>
    static readonly TimeSpan MaxAboveGap = TimeSpan.FromMinutes(40);

    readonly Dictionary<(Sport, DateOnly), DateTime> _nextSettle = [];

    /// <summary>Zabeleženo od početka ciklusa; provera ide i posle svake strane kvota.</summary>
    public int FoundInCycle { get; set; }

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<string> RunAsync(AppDbContext db, CancellationToken ct)
    {
        await RecordAsync(db, ct);
        await UpdateClosingAsync(db, ct);
        await FillPowerAsync(db, ct);
        await FillDelayedAsync(db, ct);
        var settled = await SettleAsync(db, ct);
        return FoundInCycle + settled == 0 ? "" : $"statistika: {FoundInCycle} novih, {settled} obračunato";
    }

    public async Task RecordAsync(AppDbContext db, CancellationToken ct)
    {
        var found = signals.Current.Select(x => (Signal: x, Kind: BetKind.Alarm)).Concat(signals.Early.Select(x => (Signal: x, Kind: BetKind.Early)))
            .Concat(signals.Tracked.SelectMany(t => t.Value.Select(x => (Signal: x, Kind: BetKinds.Of(t.Key)))))
            .Concat(signals.Shin.Select(x => (Signal: x, Kind: BetKinds.Of("Shin", x.Domestic.Bookmaker))))
            .Concat(signals.Power.Select(x => (Signal: x, Kind: BetKinds.Of("Power", x.Domestic.Bookmaker))))
            .Concat(signals.Drop.Select(x => (Signal: x, Kind: BetKinds.Of("Drop", x.Domestic.Bookmaker)))).ToList();
        var ids = found.Select(x => x.Signal.Match.Id).Distinct().ToList();
        if (ids.Count == 0) return;
        // Najviše jedna opklada po meču u svakoj listi (alarm, rano, evidencija kladionice): prva zabeležena, a od istovremenih ona sa najvećim plusom.
        var known = (await db.ValueBets.Where(v => ids.Contains(v.MatchId)).Select(v => new { v.MatchId, v.Kind }).ToListAsync(ct))
            .Select(v => (v.MatchId, v.Kind)).ToHashSet();
        found = found.GroupBy(x => (x.Signal.Match.Id, x.Kind)).Select(g => g.MaxBy(x => x.Signal.EvPct)).ToList();
        var minEv = await db.Settings.Select(s => s.MinDomesticEvPct).SingleAsync(ct);
        var titles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        foreach (var (x, kind) in found)
        {
            var (o, d, m) = (x.Sharp, x.Domestic, x.Match);
            if (!known.Add((o.MatchId, kind))) continue;
            db.ValueBets.Add(new ValueBet
            {
                MatchId = m.Id, SportKey = m.SportKey, League = titles.GetValueOrDefault(m.SportKey, m.SportKey),
                HomeTeam = m.HomeTeam, AwayTeam = m.AwayTeam, CommenceTimeUtc = m.CommenceTimeUtc,
                Market = o.Market, Selection = o.Selection, Point = o.Point, Kind = kind, FoundUtc = Now,
                OpeningPrice = o.OpeningPrice, SharpPrice = o.Price, DomesticPrice = d.Price, DomesticBookmaker = d.Bookmaker, FairPrice = x.Fair,
                AboveSinceUtc = x.EvPct >= minEv ? x.SinceUtc : null, AboveUntilUtc = x.EvPct >= minEv ? Later(x.SinceUtc, SeenUtc(d)) : null, AboveMinPct = x.EvPct >= minEv ? minEv : null,
                DropPct = Math.Round((1m - o.Price / o.OpeningPrice) * 100m, 2), EdgePct = Math.Round((d.Price / o.Price - 1m) * 100m, 2),
            });
            FoundInCycle++;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Do kad je domaća kvota potvrđena: ponuda dodatnih kladionica može biti starija od kruga preuzimanja.</summary>
    static DateTime SeenUtc(OddsCurrent d) => d.FetchedUtc is { } f && f < d.LastSeenUtc ? f : d.LastSeenUtc;
    static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>Produžava trajanje iznad fer dok uslov važi, a prekida ga na prvoj proveri na kojoj ne važi. Bez obe kvote iz istog kruga ništa se ne zaključuje.</summary>
    public static void TrackAbove(ValueBet v, OddsCurrent sharp, OddsCurrent? dom, decimal? fair, decimal minEv)
    {
        if (v.AboveEnded || v.AboveUntilUtc is not { } until) return;
        if (dom is null || dom.Point != v.Point || sharp.Point != v.Point || fair is not { } f || f < sharp.Price) return;
        if ((sharp.LastSeenUtc - dom.LastSeenUtc).Duration() > TimeSpan.FromMinutes(1)) return;
        var seen = SeenUtc(dom);
        if ((dom.Price / f - 1m) * 100m < minEv || seen - until > MaxAboveGap) v.AboveEnded = true;
        else v.AboveUntilUtc = Later(until, seen);
    }

    /// <summary>Do početka meča stalno prepisuje poslednju kvotu osnove (Pinnacle, a za stoni tenis bet365), pa na kraju ostaje završna.</summary>
    async Task UpdateClosingAsync(AppDbContext db, CancellationToken ct)
    {
        var now = Now;
        var fresh = now - MaxPriceAge;
        var open = await (from v in db.ValueBets
                          join m in db.Matches on v.MatchId equals m.Id
                          where v.Result == BetResult.Pending && m.CommenceTimeUtc > now
                          select new { v, m }).ToListAsync(ct);
        var minEv = await db.Settings.Select(s => s.MinDomesticEvPct).SingleAsync(ct);
        foreach (var x in open)
        {
            x.v.CommenceTimeUtc = x.m.CommenceTimeUtc;
            var book = Sport.Of(x.v.SportKey).SharpBook;
            var market = await db.OddsCurrent.Where(o => o.MatchId == x.v.MatchId && o.Market == x.v.Market
                                                         && o.Bookmaker == book && o.LastSeenUtc >= fresh).ToListAsync(ct);
            if (market.FirstOrDefault(o => o.Selection == x.v.Selection) is not { } o) continue;
            x.v.ClosingSharp = o.Price;
            x.v.ClosingFair = ValueSignals.FairPrice(market, x.v.Selection, x.v.Market);
            x.v.ClosingFairPower = ValueSignals.PowerFair(market, x.v.Selection, x.v.Market);
            x.v.ClosingFairShin = ValueSignals.ShinFair(market, x.v.Selection, x.v.Market);
            var dom = await db.OddsCurrent.FirstOrDefaultAsync(d => d.MatchId == x.v.MatchId && d.Market == x.v.Market && d.Selection == x.v.Selection
                                                                   && d.Bookmaker == x.v.DomesticBookmaker, ct);
            TrackAbove(x.v, o, dom, x.v.ClosingFair, x.v.AboveMinPct ?? minEv);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Power i Shin završna fer kvota za opklade zabeležene pre nego što su uvedene: iz istorije kvota (poslednja Pinnacle kvota svakog ishoda pre početka).
    /// Po 300 u ciklusu; opklada bez istorije svih ishoda (stariji od 30 dana) ostaje bez nje.
    /// </summary>
    async Task FillPowerAsync(AppDbContext db, CancellationToken ct)
    {
        var now = Now;
        var todo = await db.ValueBets.Where(v => v.ClosingFair != null && (v.ClosingFairPower == null || v.ClosingFairShin == null) && v.CommenceTimeUtc < now && !_noPower.Contains(v.Id))
            .OrderByDescending(v => v.CommenceTimeUtc).Take(300).ToListAsync(ct);
        foreach (var v in todo)
        {
            var book = Sport.Of(v.SportKey).SharpBook;
            var last = (await db.OddsSnapshots.Where(o => o.MatchId == v.MatchId && o.Market == v.Market && o.Bookmaker == book && o.CapturedUtc <= v.CommenceTimeUtc)
                    .Select(o => new { o.Selection, o.Price, o.CapturedUtc }).ToListAsync(ct))
                .GroupBy(o => o.Selection).Select(g => g.MaxBy(o => o.CapturedUtc)!).ToList();
            var need = v.Market == WatcherEngine.Market1X2 ? 3 : 2;
            var (prices, at) = (last.Select(o => o.Price).ToList(), last.FindIndex(o => o.Selection == v.Selection));
            var power = last.Count == need ? ValueSignals.PowerFair(prices, at) : null;
            if (power is null) { _noPower.Add(v.Id); continue; }
            v.ClosingFairPower = power;
            v.ClosingFairShin = ValueSignals.ShinFair(prices, at);
        }
        await db.SaveChangesAsync(ct);
    }
    readonly HashSet<long> _noPower = [];

    /// <summary>Samo obračun (rezultati su besplatni): i u noćnoj pauzi i kad je praćenje pauzirano.</summary>
    public async Task<int> SettleOnlyAsync(AppDbContext db, CancellationToken ct)
    {
        await FillPowerAsync(db, ct);
        await FillDelayedAsync(db, ct);
        return await SettleAsync(db, ct);
    }

    /// <summary>Za mečeve koji su počeli upisuje kvotu 5, 10, 15 i 30 min posle pronalaska: poslednju promenu do tada iz istorije kvota.</summary>
    async Task FillDelayedAsync(AppDbContext db, CancellationToken ct)
    {
        var now = Now;
        var due = await db.ValueBets.Where(v => !v.DelayDone && v.CommenceTimeUtc <= now).ToListAsync(ct);
        if (due.Count == 0) return;
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        var tz = TimeHelper.Zone(s.TimeZoneId);
        var ids = due.Select(v => v.MatchId).Distinct().ToList();
        var history = (await db.OddsSnapshots.AsNoTracking().Where(o => ids.Contains(o.MatchId)).ToListAsync(ct))
            .ToLookup(o => (o.MatchId, o.Bookmaker, o.Market, o.Selection));
        foreach (var v in due)
        {
            var prices = history[(v.MatchId, v.DomesticBookmaker, v.Market, v.Selection)].OrderBy(o => o.CapturedUtc).ThenBy(o => o.Id).ToList();
            decimal? At(int minutes)
            {
                var t = v.FoundUtc.AddMinutes(minutes);
                // U noćnoj pauzi se kvote ne preuzimaju, pa se ne zna kolika je bila.
                if (t >= v.CommenceTimeUtc || TimeHelper.InHourRange(TimeHelper.ToLocal(t, tz).Hour, s.QuietFromHour, s.QuietToHour)) return null;
                return prices.LastOrDefault(o => o.CapturedUtc <= t) is { } o && o.Point == v.Point ? o.Price : null; // druga granica golova je druga opklada
            }
            (v.Price5, v.Price10, v.Price15, v.Price30, v.DelayDone) = (At(5), At(10), At(15), At(30), true);
        }
        await db.SaveChangesAsync(ct);
    }

    async Task<int> SettleAsync(AppDbContext db, CancellationToken ct)
    {
        var now = Now;
        var limit = now - SettleAfter;
        var recheck = now - RecheckFor;
        var due = await db.ValueBets.Where(v => v.CommenceTimeUtc <= limit
            && (v.Result == BetResult.Pending || v.HomeScore == null && v.CommenceTimeUtc >= recheck)).ToListAsync(ct);
        var count = 0;
        foreach (var g in due.GroupBy(v => (Sport: Sport.Of(v.SportKey), Day: DateOnly.FromDateTime(v.CommenceTimeUtc))))
        {
            if (!g.Key.Sport.HasResults) continue; // LiveScore ga nema (stoni tenis): samo ručni upis
            if (_nextSettle.TryGetValue(g.Key, out var next) && now < next) continue;
            _nextSettle[g.Key] = now + (g.Any(v => v.Result == BetResult.Pending) ? SettleRetry : RecheckRetry);

            Dictionary<string, (int Home, int Away)> found;
            try { found = await results.FindAsync(g.Key.Sport, g.Key.Day, g, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { state.Add($"Statistika: rezultati nisu preuzeti: {ex.Message}"); continue; }

            foreach (var v in g)
            {
                if (found.TryGetValue(v.MatchId, out var x))
                {
                    var before = v.Result;
                    (v.HomeScore, v.AwayScore) = (x.Home, x.Away);
                    v.Result = Outcome(v, x.Home, x.Away);
                    if (before != BetResult.Pending && before != v.Result)
                        state.Add($"Statistika: {v.HomeTeam} – {v.AwayTeam} ({PulseScoreService.BookName(v.DomesticBookmaker)}) je bilo {Label(before)}, po rezultatu {x.Home}:{x.Away} je {Label(v.Result)}.");
                }
                else if (v.Result == BetResult.Pending && now - v.CommenceTimeUtc > GiveUp) v.Result = BetResult.Void;
                else continue;
                v.SettledUtc = now;
                count++;
            }
        }
        await db.SaveChangesAsync(ct);
        return count;
    }

    static string Label(BetResult r) => r switch { BetResult.Won => "prošlo", BetResult.Lost => "palo", BetResult.Void => "poništeno", _ => "na čekanju" };

    public static BetResult Outcome(ValueBet v, int home, int away)
    {
        if (v.Market == WatcherEngine.Market1X2)
            return v.Selection == (home > away ? "1" : home < away ? "2" : "X") ? BetResult.Won : BetResult.Lost;
        if (v.Market == WatcherEngine.MarketWinner)
            return home == away ? BetResult.Void : v.Selection == (home > away ? "1" : "2") ? BetResult.Won : BetResult.Lost;
        if (v.Point is not decimal line || home + away == line) return BetResult.Void;
        return home + away > line == (v.Selection == "O") ? BetResult.Won : BetResult.Lost;
    }
}

/// <summary>Zbirna statistika za ulog od 1 jedinice po opkladi.</summary>
/// <param name="MarginPct">Pola širine intervala od 95% oko RoiPct.</param>
/// <param name="ClosingMarginPct">Isto za ClosingPct.</param>
/// <param name="ExpectedPct">Prosečan plus iznad fer kvote u trenutku pronalaska, tj. očekivana zarada na uloženo.</param>
public record BetStats(int Count, int Won, decimal AvgOdds, decimal Profit, double RoiPct, double MarginPct, double? ClosingPct,
    double? ClosingMarginPct = null, int ClosingCount = 0, double? ExpectedPct = null, double? ClosingPowerPct = null, double? ClosingPowerMarginPct = null,
    double? ClosingShinPct = null, double? ClosingShinMarginPct = null)
{
    public static BetStats From(IReadOnlyCollection<ValueBet> bets)
    {
        var n = bets.Count;
        if (n == 0) return new(0, 0, 0, 0, 0, 0, null);
        var (mean, margin) = Interval(bets.Select(b => (double)b.Profit * 100).ToList());
        var (closing, closingMargin) = Interval(bets.Where(b => b.ClosingFair is > 1m).Select(b => (double)(b.DomesticPrice / b.ClosingFair!.Value - 1m) * 100).ToList());
        var (power, powerMargin) = Interval(bets.Where(b => b.ClosingFairPower is > 1m).Select(b => (double)(b.DomesticPrice / b.ClosingFairPower!.Value - 1m) * 100).ToList());
        var (shin, shinMargin) = Interval(bets.Where(b => b.ClosingFairShin is > 1m).Select(b => (double)(b.DomesticPrice / b.ClosingFairShin!.Value - 1m) * 100).ToList());
        var ev = bets.Where(b => b.EvPct is not null).Select(b => (double)b.EvPct!.Value).ToList();
        return new(n, bets.Count(b => b.Result == BetResult.Won), bets.Average(b => b.DomesticPrice), bets.Sum(b => b.Profit),
            mean ?? 0, margin ?? 0, closing, closingMargin, bets.Count(b => b.ClosingFair is > 1m), ev.Count > 0 ? ev.Average() : null, power, powerMargin, shin, shinMargin);
    }

    /// <summary>Iste opklade kao da su odigrane po drugoj kvoti.</summary>
    public static BetStats FromAt(IEnumerable<(ValueBet Bet, decimal Price)> bets) =>
        From(bets.Select(x => new ValueBet { DomesticPrice = x.Price, Result = x.Bet.Result, ClosingFair = x.Bet.ClosingFair, ClosingFairPower = x.Bet.ClosingFairPower, ClosingFairShin = x.Bet.ClosingFairShin, FairPrice = x.Bet.FairPrice }).ToList());

    /// <summary>Prosek i pola širine intervala od 95%.</summary>
    static (double? Mean, double? Margin) Interval(List<double> x)
    {
        if (x.Count == 0) return (null, null);
        var mean = x.Average();
        var sd = x.Count > 1 ? Math.Sqrt(x.Sum(v => (v - mean) * (v - mean)) / (x.Count - 1)) : 0;
        return (mean, 1.96 * sd / Math.Sqrt(x.Count));
    }

    /// <summary>Koliko opklada treba da interval od 95% isključi nulu, uz isti prosek i rasipanje.</summary>
    public int? NeededFor(double mean, double margin) =>
        mean == 0 || Count < 2 ? null : (int)Math.Ceiling(Count * Math.Pow(margin / mean, 2));
}

/// <summary>Predlog uloga prema kvoti: što je kvota veća, to je ulog manji, da duge serije gubitaka manje pogode budžet. Ulog 1 je 1% budžeta.</summary>
public static class StakePlan
{
    public static readonly (decimal MaxOdds, decimal Stake, string Label)[] Steps = [(2.5m, 1m, "do 2.50"), (5m, 0.5m, "2.51–5.00"), (decimal.MaxValue, 0.25m, "preko 5.00")];
    public static decimal For(decimal odds) => Steps.First(s => odds <= s.MaxOdds).Stake;
}

/// <summary>Zarada sa različitim ulozima; Drawdown je najveći pad zarade od dotadašnjeg vrha. Uz jednake uloge isto kao BetStats.</summary>
public record StakeResult(int Count, decimal Staked, decimal Profit, double RoiPct, double MarginPct, decimal Drawdown)
{
    public static StakeResult From(IEnumerable<ValueBet> bets, Func<ValueBet, decimal> stake)
    {
        var x = bets.OrderBy(b => b.CommenceTimeUtc).ThenBy(b => b.Id).Select(b => (W: stake(b), b.Profit)).ToList();
        if (x.Count == 0) return new(0, 0, 0, 0, 0, 0);
        var (staked, profit) = (x.Sum(b => b.W), x.Sum(b => b.W * b.Profit));
        var roi = (double)(profit / staked);
        var n = x.Count;
        var margin = n < 2 ? 0 : 1.96 * Math.Sqrt(n / (n - 1.0) * x.Sum(b => Math.Pow((double)b.W * ((double)b.Profit - roi), 2))) / (double)staked;
        decimal sum = 0, peak = 0, down = 0;
        foreach (var b in x)
        {
            sum += b.W * b.Profit;
            peak = Math.Max(peak, sum);
            down = Math.Max(down, peak - sum);
        }
        return new(n, staked, profit, roi * 100, margin * 100, down);
    }
}
