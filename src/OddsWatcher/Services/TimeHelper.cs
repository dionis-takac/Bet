namespace OddsWatcher.Services;

public static class TimeHelper
{
    public static TimeZoneInfo Zone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Central Europe Standard Time"); }
            catch { return TimeZoneInfo.Local; }
        }
    }

    public static DateTime ToLocal(DateTime utc, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);

    public static DateTime ToUtc(DateTime local, TimeZoneInfo tz) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz);

    /// <summary>Da li je lokalni sat u intervalu [from, to) (podržava i prelaz preko ponoći).</summary>
    public static bool InHourRange(int hour, int from, int to) =>
        from == to ? false : from < to ? hour >= from && hour < to : hour >= from || hour < to;
}
