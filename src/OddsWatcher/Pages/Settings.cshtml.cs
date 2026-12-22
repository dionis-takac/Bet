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
        if (S.ParseThresholds().Length == 0) ModelState.AddModelError("S.ThresholdsCsv", "Unesi bar jedan prag, npr. 10,20,30");
        if (S.PollIntervalMinutes < 1) ModelState.AddModelError("S.PollIntervalMinutes", "Min 1 minut");
        if (S.LookaheadHours is < 1 or > 72) ModelState.AddModelError("S.LookaheadHours", "1–72 h");
        if (S.ScheduleRefreshHours is < 1 or > 24) ModelState.AddModelError("S.ScheduleRefreshHours", "1–24 h");
        if (!ModelState.IsValid) return Page();

        await using var db = await dbf.CreateDbContextAsync(ct);
        var cur = await db.Settings.SingleAsync(ct);
        S.Id = cur.Id;
        S.Paused = cur.Paused;
        S.SharpBookmaker = S.SharpBookmaker.Trim().ToLowerInvariant();
        S.DomesticBookmaker = S.DomesticBookmaker.Trim().ToLowerInvariant();
        S.TelegramChatId = S.TelegramChatId.Trim();
        S.ThresholdsCsv = string.Join(",", S.ParseThresholds());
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
            "✅ <b>OddsWatcher</b> test poruka.\nPragovi: " + s.ThresholdsCsv + "%", ct);
        TempData["Msg"] = ok ? "Test poruka poslata." : "Slanje nije uspelo – proveri BotToken i Chat ID.";
        return RedirectToPage();
    }
}
