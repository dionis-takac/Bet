using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Poredi trenutnu Pinnacle kvotu sa referentnom (otvaranje ili pre N minuta).
/// Kad promena pređe neki od pragova (10%, 20%...) šalje Telegram poruku sa domaćom kvotom.
/// Za svaki prag se šalje samo jednom po ishodu.
/// </summary>
public class AlertService(TelegramNotifier telegram, PropLineClient propLine, WatcherState state, TimeProvider clock)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string SelectionLabel(string market, string sel) => (market, sel) switch
    {
        (WatcherEngine.Market1X2, _) => sel,
        (WatcherEngine.MarketGoals, "U") => "0-2",
        (WatcherEngine.MarketGoals, "O") => "3+",
        _ => sel,
    };

    public static string MarketLabel(string market) =>
        market == WatcherEngine.Market1X2 ? "Konačan ishod" : "Ukupno golova";

    public async Task<string> EvaluateAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        var thresholds = s.ParseThresholds();
        if (thresholds.Length == 0) return "alarmi: nema pragova";

        var now = clock.GetUtcNow().UtcDateTime;
        var until = now.AddHours(s.LookaheadHours);

        // Samo Pinnacle kvote koje su se promenile od otvaranja i za mečeve koji još nisu počeli
        var sharp = await (from o in db.OddsCurrent
                           join m in db.Matches on o.MatchId equals m.Id
                           where o.Bookmaker == s.SharpBookmaker && m.StartedUtc == null && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= until
                                 && o.LastSeenUtc > now.AddMinutes(-60)
                           select new { o, m }).ToListAsync(ct);
        if (sharp.Count == 0) return "alarmi: nema podataka";

        var matchIds = sharp.Select(x => x.m.Id).Distinct().ToList();
        var domestic = await db.OddsCurrent
            .Where(o => matchIds.Contains(o.MatchId) && o.Bookmaker == s.DomesticBookmaker)
            .ToListAsync(ct);
        var sent = await db.AlertsSent
            .Where(a => matchIds.Contains(a.MatchId))
            .Select(a => new { a.MatchId, a.Market, a.Selection, a.ThresholdPct, a.Direction })
            .ToListAsync(ct);
        var sentSet = sent.Select(a => (a.MatchId, a.Market, a.Selection, a.ThresholdPct, a.Direction)).ToHashSet();
        var leagueTitles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var tz = TimeHelper.Zone(s.TimeZoneId);

        // Referentne kvote za "Window" režim: poslednji snimak pre (sada - N minuta)
        Dictionary<(string, string, string), decimal>? windowRef = null;
        if (s.ReferenceMode == ReferenceMode.Window)
        {
            var at = now.AddMinutes(-Math.Max(5, s.WindowMinutes));
            var snaps = await db.OddsSnapshots.AsNoTracking()
                .Where(x => matchIds.Contains(x.MatchId) && x.Bookmaker == s.SharpBookmaker && x.CapturedUtc <= at)
                .Select(x => new { x.MatchId, x.Market, x.Selection, x.Price, x.CapturedUtc })
                .ToListAsync(ct);
            windowRef = snaps
                .GroupBy(x => (x.MatchId, x.Market, x.Selection))
                .ToDictionary(g => g.Key, g => g.MaxBy(x => x.CapturedUtc)!.Price);
        }

        int sentCount = 0, suppressed = 0;
        var startedByLeague = new Dictionary<string, HashSet<string>>();
        foreach (var x in sharp)
        {
            if (x.m.StartedUtc is not null) continue; // otkriveno u ovom prolazu
            var o = x.o;
            decimal reference;
            if (windowRef is not null)
                reference = windowRef.TryGetValue((o.MatchId, o.Market, o.Selection), out var w) ? w : o.OpeningPrice;
            else
                reference = o.OpeningPrice;

            if (reference <= 1m || reference > s.MaxOddsToTrack) continue;
            var changePct = (o.Price - reference) / reference * 100m;
            var dir = changePct < 0 ? -1 : 1;
            if (dir > 0 && !s.AlertOnRise) continue;

            var crossed = thresholds.Where(t => Math.Abs(changePct) >= t).ToList();
            if (crossed.Count == 0) continue;
            var fresh = crossed.Where(t => !sentSet.Contains((o.MatchId, o.Market, o.Selection, t, dir))).ToList();
            if (fresh.Count == 0) continue;

            // Domaća kvota i "fair" (bez marže) Pinnacle kvota za isti ishod
            var dom = domestic.FirstOrDefault(d => d.MatchId == o.MatchId && d.Market == o.Market && d.Selection == o.Selection);
            var marketSharp = sharp.Where(y => y.o.MatchId == o.MatchId && y.o.Market == o.Market).Select(y => y.o).ToList();
            var fair = FairPrice(marketSharp, o.Selection, o.Market);
            decimal? ev = dom is not null && fair is not null ? (dom.Price / fair.Value - 1m) * 100m : null;

            if (s.OnlyWhenDomesticHigher && (dom is null || dom.Price <= o.Price)) { suppressed++; continue; }
            if (s.MinDomesticEvPct > 0 && (ev is null || ev < s.MinDomesticEvPct)) { suppressed++; continue; }

            // Vreme početka ume da bude pogrešno: pre slanja proveri da meč već ne traje (najviše 1 poziv po ligi).
            if (x.m.CommenceTimeUtc - now <= ScoreCheckWindow)
            {
                if (!startedByLeague.TryGetValue(x.m.SportKey, out var started))
                    startedByLeague[x.m.SportKey] = started = await GetStartedIdsAsync(x.m.SportKey, ct);
                if (started.Contains(x.m.Id))
                {
                    x.m.StartedUtc = now;
                    await db.SaveChangesAsync(ct);
                    state.Add($"Meč je počeo ranije (rezultati), alarm nije poslat: {x.m.HomeTeam} – {x.m.AwayTeam}");
                    suppressed++;
                    continue;
                }
            }

            var top = fresh.Max();
            var league = leagueTitles.GetValueOrDefault(x.m.SportKey, x.m.SportKey);
            var text = BuildMessage(league, x.m, o, reference, changePct, top, dom, fair, ev, s, tz);
            var ok = await telegram.SendAsync(s.TelegramChatId, text, ct);
            // Ako je Telegram podešen a slanje nije uspelo – ne upisuj, pokušaće ponovo sledećeg ciklusa.
            if (!ok && telegram.IsConfigured && !string.IsNullOrWhiteSpace(s.TelegramChatId)) { suppressed++; continue; }

            // Upiši sve pređene pragove (i niže), da se ne bi kasnije slali jedan po jedan
            foreach (var t in fresh)
            {
                db.AlertsSent.Add(new AlertSent
                {
                    MatchId = o.MatchId, Market = o.Market, Selection = o.Selection, ThresholdPct = t, Direction = dir,
                    ReferencePrice = reference, SharpPrice = o.Price, DomesticPrice = dom?.Price,
                    ChangePct = Math.Round(changePct, 2), SentUtc = now, Delivered = ok,
                });
                sentSet.Add((o.MatchId, o.Market, o.Selection, t, dir));
            }
            await db.SaveChangesAsync(ct);
            sentCount++;
            state.Add($"Alarm {(ok ? "poslat" : "NIJE poslat")}: {x.m.HomeTeam} – {x.m.AwayTeam} {SelectionLabel(o.Market, o.Selection)} {changePct:+0.0;-0.0}%");
        }

        return sentCount + suppressed == 0 ? "alarmi: 0" : $"alarmi: {sentCount} poslato, {suppressed} filtrirano";
    }

    static readonly TimeSpan ScoreCheckWindow = TimeSpan.FromHours(3);

    async Task<HashSet<string>> GetStartedIdsAsync(string sportKey, CancellationToken ct)
    {
        try
        {
            var scores = await propLine.GetScoresAsync(sportKey, ct);
            return scores.Where(x => x.HasStarted).Select(x => x.Id).ToHashSet();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Provera je dodatna zaštita; ako ne uspe, alarm se ipak šalje.
            state.Add($"Provera rezultata za {sportKey} nije uspela: {ex.Message}");
            return [];
        }
    }

    /// <summary>Fair kvota = 1 / (normalizovana implicitna verovatnoća), multiplikativno uklanjanje marže.</summary>
    static decimal? FairPrice(List<OddsCurrent> market, string selection, string marketKey)
    {
        var need = marketKey == WatcherEngine.Market1X2 ? 3 : 2;
        if (market.Count < need) return null;
        var sum = market.Sum(m => 1m / m.Price);
        var me = market.FirstOrDefault(m => m.Selection == selection);
        if (me is null || sum <= 0) return null;
        var p = (1m / me.Price) / sum;
        return p > 0 ? Math.Round(1m / p, 3) : null;
    }

    static string BuildMessage(string league, Match m, OddsCurrent o, decimal reference, decimal changePct, int threshold,
        OddsCurrent? dom, decimal? fair, decimal? ev, AppSettings s, TimeZoneInfo tz)
    {
        string E(string v) => WebUtility.HtmlEncode(v);
        string F(decimal v) => v.ToString("0.00", Inv);
        var arrow = changePct < 0 ? "📉" : "📈";
        var kick = TimeHelper.ToLocal(m.CommenceTimeUtc, tz);

        var sb = new StringBuilder();
        sb.AppendLine($"{arrow} <b>Pinnacle {(changePct < 0 ? "pad" : "rast")} {threshold}%+</b>");
        sb.AppendLine($"🏆 {E(league)}");
        sb.AppendLine($"⚽ <b>{E(m.HomeTeam)} – {E(m.AwayTeam)}</b>");
        sb.AppendLine($"🕒 {kick:dd.MM. HH:mm}");
        sb.AppendLine($"🎯 {MarketLabel(o.Market)}: <b>{SelectionLabel(o.Market, o.Selection)}</b>");
        sb.AppendLine($"Pinnacle: {F(reference)} → <b>{F(o.Price)}</b> ({changePct.ToString("+0.0;-0.0", Inv)}%)");
        if (fair is not null) sb.AppendLine($"Fair (bez marže): {F(fair.Value)}");
        if (dom is not null)
        {
            var diff = (dom.Price / o.Price - 1m) * 100m;
            var flag = dom.Price > o.Price ? "✅" : "▫️";
            sb.Append($"{flag} {E(s.DomesticBookmaker)}: <b>{F(dom.Price)}</b> ({diff.ToString("+0.0;-0.0", Inv)}% vs Pinnacle");
            if (ev is not null) sb.Append($", EV {ev.Value.ToString("+0.0;-0.0", Inv)}%");
            sb.AppendLine(")");
            if (dom.OpeningPrice != dom.Price) sb.AppendLine($"   ({E(s.DomesticBookmaker)} otvaranje: {F(dom.OpeningPrice)})");
        }
        else sb.AppendLine($"▫️ {E(s.DomesticBookmaker)}: nema kvote");
        return sb.ToString();
    }
}
