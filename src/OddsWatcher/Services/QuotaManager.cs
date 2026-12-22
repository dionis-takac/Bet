using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

public record QuotaStatus(DateOnly Day, int Used, int Limit, int Remaining, DateTime ResetUtc);

/// <summary>
/// Vodi računa o dnevnom limitu PropLine poziva (reset u 00:00 UTC).
/// Lokalni brojač + X-Daily-Remaining zaglavlje sa servera (ono ima prednost).
/// </summary>
public class QuotaManager(IDbContextFactory<AppDbContext> dbf, TimeProvider clock)
{
    readonly SemaphoreSlim _lock = new(1, 1);

    DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    public DateTime NextResetUtc => Today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    public async Task<QuotaStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);
        var u = await db.ApiUsage.AsNoTracking().FirstOrDefaultAsync(x => x.DateUtc == Today, ct);
        return Compute(s, u);
    }

    QuotaStatus Compute(AppSettings s, ApiUsage? u)
    {
        var used = u?.Calls ?? 0;
        var limit = Math.Min(s.DailyCallBudget, u?.HeaderLimit ?? int.MaxValue);
        var remaining = limit - used;
        if (u?.HeaderRemaining is int hr) remaining = Math.Min(remaining, hr);
        return new QuotaStatus(Today, used, limit, Math.Max(0, remaining), NextResetUtc);
    }

    /// <summary>Rezerviše jedan poziv; false ako je budžet potrošen.</summary>
    public async Task<bool> TryReserveAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var s = await db.Settings.AsNoTracking().SingleAsync(ct);
            var u = await GetOrCreateAsync(db, ct);
            if (Compute(s, u).Remaining <= 0) return false;
            u.Calls++;
            if (u.HeaderRemaining is int hr) u.HeaderRemaining = hr - 1; // optimistički, zaglavlje će ispraviti
            u.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            return true;
        }
        finally { _lock.Release(); }
    }

    public async Task RecordHeadersAsync(int? remaining, int? limit, int? used, CancellationToken ct)
    {
        if (remaining is null && limit is null && used is null) return;
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var u = await GetOrCreateAsync(db, ct);
            if (remaining is not null) u.HeaderRemaining = remaining;
            if (limit is not null) u.HeaderLimit = limit;
            // Server je autoritet: ako on kaže da je potrošeno više nego što mi mislimo, preuzmi to.
            if (used is int su && su > u.Calls) u.Calls = su;
            u.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task MarkExhaustedAsync(CancellationToken ct)
    {
        await RecordHeadersAsync(0, null, null, ct);
    }

    async Task<ApiUsage> GetOrCreateAsync(AppDbContext db, CancellationToken ct)
    {
        var u = await db.ApiUsage.FirstOrDefaultAsync(x => x.DateUtc == Today, ct);
        if (u is null)
        {
            u = new ApiUsage { DateUtc = Today, UpdatedUtc = clock.GetUtcNow().UtcDateTime };
            db.ApiUsage.Add(u);
        }
        return u;
    }
}
