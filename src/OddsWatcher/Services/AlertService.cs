using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Šalje Telegram poruku za signale (ValueSignals), najviše jednu po meču: za ishod sa najvećim plusom.
/// Mozzart alarm ide u TelegramChatId; MaxBet i Soccerbet po Shin metodu (ValueSignals.Shin) u svoje kanale (ShinChannels), ako su podešeni.
/// </summary>
public class AlertService(TelegramNotifier telegram, ValueSignals signals, WatcherState state, TimeProvider clock)
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Poslato od početka ciklusa; provera ide i posle svake strane kvota.</summary>
    public int SentInCycle { get; set; }

    public const string ShinMaxBetChannel = "shin-maxbet";
    public const string ShinSoccerbetChannel = "shin-soccerbet";

    /// <summary>Posebni kanali po Shin metodu: oznaka u AlertsSent, kladionica, čet iz Podešavanja i naziv.</summary>
    public static readonly (string Channel, string Book, Func<AppSettings, string> Chat, string Title)[] ShinChannels =
    [
        (ShinMaxBetChannel, PulseScoreService.MaxBetKey, s => s.TelegramChatIdShinMaxBet, "MaxBet (Shin)"),
        (ShinSoccerbetChannel, PulseScoreService.SoccerbetKey, s => s.TelegramChatIdShinSoccerbet, "Soccerbet (Shin)"),
    ];

    public static bool IsShin(string? channel) => channel is not null && channel.StartsWith("shin-");

    public static string SelectionLabel(string market, string sel) => (market, sel) switch
    {
        (WatcherEngine.MarketGoals, "U") => "0-2",
        (WatcherEngine.MarketGoals, "O") => "3+",
        _ => sel,
    };

    public static string MarketLabel(string market) => market switch
    {
        WatcherEngine.Market1X2 => "Konačan ishod",
        WatcherEngine.MarketWinner => "Pobednik meča",
        _ => "Ukupno golova",
    };

    public async Task<string> EvaluateAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        if (s.MinDomesticEvPct <= 0) return "alarmi: podesi koliko % iznad fer kvote";
        var waiting = signals.Waiting > 0 ? $", {signals.Waiting} na čekanju" : "";
        var shin = "";
        foreach (var (channel, book, chat, title) in ShinChannels)
            if (!string.IsNullOrWhiteSpace(chat(s))) shin += await SendShinAsync(db, s, channel, book, chat(s), title, ct);
        if (signals.Current.Count == 0 && SentInCycle == 0) return "alarmi: 0" + waiting + shin;

        var ids = signals.Current.Select(x => x.Match.Id).Distinct().ToList();
        var sent = (await db.AlertsSent.Where(a => ids.Contains(a.MatchId) && a.ThresholdPct == 0 && a.Channel == null)
                .Select(a => a.MatchId).ToListAsync(ct)).ToHashSet();
        var titles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var tz = TimeHelper.Zone(s.TimeZoneId);

        var failed = 0;
        foreach (var x in signals.Current.GroupBy(x => x.Match.Id).Select(g => g.MaxBy(x => x.EvPct)!))
        {
            var (o, m) = (x.Sharp, x.Match);
            if (sent.Contains(o.MatchId)) continue;

            var html = BuildMessage(titles.GetValueOrDefault(m.SportKey, m.SportKey), x, s.MinDomesticEvPct, tz, null, await NamesAsync(db, x, ct));
            var delivered = await SendOnceAsync(db, NewAlert(x, null), s.TelegramChatId, html, ct);
            if (delivered is null) { failed++; continue; }
            SentInCycle++;
            state.Add($"Alarm {(delivered == true ? "poslat" : "NIJE poslat")}: {m.HomeTeam} – {m.AwayTeam} {SelectionLabel(o.Market, o.Selection)} {x.EvPct:+0.0}% iznad fer");
        }
        return $"alarmi: {SentInCycle} poslato" + (failed > 0 ? $", {failed} nije uspelo" : "") + waiting + shin;
    }

    /// <summary>Poseban kanal: kladionica po Shin metodu, isto pravilo kao lista „Shin · kladionica“ (jedna poruka po meču).</summary>
    async Task<string> SendShinAsync(AppDbContext db, AppSettings s, string channel, string book, string chatId, string title, CancellationToken ct)
    {
        var list = signals.Shin.Where(x => x.Domestic.Bookmaker == book).ToList();
        if (list.Count == 0) return "";
        var ids = list.Select(x => x.Match.Id).Distinct().ToList();
        var sent = (await db.AlertsSent.Where(a => ids.Contains(a.MatchId) && a.Channel == channel).Select(a => a.MatchId).ToListAsync(ct)).ToHashSet();
        var titles = await db.Leagues.ToDictionaryAsync(l => l.SportKey, l => l.Title, ct);
        var tz = TimeHelper.Zone(s.TimeZoneId);
        var (count, failed) = (0, 0);
        foreach (var x in list.GroupBy(x => x.Match.Id).Select(g => g.MaxBy(x => x.EvPct)!))
        {
            var (o, m) = (x.Sharp, x.Match);
            if (sent.Contains(o.MatchId)) continue;
            var html = BuildMessage(titles.GetValueOrDefault(m.SportKey, m.SportKey), x, s.MinDomesticEvPct, tz, "Shin", await NamesAsync(db, x, ct));
            var delivered = await SendOnceAsync(db, NewAlert(x, channel), chatId, html, ct);
            if (delivered is null) { failed++; continue; }
            count++;
            state.Add($"{title} {(delivered == true ? "poslat" : "NIJE poslat")}: {m.HomeTeam} – {m.AwayTeam} {SelectionLabel(o.Market, o.Selection)} {x.EvPct:+0.0}% iznad fer (Shin)");
        }
        return count + failed == 0 ? "" : $" | {title}: {count} poslato" + (failed > 0 ? $", {failed} nije uspelo" : "");
    }

    /// <param name="method">null = ravnomerno skidanje marže (alarm); inače naziv metoda za fer kvotu (Shin).</param>
    AlertSent NewAlert(ValueSignal x, string? channel) => new()
    {
        MatchId = x.Sharp.MatchId, Market = x.Sharp.Market, Selection = x.Sharp.Selection, Channel = channel,
        ReferencePrice = x.Sharp.OpeningPrice, SharpPrice = x.Sharp.Price, DomesticPrice = x.Domestic.Price, DomesticBookmaker = x.Domestic.Bookmaker,
        ChangePct = Math.Round((x.Sharp.Price / x.Sharp.OpeningPrice - 1m) * 100m, 2), SentUtc = clock.GetUtcNow().UtcDateTime,
    };

    /// <summary>
    /// Upis pa slanje, da poruka ne može da ode dvaput: ako upis ne uspe (već poslato u ovaj kanal), ne šalje se ništa.
    /// Vraća da li je stiglo; null kad slanje nije uspelo a Telegram je podešen (upis se briše, pokušaće ponovo sledećeg kruga)
    /// ili kad je upis odbijen.
    /// </summary>
    async Task<bool?> SendOnceAsync(AppDbContext db, AlertSent a, string chatId, string html, CancellationToken ct)
    {
        db.AlertsSent.Add(a);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(a).State = EntityState.Detached; // ne sme da ostane u kontekstu i obori sledeći upis
            return null;
        }
        var msgId = await telegram.SendMessageAsync(chatId, html, ct);
        if (msgId is null && telegram.IsConfigured && !string.IsNullOrWhiteSpace(chatId))
        {
            db.AlertsSent.Remove(a);
            await db.SaveChangesAsync(ct);
            return null;
        }
        (a.Delivered, a.ChatId, a.MessageId) = (msgId is not null, msgId is not null ? chatId : null, msgId is > 0 ? msgId : null);
        await db.SaveChangesAsync(ct);
        return a.Delivered;
    }

    static Task<BookEvent?> NamesAsync(AppDbContext db, ValueSignal x, CancellationToken ct) =>
        db.BookEvents.AsNoTracking().FirstOrDefaultAsync(e => e.MatchId == x.Match.Id && e.Bookmaker == x.Domestic.Bookmaker, ct);

    /// <summary>Ime tima za pretragu na sajtu kladionice: izabrani tim, a za nerešeno i golove domaćin.</summary>
    public static string SearchName(string selection, string home, string away) => selection == "2" ? away : home;

    static string BuildMessage(string league, ValueSignal x, decimal minEv, TimeZoneInfo tz, string? method = null, BookEvent? names = null)
    {
        string E(string v) => WebUtility.HtmlEncode(v);
        string F(decimal v) => v.ToString("0.00", Inv);
        var (o, m, dom) = (x.Sharp, x.Match, x.Domestic);
        var sport = Sport.Of(m.SportKey);
        var market = o.Market == sport.WinnerMarket ? sport.WinnerLabel : MarketLabel(o.Market);
        var book = PulseScoreService.BookName(dom.Bookmaker);

        var drop = ValueSignals.DropPct(o);
        var sb = new StringBuilder();
        if (ValueSignals.BigDrop(o)) sb.AppendLine($"📉 <b>PAD {sport.SharpName.ToUpperInvariant()} KVOTE {drop.ToString("0.0", Inv)}%</b>");
        sb.AppendLine($"💰 <b>{book} {x.EvPct.ToString("0.0", Inv)}% iznad fer kvote{(method is null ? "" : $" ({method})")}</b>");
        sb.AppendLine($"🏆 {E(league)}");
        sb.AppendLine($"{sport.Icon} <b>{E(m.HomeTeam)} – {E(m.AwayTeam)}</b>");
        sb.AppendLine($"🕒 {TimeHelper.ToLocal(m.CommenceTimeUtc, tz):dd.MM. HH:mm}");
        sb.AppendLine($"🎯 {market}: <b>{SelectionLabel(o.Market, o.Selection)}</b>{(sport.ThreeWay ? "" : $" ({E(o.Selection == "1" ? m.HomeTeam : m.AwayTeam)})")}");
        sb.AppendLine($"✅ {book}: <b>{F(dom.Price)}</b>");
        // <code> se u Telegramu kopira dodirom; ime kako stoji kod kladionice, za njenu pretragu
        if (names is not null) sb.AppendLine($"📋 <code>{E(SearchName(o.Selection, names.HomeTeam, names.AwayTeam))}</code> ({E(names.HomeTeam)} – {E(names.AwayTeam)})");
        if (PulseScoreService.BookUrl(dom.Bookmaker) is { } url) sb.AppendLine($"🔗 <a href=\"{url}\">Otvori {book}</a>");
        // Naviše na dve decimale, da zaokruživanje ne spusti granicu ispod uslova
        sb.AppendLine($"👉 Igraj samo ako je na sajtu bar <b>{F(Math.Ceiling(x.Fair * (100m + minEv)) / 100m)}</b>");
        // Promena od prve preuzete kvote; bez promene samo trenutna.
        var pinnacle = o.OpeningPrice > 1m && o.OpeningPrice != o.Price ? $"{F(o.OpeningPrice)} → {F(o.Price)} ({(-drop).ToString("+0.0;-0.0", Inv)}%)" : F(o.Price);
        // Osnova je Pinnacle, a za stoni tenis bet365 (Sport.SharpBook).
        sb.AppendLine($"{sport.SharpName}: {pinnacle} · fer (bez marže{(method is null ? "" : ", " + method)}): {F(x.Fair)} · važi od {TimeHelper.ToLocal(x.SinceUtc, tz):HH:mm}");
        return sb.ToString();
    }
}
