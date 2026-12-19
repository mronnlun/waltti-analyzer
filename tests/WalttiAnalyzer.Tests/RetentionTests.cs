using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WalttiAnalyzer.Core.Models;
using WalttiAnalyzer.Core.Services;
using Xunit;

namespace WalttiAnalyzer.Tests;

public class RetentionTests : IDisposable
{
    private readonly TestDbFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private RetentionService MakeService(int retentionMonths) =>
        new(_fixture.Db, Options.Create(new WalttiSettings { RetentionMonths = retentionMonths }),
            NullLogger<RetentionService>.Instance);

    private async Task SeedObservationsAsync(params int[] serviceDates)
    {
        await _fixture.Db.UpsertTripsBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = "Vaasa:ret_trip", ["route_gtfs_id"] = "Vaasa:3", ["headsign"] = "H", ["direction_id"] = 0,
        }]);
        await _fixture.Db.UpsertObservationsBatchAsync(serviceDates.Select(date => new Dictionary<string, object?>
        {
            ["stop_gtfs_id"] = "Vaasa:309392", ["trip_gtfs_id"] = "Vaasa:ret_trip", ["service_date"] = date,
            ["scheduled_departure"] = 24100, ["departure_delay"] = 0, ["delay_source"] = 2,
            ["realtime_state"] = "UPDATED",
        }).ToList());
    }

    [Theory]
    [InlineData(2026, 12, 14, 6, 20260614)]
    [InlineData(2026, 8, 31, 6, 20260228)]   // no 31 February: clamps to the month end
    [InlineData(2026, 3, 15, 6, 20250915)]   // crosses a year boundary
    [InlineData(2026, 12, 14, 3, 20260914)]
    public void CutoffIsTheSameDayTheConfiguredNumberOfMonthsEarlier(
        int year, int month, int day, int months, int expected)
    {
        Assert.Equal(expected, RetentionService.CutoffServiceDate(new DateOnly(year, month, day), months));
    }

    [Fact]
    public async Task PurgeDeletesObservationsOlderThanTheRetentionPeriod()
    {
        await SeedObservationsAsync(20260101, 20260613, 20260614, 20261201);
        // 12:00 UTC on 14 December 2026 is 14 December in Helsinki => cutoff 14 June 2026.
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        var result = await MakeService(6).PurgeExpiredAsync(now);

        Assert.Equal(2, result.ObservationsDeleted);
        Assert.False(result.MorePending);
        Assert.Equal(new[] { 20260614, 20261201 },
            _fixture.Context.Observations.Select(o => o.ServiceDate).OrderBy(d => d).ToArray());
    }

    [Fact]
    public async Task PurgeUsesTheHelsinkiCalendarDay()
    {
        await SeedObservationsAsync(20260614);
        // 22:30 UTC on 14 December is already 15 December in Helsinki => cutoff 15 June 2026.
        var now = new DateTimeOffset(2026, 12, 14, 22, 30, 0, TimeSpan.Zero);

        var result = await MakeService(6).PurgeExpiredAsync(now);

        Assert.Equal(1, result.ObservationsDeleted);
    }

    [Fact]
    public async Task PurgeDeletesOldCollectionLogEntries()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        await _fixture.Db.LogCollectionAsync("Vaasa", "realtime", departuresFound: 1);
        await _fixture.Db.LogCollectionAsync("Vaasa", "realtime", departuresFound: 2);
        var entries = _fixture.Context.CollectionLog.OrderBy(l => l.Id).ToList();
        entries[0].QueriedAt = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        entries[1].QueriedAt = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        await _fixture.Context.SaveChangesAsync();

        var result = await MakeService(6).PurgeExpiredAsync(now);

        Assert.Equal(1, result.LogEntriesDeleted);
        Assert.Equal(2, Assert.Single(_fixture.Context.CollectionLog.ToList()).DeparturesFound);
    }

    [Fact]
    public async Task PurgeIsDisabledWhenRetentionMonthsIsZero()
    {
        await SeedObservationsAsync(20200101);

        var result = await MakeService(0).PurgeExpiredAsync(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(0, result.ObservationsDeleted);
        Assert.False(result.MorePending);
        Assert.Single(_fixture.Context.Observations.ToList());
    }

    [Fact]
    public async Task PurgeDoesNotReportMorePendingWhenTheLimitExactlyClearedTheBacklog()
    {
        await SeedObservationsAsync(Enumerable.Range(0, 6).Select(i => 20250101 + i).ToArray());

        var result = await MakeService(6).PurgeExpiredAsync(
            new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero), batchSize: 2, maxBatches: 3);

        Assert.Equal(6, result.ObservationsDeleted);
        Assert.False(result.MorePending);
    }

    [Fact]
    public async Task PurgeReportsMorePendingWhenTheRunLimitIsReached()
    {
        await SeedObservationsAsync(Enumerable.Range(0, 10).Select(i => 20250101 + i).ToArray());
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var service = MakeService(6);

        var first = await service.PurgeExpiredAsync(now, batchSize: 2, maxBatches: 3);
        Assert.Equal(6, first.ObservationsDeleted);
        Assert.True(first.MorePending);

        var second = await service.PurgeExpiredAsync(now, batchSize: 2, maxBatches: 3);
        Assert.Equal(4, second.ObservationsDeleted);
        Assert.False(second.MorePending);
    }
}
