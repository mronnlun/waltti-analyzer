using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WalttiAnalyzer.Core.Models;
using WalttiAnalyzer.Core.Services;

namespace WalttiAnalyzer.Web.Services;

/// <summary>
/// Runs data synchronization on startup and then every 3 minutes.
/// Performs stop/route discovery, sliding-window realtime polling and the daily
/// retention purge of data older than <see cref="WalttiSettings.RetentionMonths"/>.
/// </summary>
public class DataSyncBackgroundService : BackgroundService
{
    /// <summary>ActivitySource for distributed tracing of sync cycles.</summary>
    public static readonly ActivitySource ActivitySource = new("WalttiAnalyzer.Sync", "1.0.0");
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DataSyncBackgroundService> _logger;
    private readonly WalttiSettings _settings;

    private static readonly TimeZoneInfo HelsinkiTz =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");

    /// <summary>Minimum minutes between stop discovery runs within the same day.</summary>
    private const int DiscoveryIntervalMinutes = 50;

    /// <summary>Helsinki hour from which the daily retention purge may run: no buses, no users.</summary>
    private const int RetentionHour = 3;

    /// <summary>
    /// Upper bound for one retention run. A purge must never hold up the next realtime poll,
    /// because delays that are not collected in time cannot be recovered.
    /// </summary>
    private static readonly TimeSpan RetentionTimeBudget = TimeSpan.FromSeconds(45);

    /// <summary>Tracks the last poll time so the sliding window overlaps correctly.</summary>
    private long? _lastPollUnixUtc;

    /// <summary>Helsinki day of the last completed retention run.</summary>
    private DateOnly? _lastRetentionDay;

    /// <summary>True while expired rows remain, so the purge continues on every cycle.</summary>
    private bool _retentionBacklog;

    public DataSyncBackgroundService(IServiceScopeFactory scopeFactory,
        ILogger<DataSyncBackgroundService> logger, IOptions<WalttiSettings> settings)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _settings = settings.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run immediately on startup then repeat every 3 minutes.
        await RunSyncCycleAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(3));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await RunSyncCycleAsync(stoppingToken);
    }

    private async Task RunSyncCycleAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_settings.DigitransitApiKey))
        {
            _logger.LogWarning("DIGITRANSIT_API_KEY not set — skipping sync");
            return;
        }

        _logger.LogInformation("Sync cycle started at {Time}", DateTimeOffset.Now);

        using var cycleActivity = ActivitySource.StartActivity("SyncCycle");

        using var scope = _scopeFactory.CreateScope();
        var collector = scope.ServiceProvider.GetRequiredService<CollectorService>();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseService>();

        try
        {
            var now = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, HelsinkiTz);
            var feedId = _settings.FeedId;

            // Stop/route discovery: once per hour (at top of hour), or immediately if never done today
            bool shouldDiscover;
            var lastDiscovery = await db.GetLatestCollectionAsync(feedId, "discover");
            if (lastDiscovery == null)
            {
                shouldDiscover = true;
            }
            else
            {
                var lastTime = TimeZoneInfo.ConvertTime(
                    DateTimeOffset.FromUnixTimeSeconds(lastDiscovery.QueriedAt), HelsinkiTz);
                shouldDiscover = lastTime.Date < now.Date || (now - lastTime).TotalMinutes >= DiscoveryIntervalMinutes;
            }

            if (shouldDiscover)
            {
                _logger.LogInformation("Running stop/route discovery");
                using var discoverActivity = ActivitySource.StartActivity("DiscoverStops");
                var stops = await collector.DiscoverStopsAsync();
                discoverActivity?.SetTag("result.status", stops.GetValueOrDefault("status"));
                _logger.LogInformation("Discovery result: {@Result}", stops);
            }

            // Sliding window realtime poll
            _logger.LogInformation("Running sliding window poll (lastPoll={LastPoll})", _lastPollUnixUtc);
            using (var pollActivity = ActivitySource.StartActivity("PollSlidingWindow"))
            {
                var beforePoll = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var result = await collector.PollSlidingWindowAsync(_lastPollUnixUtc);
                _lastPollUnixUtc = beforePoll;

                pollActivity?.SetTag("result.status", result.GetValueOrDefault("status"));
                pollActivity?.SetTag("result.measured", result.GetValueOrDefault("measured"));
                pollActivity?.SetTag("result.propagated", result.GetValueOrDefault("propagated"));
                _logger.LogInformation("Sliding window poll result: {@Result}", result);
            }

            await RunRetentionAsync(scope.ServiceProvider, now, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            cycleActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Sync cycle failed");
        }
    }

    /// <summary>
    /// Deletes expired data once a day in the small hours, and on every cycle while a backlog
    /// remains (the first run after enabling retention, or after a failed run).
    /// </summary>
    private async Task RunRetentionAsync(IServiceProvider services, DateTime helsinkiNow,
        CancellationToken cancellationToken)
    {
        if (_settings.RetentionMonths <= 0) return;

        var today = DateOnly.FromDateTime(helsinkiNow);
        var dueToday = _lastRetentionDay != today && helsinkiNow.Hour >= RetentionHour;
        if (!_retentionBacklog && !dueToday) return;

        // A failed purge must not fail the sync cycle: collection already succeeded.
        try
        {
            using var activity = ActivitySource.StartActivity("RetentionPurge");
            var result = await services.GetRequiredService<RetentionService>()
                .PurgeExpiredAsync(timeBudget: RetentionTimeBudget, ct: cancellationToken);
            activity?.SetTag("result.observations_deleted", result.ObservationsDeleted);
            activity?.SetTag("result.log_entries_deleted", result.LogEntriesDeleted);
            activity?.SetTag("result.more_pending", result.MorePending);
            _retentionBacklog = result.MorePending;
            _lastRetentionDay = today;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _retentionBacklog = true;
            _logger.LogWarning(ex, "Retention purge failed; retrying on the next sync cycle");
        }
    }
}
