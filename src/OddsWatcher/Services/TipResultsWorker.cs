using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Telegram evidencija poslatih tipova: posle meča odgovor (reply) ispod originalne poruke sa ishodom, zaradom i završnom fer kvotom,
/// a ponedeljkom od 10 h nedeljni presek u svaki kanal. Originalna poruka se ne menja; poruke su tihe (bez zvuka).
/// Ishod se računa iz rezultata koji je statistika već upisala za taj meč (ValueBets), po kvoti iz poruke.
/// </summary>
public class TipResultsWorker(IDbContextFactory<AppDbContext> dbf, TelegramNotifier telegram, TimeProvider clock, ILogger<TipResultsWorker> log) : BackgroundService
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly TimeSpan Every = TimeSpan.FromMinutes(5);

    /// <summary>Rezultat tipa za odgovor posle meča se čeka najviše ovoliko od slanja.</summary>
    static readonly TimeSpan MaxWait = TimeSpan.FromDays(7);

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var db = await dbf.CreateDbContextAsync(ct);
                var s = await db.Settings.SingleAsync(ct);
                if (telegram.IsConfigured)
                {
                    await RepliesAsync(db, s, ct);
                    await WeeklyAsync(db, s, ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Rezultati tipova na Telegramu"); }
            await Task.Delay(Every, ct);
        }
    }

    /// <summary>Tip sa ishodom: Won/Lost/Void, ili Pending dok rezultat nije poznat.</summary>
    record Tip(AlertSent Alert, BetResult Result, int? Home, int? Away, decimal? ClosingFair);

    /// <summary>Ishodi tipova iz rezultata koje je statistika upisala za iste mečeve.</summary>
    static async Task<List<Tip>> TipsAsync(AppDbContext db, List<AlertSent> alerts, decimal goalsLine, CancellationToken ct)
    {
        var ids = alerts.Select(a => a.MatchId).Distinct().ToList();
        var bets = (await db.ValueBets.AsNoTracking().Where(v => ids.Contains(v.MatchId) && !v.Excluded).ToListAsync(ct)).ToLookup(v => v.MatchId);
        return alerts.Select(a =>
        {
            var mb = bets[a.MatchId].ToList();
            var scored = mb.FirstOrDefault(v => v.HomeScore is not null && v.AwayScore is not null);
            var same = mb.Where(v => v.Market == a.Market && v.Selection == a.Selection).ToList();
            var closing = AlertService.IsShin(a.Channel)
                ? same.Select(v => v.ClosingFairShin).FirstOrDefault(x => x is > 1m)
                : same.Select(v => v.ClosingFair).FirstOrDefault(x => x is > 1m);
            if (scored is { HomeScore: int h, AwayScore: int aw })
            {
                var probe = new ValueBet { Market = a.Market, Selection = a.Selection, Point = a.Market == WatcherEngine.MarketGoals ? goalsLine : null };
                return new Tip(a, ValueBetService.Outcome(probe, h, aw), h, aw, closing);
            }
            // Bez rezultata, a statistika je meč poništila (odložen, otkazan)
            var voided = mb.Count > 0 && mb.All(v => v.Result == BetResult.Void && v.SettledUtc is not null);
            return new Tip(a, voided ? BetResult.Void : BetResult.Pending, null, null, closing);
        }).ToList();
    }

    static decimal Profit(Tip t) => t.Result switch
    {
        BetResult.Won => (t.Alert.DomesticPrice ?? 1m) - 1m,
        BetResult.Lost => -1m,
        _ => 0m,
    };

    static string ChatOf(AppSettings s, string? channel) =>
        AlertService.ShinChannels.FirstOrDefault(c => c.Channel == channel) is { Channel: not null } c ? c.Chat(s) : s.TelegramChatId;

    async Task RepliesAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        var since = Now - MaxWait;
        var open = await db.AlertsSent.Where(a => a.Delivered && a.MessageId != null && a.ResultSentUtc == null && a.SentUtc >= since).ToListAsync(ct);
        if (open.Count == 0) return;
        foreach (var t in (await TipsAsync(db, open, s.GoalsLine, ct)).Where(t => t.Result != BetResult.Pending))
        {
            var a = t.Alert;
            var chat = a.ChatId ?? ChatOf(s, a.Channel);
            if (string.IsNullOrWhiteSpace(chat)) continue;
            var (icon, label) = t.Result switch { BetResult.Won => ("✅", "PROŠLO"), BetResult.Lost => ("❌", "PALO"), _ => ("↩️", "PONIŠTENO") };
            var sb = new StringBuilder();
            sb.AppendLine($"{icon} <b>{label}</b>{(t.Home is int h && t.Away is int aw ? $" · rezultat {h}:{aw}" : "")}");
            var price = (a.DomesticPrice ?? 0m).ToString("0.00", Inv);
            sb.AppendLine(t.Result == BetResult.Void ? $"Kvota {price}: ulog se vraća" : $"Kvota {price}: <b>{Profit(t).ToString("+0.00;-0.00", Inv)} j</b> (ulog 1 j)");
            if (t.ClosingFair is decimal cf && a.DomesticPrice is decimal dp)
                sb.AppendLine($"Završna fer kvota{(AlertService.IsShin(a.Channel) ? " (Shin)" : "")}: {cf.ToString("0.00", Inv)} · tip je bio {((dp / cf - 1m) * 100m).ToString("+0.0;-0.0", Inv)}% iznad nje");
            var id = await telegram.SendMessageAsync(chat, sb.ToString(), ct, replyTo: a.MessageId, silent: true);
            if (id is null) continue; // pokušaće ponovo za 5 min
            a.ResultSentUtc = Now;
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Ponedeljkom od 10 h po lokalnom vremenu: prethodna nedelja (pon–ned) i ukupno od početka, po kanalu.</summary>
    async Task WeeklyAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        var tz = TimeHelper.Zone(s.TimeZoneId);
        var local = TimeHelper.ToLocal(Now, tz);
        if (local.DayOfWeek != DayOfWeek.Monday || local.Hour < 10) return;
        var week = $"{ISOWeek.GetYear(local)}-W{ISOWeek.GetWeekOfYear(local):00}";
        if (s.WeeklySummaryWeek == week) return;

        var fromLocal = local.Date.AddDays(-7);
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(fromLocal, tz);
        var toUtc = TimeZoneInfo.ConvertTimeToUtc(local.Date, tz);
        foreach (var (channel, title) in new (string?, string)[] { (null, "Mozzart") }.Concat(AlertService.ShinChannels.Select(c => ((string?)c.Channel, c.Title))))
        {
            var chat = ChatOf(s, channel);
            if (string.IsNullOrWhiteSpace(chat)) continue;
            var all = await db.AlertsSent.AsNoTracking().Where(a => a.Delivered && a.Channel == channel && a.ThresholdPct == 0 && a.SentUtc < toUtc).ToListAsync(ct);
            var tips = await TipsAsync(db, all, s.GoalsLine, ct);
            var text = new StringBuilder();
            text.AppendLine($"📊 <b>Nedeljni presek · {title}</b>");
            text.AppendLine($"{fromLocal:dd.MM.} – {local.Date.AddDays(-1):dd.MM.yyyy.}");
            text.AppendLine(Summary(tips.Where(t => t.Alert.SentUtc >= fromUtc).ToList()));
            text.AppendLine();
            text.AppendLine($"<b>Ukupno od početka</b>");
            text.AppendLine(Summary(tips));
            text.AppendLine();
            text.AppendLine("Ulog 1 j po tipu, po kvoti iz poruke. 18+ · nema garancije dobitka.");
            if (await telegram.SendMessageAsync(chat, text.ToString(), ct, silent: true) is null) return; // ceo presek ponovo za 5 min
        }
        s.WeeklySummaryWeek = week;
        await db.SaveChangesAsync(ct);
    }

    static string Summary(List<Tip> tips)
    {
        if (tips.Count == 0) return "Nije bilo tipova.";
        var settled = tips.Where(t => t.Result is BetResult.Won or BetResult.Lost).ToList();
        var profit = settled.Sum(Profit);
        var won = settled.Count(t => t.Result == BetResult.Won);
        var clv = tips.Where(t => t.ClosingFair is > 1m && t.Alert.DomesticPrice is > 1m).Select(t => (t.Alert.DomesticPrice!.Value / t.ClosingFair!.Value - 1m) * 100m).ToList();
        var sb = new StringBuilder();
        sb.Append($"Tipova: {tips.Count} · rešeno {settled.Count} · prošlo {won}");
        if (settled.Count > 0)
            sb.Append($"\nZarada: <b>{profit.ToString("+0.00;-0.00", Inv)} j</b> · ROI {(profit / settled.Count * 100m).ToString("+0.0;-0.0", Inv)}%");
        if (clv.Count > 0)
            sb.Append($"\nIznad završne fer kvote: {clv.Count(x => x > 0) * 100 / clv.Count}% tipova · prosečno {clv.Average().ToString("+0.0;-0.0", Inv)}%");
        return sb.ToString();
    }
}
