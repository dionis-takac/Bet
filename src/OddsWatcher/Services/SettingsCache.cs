using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>Podešavanja za mesta koja ih čitaju često i bez baze pri ruci (noćna pauza dodatnih kladionica); izmena važi najkasnije za minut.</summary>
public class SettingsCache(IDbContextFactory<AppDbContext> dbf, TimeProvider clock)
{
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    readonly Lock _lock = new();
    (DateTime FetchedUtc, AppSettings Settings)? _cached;

    public AppSettings Get()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            if (_cached is { } c && now - c.FetchedUtc < Every) return c.Settings;
            using var db = dbf.CreateDbContext();
            var s = db.Settings.AsNoTracking().Single();
            _cached = (now, s);
            return s;
        }
    }

    /// <summary>Da li je sada noćna pauza (QuietFromHour–QuietToHour po lokalnom vremenu iz podešavanja).</summary>
    public bool Quiet(DateTime utc)
    {
        var s = Get();
        return TimeHelper.InHourRange(TimeHelper.ToLocal(utc, TimeHelper.Zone(s.TimeZoneId)).Hour, s.QuietFromHour, s.QuietToHour);
    }

    /// <summary>Kraj noćne pauze (QuietToHour:00) posle datog trenutka, u UTC.</summary>
    public DateTime QuietEndUtc(DateTime utc)
    {
        var s = Get();
        var tz = TimeHelper.Zone(s.TimeZoneId);
        var local = TimeHelper.ToLocal(utc, tz);
        var end = local.Date.AddHours(s.QuietToHour);
        return TimeHelper.ToUtc(end > local ? end : end.AddDays(1), tz);
    }
}
