namespace WalttiAnalyzer.Core.Models;

public class WalttiSettings
{
    public string DatabasePath { get; set; } = "data/waltti.db";
    public string FeedId { get; set; } = "Vaasa";
    public string DigitransitApiUrl { get; set; } = "https://api.digitransit.fi/routing/v2/waltti/gtfs/v1";
    public string DigitransitApiKey { get; set; } = "";
    public string DefaultStopId { get; set; } = "Vaasa:309392";
    public bool SyncEnabled { get; set; } = true;

    /// <summary>
    /// Observations and collection log entries older than this many months are deleted by the
    /// background sync. Set to 0 to keep everything.
    /// </summary>
    public int RetentionMonths { get; set; } = 6;
}
