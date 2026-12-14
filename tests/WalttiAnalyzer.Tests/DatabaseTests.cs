using System.Text.Json;
using WalttiAnalyzer.Core.Services;
using Xunit;

namespace WalttiAnalyzer.Tests;

public class DatabaseTests : IDisposable
{
    private readonly TestDbFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task UpsertAndGetStop()
    {
        await _fixture.Db.UpsertStopAsync("Vaasa:309392", "Gerbynmäentie", null, 63.14, 21.57);
        var stop = await _fixture.Db.GetStopAsync("Vaasa:309392");
        Assert.NotNull(stop);
        Assert.Equal("Gerbynmäentie", stop.Name);
        Assert.Equal(63.14, stop.Lat);
    }

    [Fact]
    public async Task UpsertStopUpdates()
    {
        await _fixture.Db.UpsertStopAsync("Vaasa:309392", "Old Name", null, 63.14, 21.57);
        await _fixture.Db.UpsertStopAsync("Vaasa:309392", "New Name", null, 63.14, 21.57);
        var stop = await _fixture.Db.GetStopAsync("Vaasa:309392");
        Assert.Equal("New Name", stop!.Name);
    }

    [Fact]
    public async Task UpsertObservation()
    {
        await EnsureTripAsync("Vaasa:trip1");
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:trip1")]);
        var rows = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402);
        Assert.Single(rows);
        Assert.Equal("3", rows[0].RouteShortName);
    }

    [Fact]
    public async Task UpsertObservationUpdatesOnConflict()
    {
        await EnsureTripAsync("Vaasa:trip1");
        var obs = MakeObs("Vaasa:trip1");
        await _fixture.Db.UpsertObservationsBatchAsync([obs]);

        // Update with measured data (delay_source=2 beats 0)
        obs["delay_source"] = 2;
        obs["departure_delay"] = 120;
        obs["realtime_state"] = "UPDATED";
        await _fixture.Db.UpsertObservationsBatchAsync([obs]);

        var rows = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402);
        Assert.Single(rows);
        Assert.Equal(2, rows[0].DelaySource);
        Assert.Equal(120, rows[0].DepartureDelay);
    }

    [Fact]
    public async Task UpsertObservationPreservesMeasuredWhenOverwrittenWithScheduled()
    {
        await EnsureTripAsync("Vaasa:trip1");

        // First upsert: scheduled data
        var obs = MakeObs("Vaasa:trip1");
        await _fixture.Db.UpsertObservationsBatchAsync([obs]);

        // Second upsert: measured data captured
        obs["delay_source"] = 2;
        obs["departure_delay"] = 90;
        obs["realtime_state"] = "UPDATED";
        await _fixture.Db.UpsertObservationsBatchAsync([obs]);

        // Third upsert: try to overwrite with scheduled data (delay_source=0)
        obs["delay_source"] = 0;
        obs["departure_delay"] = 0;
        obs["realtime_state"] = "SCHEDULED";
        await _fixture.Db.UpsertObservationsBatchAsync([obs]);

        // Measured data should be preserved (delay_source=2 > 0)
        var rows = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402);
        Assert.Single(rows);
        Assert.Equal(2, rows[0].DelaySource);
        Assert.Equal(90, rows[0].DepartureDelay);
    }

    [Fact]
    public async Task BatchUpsert()
    {
        var trips = Enumerable.Range(0, 5).Select(i => new Dictionary<string, object?>
        {
            ["gtfs_id"] = $"Vaasa:trip{i}",
            ["route_gtfs_id"] = "Vaasa:3",
            ["headsign"] = "Keskusta",
            ["direction_id"] = 1,
        }).ToList();
        await _fixture.Db.UpsertTripsBatchAsync(trips);

        var observations = Enumerable.Range(0, 5)
            .Select(i => MakeObs($"Vaasa:trip{i}", scheduledDep: 24100 + i * 1800))
            .ToList();
        await _fixture.Db.UpsertObservationsBatchAsync(observations);

        var rows = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402);
        Assert.Equal(5, rows.Count);
    }

    [Fact]
    public async Task GetObservationsWithHeadsignFilter()
    {
        await _fixture.Db.UpsertTripsBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = "Vaasa:trip_hs_a",
            ["route_gtfs_id"] = "Vaasa:3",
            ["headsign"] = "Keskusta",
            ["direction_id"] = 1,
        }]);
        await _fixture.Db.UpsertTripsBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = "Vaasa:trip_hs_b",
            ["route_gtfs_id"] = "Vaasa:3",
            ["headsign"] = "Gerby",
            ["direction_id"] = 0,
        }]);
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:trip_hs_a")]);
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:trip_hs_b", scheduledDep: 25000)]);

        var all = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402);
        Assert.Equal(2, all.Count);

        var filtered = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402, headsign: "Keskusta");
        Assert.Single(filtered);
        Assert.Equal("Keskusta", filtered[0].Headsign);
    }

    [Fact]
    public async Task GetObservationsWithRouteFilter()
    {
        await EnsureTripAsync("Vaasa:trip_a", "Vaasa:3");
        await EnsureTripAsync("Vaasa:trip_b", "Vaasa:9");
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:trip_a")]);
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:trip_b")]);

        var all = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402);
        Assert.Equal(2, all.Count);

        var route3 = await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402, route: "3");
        Assert.Single(route3);
        Assert.Equal("3", route3[0].RouteShortName);
    }

    [Fact]
    public async Task CollectionLog()
    {
        await _fixture.Db.LogCollectionAsync("Vaasa:309392", "daily", "2026-04-02", departuresFound: 20);
        await _fixture.Db.LogCollectionAsync("Vaasa:309392", "realtime", departuresFound: 5);

        var daily = await _fixture.Db.GetLatestCollectionAsync("Vaasa:309392", "daily");
        Assert.NotNull(daily);
        Assert.Equal(20, daily.DeparturesFound);

        var rt = await _fixture.Db.GetLatestCollectionAsync("Vaasa:309392", "realtime");
        Assert.NotNull(rt);
        Assert.Equal(5, rt.DeparturesFound);
    }

    [Fact]
    public async Task UpsertObservationsWithDuplicateKeysInOneBatchAppliesThemInOrder()
    {
        await EnsureTripAsync("Vaasa:dup_trip");

        // Same (stop, trip, service date) three times: measured wins over the later propagated
        // value, but the latest scheduled departure is always kept.
        await _fixture.Db.UpsertObservationsBatchAsync([
            MakeObs("Vaasa:dup_trip", scheduledDep: 24100, delay: 10, delaySource: 1),
            MakeObs("Vaasa:dup_trip", scheduledDep: 24200, delay: 90, delaySource: 2),
            MakeObs("Vaasa:dup_trip", scheduledDep: 24300, delay: 20, delaySource: 1),
        ]);

        var row = Assert.Single(await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402));
        Assert.Equal(2, row.DelaySource);
        Assert.Equal(90, row.DepartureDelay);
        Assert.Equal(24300, row.ScheduledDeparture);
    }

    [Fact]
    public async Task UpsertObservationsSkipsUnknownStopsAndTrips()
    {
        await EnsureTripAsync("Vaasa:known_trip");
        var unknownStop = MakeObs("Vaasa:known_trip");
        unknownStop["stop_gtfs_id"] = "Vaasa:does-not-exist";

        await _fixture.Db.UpsertObservationsBatchAsync([
            unknownStop,
            MakeObs("Vaasa:unknown_trip"),
            MakeObs("Vaasa:known_trip", delay: 15, delaySource: 2),
        ]);

        var row = Assert.Single(_fixture.Context.Observations.ToList());
        Assert.Equal(15, row.DepartureDelay);
    }

    [Fact]
    public async Task UpsertObservationStoresNullDelayAndUnknownState()
    {
        await EnsureTripAsync("Vaasa:null_trip");
        var obs = MakeObs("Vaasa:null_trip");
        obs["departure_delay"] = null;
        obs["realtime_state"] = "SOMETHING_NEW";

        await _fixture.Db.UpsertObservationsBatchAsync([obs]);

        var row = Assert.Single(await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402));
        Assert.Null(row.DepartureDelay);
        Assert.Null(row.RealtimeState);
    }

    [Fact]
    public async Task UpsertTripUpdatesRouteAndHeadsign()
    {
        await EnsureTripAsync("Vaasa:moving_trip", "Vaasa:3");
        await _fixture.Db.UpsertTripsBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = "Vaasa:moving_trip", ["route_gtfs_id"] = "Vaasa:9",
            ["headsign"] = "Gerby", ["direction_id"] = null,
        }]);
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:moving_trip")]);

        var row = Assert.Single(await _fixture.Db.GetObservationsAsync("Vaasa:309392", 20260402, 20260402));
        Assert.Equal("9", row.RouteShortName);
        Assert.Equal("Gerby", row.Headsign);
        Assert.Null(row.DirectionId);
    }

    [Fact]
    public async Task UpsertTripsSkipsTripsWithUnknownRoute()
    {
        await _fixture.Db.UpsertTripsBatchAsync([
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:orphan", ["route_gtfs_id"] = "Vaasa:nope",
                ["headsign"] = "X", ["direction_id"] = 0 },
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:noroute", ["route_gtfs_id"] = null,
                ["headsign"] = "X", ["direction_id"] = 0 },
        ]);

        Assert.Empty(_fixture.Context.Trips.ToList());
    }

    [Fact]
    public async Task UpsertRoutesBatchInsertsAndUpdates()
    {
        await _fixture.Db.UpsertRoutesBatchAsync([
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:3", ["short_name"] = "3X",
                ["long_name"] = "Renamed", ["mode"] = "BUS" },
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:42", ["short_name"] = "42",
                ["long_name"] = null, ["mode"] = null },
        ]);

        var routes = _fixture.Context.Routes.ToList();
        Assert.Equal("3X", routes.Single(r => r.GtfsId == "Vaasa:3").ShortName);
        Assert.Equal("Renamed", routes.Single(r => r.GtfsId == "Vaasa:3").LongName);
        Assert.Null(routes.Single(r => r.GtfsId == "Vaasa:42").LongName);
    }

    [Fact]
    public async Task BatchUpsertsUseOneCommandPerBatchInsteadOfOnePerRow()
    {
        var stops = Enumerable.Range(0, 40).Select(i => new Dictionary<string, object?>
        {
            ["gtfs_id"] = $"Vaasa:{500000 + i}", ["name"] = $"Stop {i}", ["code"] = null, ["lat"] = 63.0, ["lon"] = 21.0,
        }).ToList();
        var routes = Enumerable.Range(0, 10).Select(i => new Dictionary<string, object?>
        {
            ["gtfs_id"] = $"Vaasa:r{i}", ["short_name"] = $"{i}", ["long_name"] = null, ["mode"] = "BUS",
        }).ToList();
        var trips = Enumerable.Range(0, 30).Select(i => new Dictionary<string, object?>
        {
            ["gtfs_id"] = $"Vaasa:bulk{i}", ["route_gtfs_id"] = $"Vaasa:r{i % 10}", ["headsign"] = "H", ["direction_id"] = null,
        }).ToList();
        var observations = Enumerable.Range(0, 120).Select(i => new Dictionary<string, object?>
        {
            ["stop_gtfs_id"] = $"Vaasa:{500000 + i % 40}", ["trip_gtfs_id"] = $"Vaasa:bulk{i % 30}",
            ["service_date"] = 20260402 + i / 60, ["scheduled_departure"] = 24000 + i,
            ["departure_delay"] = i, ["delay_source"] = 2, ["realtime_state"] = "UPDATED",
        }).ToList();

        _fixture.Commands.Reset();
        await _fixture.Db.UpsertStopsBatchAsync(stops);
        await _fixture.Db.UpsertRoutesBatchAsync(routes);
        await _fixture.Db.UpsertTripsBatchAsync(trips);
        await _fixture.Db.UpsertObservationsBatchAsync(observations);

        Assert.Equal(4, _fixture.Commands.Count);
        Assert.Equal(120, _fixture.Context.Observations.Count());
        Assert.Equal(30, _fixture.Context.Trips.Count());
    }

    [Fact]
    public async Task UpsertTripLeavesUnchangedRowUntouched()
    {
        await EnsureTripAsync("Vaasa:steady_trip");
        var trip = _fixture.Context.Trips.Single(t => t.GtfsId == "Vaasa:steady_trip");
        trip.UpdatedAt = 1000;
        await _fixture.Context.SaveChangesAsync();
        _fixture.Context.ChangeTracker.Clear();

        await EnsureTripAsync("Vaasa:steady_trip");
        Assert.Equal(1000, _fixture.Context.Trips.Single(t => t.GtfsId == "Vaasa:steady_trip").UpdatedAt);
        _fixture.Context.ChangeTracker.Clear();

        await EnsureTripAsync("Vaasa:steady_trip", "Vaasa:9");
        Assert.True(_fixture.Context.Trips.Single(t => t.GtfsId == "Vaasa:steady_trip").UpdatedAt > 1000);
    }

    [Fact]
    public async Task UpsertStopAlwaysRefreshesLastSeenTimestamp()
    {
        // Discovery relies on updated_at as "last seen in the feed", even when nothing else changed.
        var stop = _fixture.Context.Stops.Single(s => s.GtfsId == "Vaasa:309392");
        stop.UpdatedAt = 1000;
        await _fixture.Context.SaveChangesAsync();
        _fixture.Context.ChangeTracker.Clear();

        await _fixture.Db.UpsertStopAsync("Vaasa:309392", "Gerbynmäentie", null, 63.14, 21.57);

        Assert.True(_fixture.Context.Stops.Single(s => s.GtfsId == "Vaasa:309392").UpdatedAt > 1000);
    }

    [Fact]
    public async Task PurgeObservationsBeforeDeletesOnlyOlderServiceDates()
    {
        await EnsureTripAsync("Vaasa:purge_trip");
        await _fixture.Db.UpsertObservationsBatchAsync(new[] { 20260101, 20260315, 20260316, 20260402 }
            .Select(date => { var o = MakeObs("Vaasa:purge_trip"); o["service_date"] = date; return o; }).ToList());

        var deleted = await _fixture.Db.PurgeObservationsBeforeAsync(20260316);

        Assert.Equal(2, deleted);
        Assert.Equal(new[] { 20260316, 20260402 },
            _fixture.Context.Observations.Select(o => o.ServiceDate).OrderBy(d => d).ToArray());
    }

    [Fact]
    public async Task PurgeObservationsBeforeStopsAtTheBatchLimit()
    {
        await EnsureTripAsync("Vaasa:purge_trip");
        await _fixture.Db.UpsertObservationsBatchAsync(Enumerable.Range(0, 25)
            .Select(i => { var o = MakeObs("Vaasa:purge_trip"); o["service_date"] = 20250101 + i; return o; }).ToList());

        var first = await _fixture.Db.PurgeObservationsBeforeAsync(20260101, batchSize: 4, maxBatches: 3);
        Assert.Equal(12, first);
        Assert.Equal(13, _fixture.Context.Observations.Count());

        var second = await _fixture.Db.PurgeObservationsBeforeAsync(20260101, batchSize: 10, maxBatches: 5);
        Assert.Equal(13, second);
        Assert.Empty(_fixture.Context.Observations.ToList());
    }

    [Fact]
    public async Task PurgeObservationsBeforeStopsStartingBatchesOnceTheTimeBudgetIsSpent()
    {
        await EnsureTripAsync("Vaasa:purge_trip");
        await _fixture.Db.UpsertObservationsBatchAsync(Enumerable.Range(0, 10)
            .Select(i => { var o = MakeObs("Vaasa:purge_trip"); o["service_date"] = 20250101 + i; return o; }).ToList());

        // An exhausted budget still lets the first batch run, so every call makes progress.
        var deleted = await _fixture.Db.PurgeObservationsBeforeAsync(20260101, batchSize: 3, maxBatches: 100,
            timeBudget: TimeSpan.Zero);

        Assert.Equal(3, deleted);
        Assert.Equal(7, _fixture.Context.Observations.Count());
    }

    [Fact]
    public async Task HasObservationsBeforeReportsWhetherExpiredRowsRemain()
    {
        await EnsureTripAsync("Vaasa:purge_trip");
        await _fixture.Db.UpsertObservationsBatchAsync([MakeObs("Vaasa:purge_trip")]);   // 2026-04-02

        Assert.True(await _fixture.Db.HasObservationsBeforeAsync(20260403));
        Assert.False(await _fixture.Db.HasObservationsBeforeAsync(20260402));
    }

    [Fact]
    public async Task PurgeCollectionLogBeforeDeletesOnlyOlderEntries()
    {
        await _fixture.Db.LogCollectionAsync("Vaasa", "realtime", departuresFound: 1);
        await _fixture.Db.LogCollectionAsync("Vaasa", "realtime", departuresFound: 2);
        var oldest = _fixture.Context.CollectionLog.OrderBy(l => l.Id).First();
        oldest.QueriedAt = 1_000_000;
        await _fixture.Context.SaveChangesAsync();

        var deleted = await _fixture.Db.PurgeCollectionLogBeforeAsync(2_000_000);

        Assert.Equal(1, deleted);
        Assert.Equal(2, Assert.Single(_fixture.Context.CollectionLog.ToList()).DeparturesFound);
    }

    [Fact]
    public async Task FacetsListOptionsFilteredByTheOtherDimensions()
    {
        await _fixture.Db.UpsertStopAsync("Vaasa:200001", "Aatos", null, null, null);
        await _fixture.Db.UpsertStopAsync("Other:1", "Other feed stop", null, null, null);
        await _fixture.Db.UpsertTripsBatchAsync([
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:f_3k", ["route_gtfs_id"] = "Vaasa:3",
                ["headsign"] = "Keskusta", ["direction_id"] = 0 },
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:f_3g", ["route_gtfs_id"] = "Vaasa:3",
                ["headsign"] = "Gerby", ["direction_id"] = 1 },
            new Dictionary<string, object?> { ["gtfs_id"] = "Vaasa:f_9k", ["route_gtfs_id"] = "Vaasa:9",
                ["headsign"] = "Keskusta", ["direction_id"] = 0 },
        ]);
        Dictionary<string, object?> Obs(string stop, string trip, int date, int dep) => new()
        {
            ["stop_gtfs_id"] = stop, ["trip_gtfs_id"] = trip, ["service_date"] = date,
            ["scheduled_departure"] = dep, ["departure_delay"] = 0, ["delay_source"] = 2,
            ["realtime_state"] = "UPDATED",
        };
        await _fixture.Db.UpsertObservationsBatchAsync([
            Obs("Vaasa:309392", "Vaasa:f_3k", 20260402, 7 * 3600),
            Obs("Vaasa:309392", "Vaasa:f_3g", 20260402, 8 * 3600),
            Obs("Vaasa:200001", "Vaasa:f_9k", 20260402, 9 * 3600),
            Obs("Other:1", "Vaasa:f_9k", 20260402, 9 * 3600),
            Obs("Vaasa:200001", "Vaasa:f_3g", 20260410, 9 * 3600),   // outside the date range
        ]);

        var all = await FacetsAsync(null, null, null);
        Assert.Equal(new[] { "Vaasa:200001", "Vaasa:309392" }, all.Stops);   // ordered by stop name
        Assert.Equal(new[] { "3", "9" }, all.Routes);
        Assert.Equal(new[] { "Gerby", "Keskusta" }, all.Headsigns);

        var byStop = await FacetsAsync("Vaasa:200001", null, null);
        Assert.Equal(new[] { "Vaasa:200001", "Vaasa:309392" }, byStop.Stops);   // not narrowed by its own filter
        Assert.Equal(new[] { "9" }, byStop.Routes);
        Assert.Equal(new[] { "Keskusta" }, byStop.Headsigns);

        var byRoute = await FacetsAsync(null, "3", null);
        Assert.Equal(new[] { "Vaasa:309392" }, byRoute.Stops);
        Assert.Equal(new[] { "3", "9" }, byRoute.Routes);
        Assert.Equal(new[] { "Gerby", "Keskusta" }, byRoute.Headsigns);

        var byHeadsign = await FacetsAsync(null, null, "Gerby");
        Assert.Equal(new[] { "Vaasa:309392" }, byHeadsign.Stops);
        Assert.Equal(new[] { "3" }, byHeadsign.Routes);
        Assert.Equal(new[] { "Gerby", "Keskusta" }, byHeadsign.Headsigns);

        var byRouteAndHeadsign = await FacetsAsync(null, "9", "Keskusta");
        Assert.Equal(new[] { "Vaasa:200001" }, byRouteAndHeadsign.Stops);
        Assert.Equal(new[] { "3", "9" }, byRouteAndHeadsign.Routes);
        Assert.Equal(new[] { "Keskusta" }, byRouteAndHeadsign.Headsigns);

        var byTime = await FacetsAsync(null, null, null, timeFrom: 7 * 3600 + 1800, timeTo: 8 * 3600 + 1800);
        Assert.Equal(new[] { "Vaasa:309392" }, byTime.Stops);
        Assert.Equal(new[] { "3" }, byTime.Routes);
        Assert.Equal(new[] { "Gerby" }, byTime.Headsigns);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static readonly JsonSerializerOptions SnakeCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>Reads facets the way the API serializes them: stop values, routes, headsigns.</summary>
    private async Task<(string[] Stops, string[] Routes, string[] Headsigns)> FacetsAsync(
        string? stopId, string? route, string? headsign, int? timeFrom = null, int? timeTo = null)
    {
        object result = await _fixture.Db.GetFacetsAsync(stopId, route, headsign, 20260402, 20260402,
            timeFrom, timeTo, "Vaasa");
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result, result.GetType(), SnakeCase));
        string[] Strings(string name) =>
            doc.RootElement.GetProperty(name).EnumerateArray().Select(e => e.GetString()!).ToArray();
        var stops = doc.RootElement.GetProperty("stops").EnumerateArray()
            .Select(e => e.GetProperty("value").GetString()!).ToArray();
        return (stops, Strings("routes"), Strings("headsigns"));
    }

    private async Task EnsureTripAsync(string tripId, string routeGtfsId = "Vaasa:3")
    {
        await _fixture.Db.UpsertTripsBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = tripId,
            ["route_gtfs_id"] = routeGtfsId,
            ["headsign"] = "Keskusta",
            ["direction_id"] = 1,
        }]);
    }

    private static Dictionary<string, object?> MakeObs(string tripId,
        int scheduledDep = 24100, int delay = 0, int delaySource = 0)
    {
        return new Dictionary<string, object?>
        {
            ["stop_gtfs_id"] = "Vaasa:309392",
            ["trip_gtfs_id"] = tripId,
            ["service_date"] = 20260402,
            ["scheduled_departure"] = scheduledDep,
            ["departure_delay"] = delay,
            ["delay_source"] = delaySource,
            ["realtime_state"] = "SCHEDULED",
        };
    }
}
