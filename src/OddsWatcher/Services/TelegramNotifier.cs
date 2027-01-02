using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace OddsWatcher.Services;

public class TelegramOptions
{
    public string BotToken { get; set; } = "";
}

/// <summary>Slanje poruka preko Telegram Bot API-ja (bez dodatnih paketa).</summary>
public class TelegramNotifier(HttpClient http, IOptionsMonitor<TelegramOptions> options, ILogger<TelegramNotifier> log)
{
    DateTime _lastSend = DateTime.MinValue;
    /// <summary>Bez polja sa null vrednošću (npr. reply_parameters kad poruka nije odgovor).</summary>
    static readonly JsonSerializerOptions SkipNulls = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    readonly SemaphoreSlim _lock = new(1, 1);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.CurrentValue.BotToken);

    string Url(string method) => $"https://api.telegram.org/bot{options.CurrentValue.BotToken}/{method}";

    public async Task<bool> SendAsync(string chatId, string html, CancellationToken ct) => await SendMessageAsync(chatId, html, ct) is not null;

    /// <summary>ID poslate poruke, ili null ako slanje nije uspelo. replyTo: odgovor ispod te poruke; silent: bez zvuka.</summary>
    public async Task<long?> SendMessageAsync(string chatId, string html, CancellationToken ct, long? replyTo = null, bool silent = false)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(chatId))
        {
            log.LogWarning("Telegram nije podešen (BotToken / ChatId) – poruka nije poslata.");
            return null;
        }

        await _lock.WaitAsync(ct);
        try
        {
            // Telegram dozvoljava ~1 poruku u sekundi po četu.
            var wait = _lastSend.AddMilliseconds(1100) - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var resp = await http.PostAsJsonAsync(Url("sendMessage"), new
                {
                    chat_id = chatId,
                    text = html,
                    parse_mode = "HTML",
                    disable_web_page_preview = true,
                    disable_notification = silent,
                    // Ako je originalna poruka obrisana, odgovor ipak stiže, samo bez veze sa njom.
                    reply_parameters = replyTo is long r ? new { message_id = r, allow_sending_without_reply = true } : null,
                }, SkipNulls, ct);
                _lastSend = DateTime.UtcNow;
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    try { return JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("message_id").GetInt64(); }
                    catch { return 0; } // poslato, ali bez ID-a u odgovoru
                }

                if ((int)resp.StatusCode == 429)
                {
                    var retry = 3;
                    try { retry = JsonDocument.Parse(body).RootElement.GetProperty("parameters").GetProperty("retry_after").GetInt32(); } catch { }
                    await Task.Delay(TimeSpan.FromSeconds(retry + 1), ct);
                    continue;
                }
                log.LogWarning("Telegram greška {Status}: {Body}", (int)resp.StatusCode, body);
                return null;
            }
            return null;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Vraća četove koji su nedavno pisali botu (da korisnik lako nađe svoj chat_id).</summary>
    public async Task<List<(string Id, string Name)>> GetRecentChatsAsync(CancellationToken ct)
    {
        var result = new List<(string, string)>();
        if (!IsConfigured) return result;
        using var doc = JsonDocument.Parse(await http.GetStringAsync(Url("getUpdates"), ct));
        foreach (var u in doc.RootElement.GetProperty("result").EnumerateArray())
        {
            JsonElement msg;
            if (!u.TryGetProperty("message", out msg) && !u.TryGetProperty("channel_post", out msg) &&
                !u.TryGetProperty("my_chat_member", out msg)) continue;
            if (!msg.TryGetProperty("chat", out var chat)) continue;
            var id = chat.GetProperty("id").GetRawText();
            var name = chat.TryGetProperty("title", out var t) ? t.GetString()
                     : chat.TryGetProperty("username", out var un) ? "@" + un.GetString()
                     : chat.TryGetProperty("first_name", out var fn) ? fn.GetString() : id;
            if (result.All(r => r.Item1 != id)) result.Add((id, name ?? id));
        }
        return result;
    }
}
