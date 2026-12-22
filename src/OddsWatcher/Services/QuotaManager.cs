using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

public record KeyQuota(int Number, int Used, int Limit, int Remaining);

/// <summary>Zbir za sve ključeve; pojedinačno stanje je u <see cref="Keys"/>.</summary>
public record QuotaStatus(DateOnly Day, int Used, int Limit, int Remaining, DateTime ResetUtc, List<KeyQuota> Keys);

/// <summary>
/// Vodi računa o dnevnom limitu PropLine poziva (reset u 00:00 UTC), posebno za svaki API ključ.
/// Lokalni brojač + X-Daily-Remaining zaglavlje sa servera (ono ima prednost).
/// </summary>
public class QuotaManager(IDbContextFactory<AppDbContext> dbf, IOptionsMonitor<PropLineOptions> options, TimeProvider clock)
{
    readonly SemaphoreSlim _lock = new(1, 1);

    DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    public DateTime NextResetUtc => Today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    /// <summary>U bazu ide samo skraćeni heš, nikad sam ključ.</summary>
    static string KeyId(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

    public async Task<QuotaStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        var day = Today;
        var usage = await db.ApiKeyUsage.AsNoTracking().Where(x => x.DateUtc == day).ToDictionaryAsync(x => x.KeyId, ct);
        var keys = options.CurrentValue.AllKeys
            .Select((k, i) => Compute(s, usage.GetValueOrDefault(KeyId(k)), i + 1)).ToList();
        return new QuotaStatus(day, keys.Sum(k => k.Used), keys.Sum(k => k.Limit), keys.Sum(k => k.Remaining), NextResetUtc, keys);
    }

    static KeyQuota Compute(AppSettings s, ApiKeyUsage? u, int number)
    {
        var used = u?.Calls ?? 0;
        var limit = Math.Min(s.DailyCallBudget, u?.HeaderLimit ?? int.MaxValue);
        var remaining = limit - used;
        if (u?.HeaderRemaining is int hr) remaining = Math.Min(remaining, hr);
        return new KeyQuota(number, used, limit, Math.Max(0, remaining));
    }

    /// <summary>
    /// Rezerviše jedan poziv na prvom ključu (po redosledu) koji ima preostalih poziva,
    /// pa se rezervni ključ koristi tek kad se prethodni potroši; null ako je budžet svih ključeva potrošen.
    /// </summary>
    public async Task<string?> TryReserveAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var s = await db.Settings.AsNoTracking().SingleAsync(ct);
            foreach (var key in options.CurrentValue.AllKeys)
            {
                var u = await GetOrCreateAsync(db, key, ct);
                if (Compute(s, u, 0).Remaining <= 0) continue;
                u.Calls++;
                if (u.HeaderRemaining is int hr) u.HeaderRemaining = hr - 1; // optimistički, zaglavlje će ispraviti
                u.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(ct);
                return key;
            }
            return null;
        }
        finally { _lock.Release(); }
    }

    public async Task RecordHeadersAsync(string key, int? remaining, int? limit, int? used, CancellationToken ct)
    {
        if (remaining is null && limit is null && used is null) return;
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var u = await GetOrCreateAsync(db, key, ct);
            if (remaining is not null) u.HeaderRemaining = remaining;
            if (limit is not null) u.HeaderLimit = limit;
            // Server je autoritet: ako on kaže da je potrošeno više nego što mi mislimo, preuzmi to.
            if (used is int su && su > u.Calls) u.Calls = su;
            u.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>Ne koristi ovaj ključ do sledećeg reseta.</summary>
    public Task MarkExhaustedAsync(string key, CancellationToken ct) => RecordHeadersAsync(key, 0, null, null, ct);

    async Task<ApiKeyUsage> GetOrCreateAsync(AppDbContext db, string key, CancellationToken ct)
    {
        var id = KeyId(key);
        var u = await db.ApiKeyUsage.FindAsync([Today, id], ct);
        if (u is null)
        {
            u = new ApiKeyUsage { DateUtc = Today, KeyId = id, UpdatedUtc = clock.GetUtcNow().UtcDateTime };
            db.ApiKeyUsage.Add(u);
        }
        return u;
    }
}
