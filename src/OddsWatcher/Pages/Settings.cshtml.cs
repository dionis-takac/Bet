using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

namespace OddsWatcher.Pages;

public class SettingsModel(IDbContextFactory<AppDbContext> dbf, TelegramNotifier telegram) : PageModel
{
    [BindProperty] public AppSettings S { get; set; } = new();
    public List<(string Id, string Name)> Chats { get; private set; } = [];
    public bool TelegramOk => telegram.IsConfigured;

    public async Task OnGetAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        S = await db.Settings.AsNoTracking().SingleAsync(ct);
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        if (S.MinDomesticEvPct <= 0) ModelState.AddModelError("S.MinDomesticEvPct", "Unesi koliko % iznad fer kvote, npr. 5");
        if (S.HoldMinutes is < 0 or > 120) ModelState.AddModelError("S.HoldMinutes", "Trajanje: 0–120 min");
        if (S.AlertWindowHours is < 1 or > 12) ModelState.AddModelError("S.AlertWindowHours", "Poslednjih sati: 1–12");
        if (S.EarlyStats && S.EarlyMinEvPct <= 0) ModelState.AddModelError("S.EarlyMinEvPct", "Rano praćenje: unesi koliko % iznad fer kvote");
        if (S.EarlyStats && (S.EarlyWindowHours <= S.AlertWindowHours || S.EarlyWindowHours > 12)) ModelState.AddModelError("S.EarlyWindowHours", "Rano praćenje: više sati nego za alarm, najviše 12");
        if (S.PollIntervalMinutes < 1) ModelState.AddModelError("S.PollIntervalMinutes", "Min 1 minut");
        if (S.PulseMonthlyCalls < 0) ModelState.AddModelError("S.PulseMonthlyCalls", "0 ili više");
        if (S.LookaheadHours is < 1 or > 72) ModelState.AddModelError("S.LookaheadHours", "1–72 h");
        if (!ModelState.IsValid) return Page();

        await using var db = await dbf.CreateDbContextAsync(ct);
        var cur = await db.Settings.SingleAsync(ct);
        S.Id = cur.Id;
        S.Paused = cur.Paused;
        S.TelegramChatId = S.TelegramChatId.Trim();
        S.TelegramChatIdShinMaxBet = (S.TelegramChatIdShinMaxBet ?? "").Trim();
        S.TelegramChatIdShinSoccerbet = (S.TelegramChatIdShinSoccerbet ?? "").Trim();
        db.Entry(cur).CurrentValues.SetValues(S);
        await db.SaveChangesAsync(ct);
        TempData["Msg"] = "Podešavanja su sačuvana.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostFindChatsAsync(CancellationToken ct)
    {
        // S ostaje onakav kako je unet u formu (nesačuvane izmene se ne gube)
        ModelState.Clear();
        try
        {
            Chats = await telegram.GetRecentChatsAsync(ct);
            if (Chats.Count == 0) TempData["Msg"] = "Nema poruka. Pošalji botu bilo koju poruku (npr. /start) pa pokušaj ponovo.";
        }
        catch (Exception ex) { TempData["Msg"] = "Telegram greška: " + ex.Message; }
        return Page();
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        var ok = await telegram.SendAsync(s.TelegramChatId,
            $"✅ <b>OddsWatcher</b> test poruka.\nAlarm: Mozzart bar {s.MinDomesticEvPct:0.#}% iznad fer kvote", ct);
        TempData["Msg"] = ok ? "Test poruka poslata." : "Slanje nije uspelo – proveri BotToken i Chat ID.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestShinAsync(string? book, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        var c = AlertService.ShinChannels.FirstOrDefault(x => x.Book == book);
        if (c.Channel is null) c = AlertService.ShinChannels[0];
        var name = PulseScoreService.BookName(c.Book);
        var chat = c.Chat(s);
        var ok = !string.IsNullOrWhiteSpace(chat) && await telegram.SendAsync(chat,
            $"✅ <b>OddsWatcher</b> test poruka.\nKanal: {name} bar {s.MinDomesticEvPct:0.#}% iznad Pinnacle fer kvote po Shin metodu", ct);
        TempData["Msg"] = ok ? $"Test poruka poslata u Shin {name} kanal." : "Slanje nije uspelo – sačuvaj chat ID kanala i proveri da je bot administrator kanala.";
        return RedirectToPage();
    }
}
