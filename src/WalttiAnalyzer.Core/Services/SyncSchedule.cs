namespace WalttiAnalyzer.Core.Services;

/// <summary>Decides when the recurring parts of a sync cycle are due.</summary>
public static class SyncSchedule
{
    /// <summary>Minimum minutes between stop discovery runs within the same day.</summary>
    public const int DiscoveryIntervalMinutes = 50;

    private static readonly TimeZoneInfo HelsinkiTz =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");

    /// <summary>
    /// Stop/route discovery is due when it has never run, on the first cycle of a new Helsinki
    /// day, or when <see cref="DiscoveryIntervalMinutes"/> have passed since the last run.
    /// </summary>
    public static bool ShouldDiscover(long? lastDiscoveryUnix, DateTimeOffset utcNow)
    {
        if (lastDiscoveryUnix == null) return true;

        // Compare instants for the interval and Helsinki dates for the day change. Subtracting a
        // Helsinki wall-clock DateTime from a DateTimeOffset would read the wall clock in the
        // server's own zone (UTC in production) and report an interval hours too long.
        var last = DateTimeOffset.FromUnixTimeSeconds(lastDiscoveryUnix.Value);
        var isNewHelsinkiDay = TimeZoneInfo.ConvertTime(last, HelsinkiTz).Date
            < TimeZoneInfo.ConvertTime(utcNow, HelsinkiTz).Date;
        return isNewHelsinkiDay || (utcNow - last).TotalMinutes >= DiscoveryIntervalMinutes;
    }
}
