using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WalttiAnalyzer.Core.Models;

namespace WalttiAnalyzer.Core.Services;

/// <summary>What one retention run deleted, and whether it stopped at its limit with more left to delete.</summary>
public sealed record RetentionResult(int ObservationsDeleted, int LogEntriesDeleted, bool MorePending);

/// <summary>
/// Deletes data older than <see cref="WalttiSettings.RetentionMonths"/> so the database stays
/// small: reports stay fast and the database never reaches its size limit. Deletion is
/// permanent; Digitransit does not keep history, so purged data cannot be collected again.
/// </summary>
public class RetentionService
{
    private readonly DatabaseService _db;
    private readonly WalttiSettings _settings;
    private readonly ILogger<RetentionService> _logger;

    private static readonly TimeZoneInfo HelsinkiTz =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");

    public RetentionService(DatabaseService db, IOptions<WalttiSettings> settings, ILogger<RetentionService> logger)
    {
        _db = db;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <summary>
    /// The oldest service date to keep, as a YYYYMMDD integer: the same day of the month
    /// <paramref name="months"/> months before <paramref name="today"/> (clamped to the month end).
    /// </summary>
    public static int CutoffServiceDate(DateOnly today, int months) => ToServiceDate(today.AddMonths(-months));

    private static int ToServiceDate(DateOnly day) => day.Year * 10000 + day.Month * 100 + day.Day;

    /// <summary>
    /// Deletes expired observations and collection log entries. Each run is bounded (rows per
    /// batch, batches, and time) so a large backlog is worked off over several sync cycles
    /// without delaying realtime polling; <see cref="RetentionResult.MorePending"/> tells the
    /// caller to run again soon.
    /// </summary>
    public async Task<RetentionResult> PurgeExpiredAsync(DateTimeOffset? now = null,
        int batchSize = 1000, int maxBatches = 20, TimeSpan? timeBudget = null, CancellationToken ct = default)
    {
        if (_settings.RetentionMonths <= 0) return new RetentionResult(0, 0, MorePending: false);

        var helsinkiNow = TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, HelsinkiTz);
        var cutoffDay = DateOnly.FromDateTime(helsinkiNow.DateTime).AddMonths(-_settings.RetentionMonths);
        var cutoffServiceDate = ToServiceDate(cutoffDay);
        var cutoffMidnight = cutoffDay.ToDateTime(TimeOnly.MinValue);
        var cutoffUnix = new DateTimeOffset(cutoffMidnight, HelsinkiTz.GetUtcOffset(cutoffMidnight)).ToUnixTimeSeconds();

        var observations = await _db.PurgeObservationsBeforeAsync(cutoffServiceDate, batchSize, maxBatches, timeBudget, ct);
        var logEntries = await _db.PurgeCollectionLogBeforeAsync(cutoffUnix, batchSize, maxBatches, timeBudget, ct);

        var morePending = await _db.HasObservationsBeforeAsync(cutoffServiceDate, ct)
            || await _db.HasCollectionLogBeforeAsync(cutoffUnix, ct);
        if (observations > 0 || logEntries > 0)
            _logger.LogInformation(
                "Retention purge deleted {Observations} observations and {LogEntries} log entries older than {Cutoff} (more pending: {MorePending})",
                observations, logEntries, cutoffServiceDate, morePending);

        return new RetentionResult(observations, logEntries, morePending);
    }
}
