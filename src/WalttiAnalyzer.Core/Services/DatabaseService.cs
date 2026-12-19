using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WalttiAnalyzer.Core.Data;
using WalttiAnalyzer.Core.Models;

namespace WalttiAnalyzer.Core.Services;

public class DatabaseService
{
    private readonly WalttiDbContext _context;
    private readonly ILogger<DatabaseService> _logger;
    private readonly ReportDb _reports;

    private bool IsSqlite => _context.Database.ProviderName?.Contains("Sqlite") ?? false;

    /// <summary>Ids of the seeded realtime_states rows (see <see cref="SeedRealtimeStates"/>).</summary>
    private static readonly Dictionary<string, int> RealtimeStateIds = new()
    {
        ["SCHEDULED"] = 0, ["UPDATED"] = 1, ["CANCELED"] = 2, ["SKIPPED"] = 3, ["ADDED"] = 4, ["MODIFIED"] = 5,
    };

    public DatabaseService(WalttiDbContext context, ILogger<DatabaseService> logger)
    {
        _context = context;
        _logger = logger;
        _reports = new ReportDb(context, logger);
    }

    // -----------------------------------------------------------------------
    // Schema
    // -----------------------------------------------------------------------

    public void EnsureCreated()
    {
        _context.Database.EnsureCreated();
        ApplySchemaMigrations();
        SeedRealtimeStates();
    }

    // -----------------------------------------------------------------------
    // Schema migrations
    // (EnsureCreated only creates tables for a blank DB; these patches apply
    //  to existing databases that have an older schema.)
    // -----------------------------------------------------------------------

    private void ApplySchemaMigrations()
    {
        // v2: routes table, trips.route_id FK, observations rebuilt with new schema
        if (!TableExists("routes"))
        {
            _logger.LogInformation("Schema migration: creating routes table");
            if (IsSqlite)
            {
                _context.Database.ExecuteSqlRaw(@"
                    CREATE TABLE IF NOT EXISTS routes (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        gtfs_id TEXT NOT NULL UNIQUE,
                        short_name TEXT,
                        long_name TEXT,
                        mode TEXT,
                        updated_at INTEGER NOT NULL DEFAULT 0
                    )");
            }
            else
            {
                _context.Database.ExecuteSqlRaw(@"
                    CREATE TABLE routes (
                        id BIGINT NOT NULL IDENTITY(1,1),
                        gtfs_id NVARCHAR(450) NOT NULL,
                        short_name NVARCHAR(MAX) NULL,
                        long_name NVARCHAR(MAX) NULL,
                        mode NVARCHAR(MAX) NULL,
                        updated_at BIGINT NOT NULL DEFAULT 0,
                        CONSTRAINT PK_routes PRIMARY KEY (id),
                        CONSTRAINT UQ_routes_gtfs_id UNIQUE (gtfs_id)
                    )");
            }
        }

        if (!ColumnExists("trips", "route_id"))
        {
            _logger.LogInformation("Schema migration: adding trips.route_id");
            if (IsSqlite)
                _context.Database.ExecuteSqlRaw("ALTER TABLE trips ADD COLUMN route_id INTEGER NOT NULL DEFAULT 0");
            else
                _context.Database.ExecuteSqlRaw("ALTER TABLE trips ADD route_id BIGINT NOT NULL DEFAULT 0");
        }

        // service_date changed from string to int, and queried_at (NOT NULL, no default) was
        // removed. Both make the old table incompatible. Rebuild it when service_date is the
        // wrong type — old data is unusable anyway (wrong format, missing delay_source).
        if (ObservationsServiceDateIsString())
        {
            _logger.LogInformation("Schema migration: rebuilding observations table (service_date type change + column cleanup)");
            RebuildObservationsTable();
        }
        else if (!ColumnExists("observations", "delay_source"))
        {
            _logger.LogInformation("Schema migration: adding observations.delay_source");
            if (IsSqlite)
                _context.Database.ExecuteSqlRaw("ALTER TABLE observations ADD COLUMN delay_source INTEGER NOT NULL DEFAULT 0");
            else
                _context.Database.ExecuteSqlRaw("ALTER TABLE observations ADD delay_source INT NOT NULL DEFAULT 0");
        }

        EnsurePerformanceIndexes();
    }

    private void EnsurePerformanceIndexes()
    {
        if (!IndexExists("observations", "idx_obs_date_report"))
        {
            _logger.LogInformation("Schema migration: creating date-range report index");
            _context.Database.ExecuteSqlRaw(IsSqlite
                ? "CREATE INDEX idx_obs_date_report ON observations (service_date, scheduled_departure)"
                : @"CREATE INDEX idx_obs_date_report
                    ON observations (service_date, scheduled_departure)
                    INCLUDE (stop_id, trip_id, departure_delay, delay_source, realtime_state_id)
                    WITH (MAXDOP = 1)");
        }

        if (!IndexExists("collection_log", "idx_collection_log_lookup"))
        {
            _logger.LogInformation("Schema migration: creating collection-log lookup index");
            _context.Database.ExecuteSqlRaw(IsSqlite
                ? "CREATE INDEX idx_collection_log_lookup ON collection_log (queried_at DESC)"
                : @"CREATE INDEX idx_collection_log_lookup ON collection_log (queried_at DESC)
                    INCLUDE (stop_gtfs_id, query_type)
                    WITH (MAXDOP = 1)");
        }
    }

    /// <summary>Returns true when the observations.service_date column is not a numeric type,
    /// meaning the table was created with the old schema (string service dates).</summary>
    private bool ObservationsServiceDateIsString()
    {
        var conn = _context.Database.GetDbConnection();
        bool wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = IsSqlite
                ? "SELECT type FROM pragma_table_info('observations') WHERE name='service_date'"
                : "SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='observations' AND COLUMN_NAME='service_date'";
            var result = cmd.ExecuteScalar();
            if (result == null || result == DBNull.Value) return false;
            var typeStr = result.ToString()!.ToUpperInvariant();
            // SQLite stores as "INTEGER"; SQL Server stores as "int"
            return !typeStr.Contains("INT");
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    private void RebuildObservationsTable()
    {
        if (IsSqlite)
        {
            _context.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS observations");
            _context.Database.ExecuteSqlRaw(@"
                CREATE TABLE observations (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    stop_id INTEGER NOT NULL,
                    trip_id INTEGER NOT NULL,
                    service_date INTEGER NOT NULL,
                    scheduled_departure INTEGER NOT NULL,
                    departure_delay INTEGER NULL,
                    delay_source INTEGER NOT NULL DEFAULT 0,
                    realtime_state_id INTEGER NULL,
                    FOREIGN KEY (stop_id) REFERENCES stops(id),
                    FOREIGN KEY (trip_id) REFERENCES trips(id),
                    FOREIGN KEY (realtime_state_id) REFERENCES realtime_states(id),
                    UNIQUE (stop_id, trip_id, service_date)
                )");
            _context.Database.ExecuteSqlRaw(
                "CREATE INDEX idx_obs_stop_date ON observations (stop_id, service_date)");
            _context.Database.ExecuteSqlRaw(
                "CREATE INDEX idx_obs_date_report ON observations (service_date, scheduled_departure)");
        }
        else
        {
            _context.Database.ExecuteSqlRaw("DROP TABLE observations");
            _context.Database.ExecuteSqlRaw(@"
                CREATE TABLE observations (
                    id BIGINT NOT NULL IDENTITY(1,1),
                    stop_id BIGINT NOT NULL,
                    trip_id BIGINT NOT NULL,
                    service_date INT NOT NULL,
                    scheduled_departure INT NOT NULL,
                    departure_delay INT NULL,
                    delay_source INT NOT NULL DEFAULT 0,
                    realtime_state_id INT NULL,
                    CONSTRAINT PK_observations PRIMARY KEY (id),
                    CONSTRAINT FK_obs_stops FOREIGN KEY (stop_id) REFERENCES stops(id),
                    CONSTRAINT FK_obs_trips FOREIGN KEY (trip_id) REFERENCES trips(id),
                    CONSTRAINT FK_obs_states FOREIGN KEY (realtime_state_id) REFERENCES realtime_states(id),
                    CONSTRAINT uq_obs_stop_trip_date UNIQUE (stop_id, trip_id, service_date)
                )");
            _context.Database.ExecuteSqlRaw(
                "CREATE INDEX idx_obs_stop_date ON observations (stop_id, service_date)");
            _context.Database.ExecuteSqlRaw(@"CREATE INDEX idx_obs_date_report
                ON observations (service_date, scheduled_departure)
                INCLUDE (stop_id, trip_id, departure_delay, delay_source, realtime_state_id)");
        }
    }

    private bool IndexExists(string tableName, string indexName)
    {
        var conn = _context.Database.GetDbConnection();
        bool wasOpen = conn.State == ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = IsSqlite
                ? "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name=@table AND name=@index"
                : "SELECT name FROM sys.indexes WHERE object_id=OBJECT_ID(@table) AND name=@index";
            AddParameter(cmd, "@table", tableName);
            AddParameter(cmd, "@index", indexName);
            var result = cmd.ExecuteScalar();
            return result != null && result != DBNull.Value;
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private bool TableExists(string tableName)
    {
        var conn = _context.Database.GetDbConnection();
        bool wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = IsSqlite
                ? $"SELECT name FROM sqlite_master WHERE type='table' AND name='{tableName}'"
                : $"SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='{tableName}' AND TABLE_TYPE='BASE TABLE'";
            var result = cmd.ExecuteScalar();
            return result != null && result != DBNull.Value;
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    private bool ColumnExists(string tableName, string columnName)
    {
        var conn = _context.Database.GetDbConnection();
        bool wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = IsSqlite
                ? $"SELECT name FROM pragma_table_info('{tableName}') WHERE name='{columnName}'"
                : $"SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='{tableName}' AND COLUMN_NAME='{columnName}'";
            var result = cmd.ExecuteScalar();
            return result != null && result != DBNull.Value;
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    private void SeedRealtimeStates()
    {
        var wanted = new (int Id, string Name)[]
        {
            (0, "SCHEDULED"),
            (1, "UPDATED"),
            (2, "CANCELED"),
            (3, "SKIPPED"),
            (4, "ADDED"),
            (5, "MODIFIED"),
        };
        var existing = _context.RealtimeStates.Select(rs => rs.Name).ToHashSet();
        var toAdd = wanted.Where(w => !existing.Contains(w.Name)).ToList();
        if (toAdd.Count == 0) return;
        foreach (var (id, name) in toAdd)
            _context.RealtimeStates.Add(new RealtimeState { Id = id, Name = name });
        _context.SaveChanges();
    }

    // -----------------------------------------------------------------------
    // Stop operations
    // -----------------------------------------------------------------------

    // Upserts are set-based: each batch is sent as one JSON array and applied by a single
    // statement (MERGE ... OPENJSON on SQL Server, INSERT ... ON CONFLICT over json_each on
    // SQLite). A poll cycle touches hundreds of rows every few minutes, so one round trip and
    // one transaction per row is what made collection expensive.

    public Task UpsertStopAsync(string gtfsId, string name, string? code, double? lat, double? lon) =>
        UpsertStopsBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = gtfsId, ["name"] = name, ["code"] = code, ["lat"] = lat, ["lon"] = lon,
        }]);

    /// <summary>
    /// Inserts or updates stops. updated_at is always refreshed, also for unchanged stops:
    /// it records when discovery last saw the stop in the feed.
    /// </summary>
    public async Task UpsertStopsBatchAsync(List<Dictionary<string, object?>> stops)
    {
        if (stops.Count == 0) return;
        var json = ToJsonRows(LastPerKey(stops, s => (string)s["gtfs_id"]!), s => new object?[]
        {
            s["gtfs_id"], s["name"], s.GetValueOrDefault("code"), s.GetValueOrDefault("lat"), s.GetValueOrDefault("lon"),
        });
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var sql = IsSqlite
            ? @"INSERT INTO stops (gtfs_id, name, code, lat, lon, updated_at)
                SELECT json_extract(j.value, '$[0]'), json_extract(j.value, '$[1]'), json_extract(j.value, '$[2]'),
                       json_extract(j.value, '$[3]'), json_extract(j.value, '$[4]'), {1}
                FROM json_each({0}) AS j WHERE true
                ON CONFLICT(gtfs_id) DO UPDATE SET
                    name=excluded.name, code=excluded.code,
                    lat=excluded.lat, lon=excluded.lon, updated_at=excluded.updated_at"
            : @"MERGE stops AS t
                USING (SELECT gtfs_id, name, code, lat, lon
                       FROM OPENJSON({0}) WITH (gtfs_id NVARCHAR(450) '$[0]', name NVARCHAR(MAX) '$[1]',
                           code NVARCHAR(MAX) '$[2]', lat FLOAT '$[3]', lon FLOAT '$[4]')) AS s
                ON t.gtfs_id = s.gtfs_id
                WHEN MATCHED THEN UPDATE SET
                    name=s.name, code=s.code, lat=s.lat, lon=s.lon, updated_at={1}
                WHEN NOT MATCHED THEN INSERT (gtfs_id, name, code, lat, lon, updated_at)
                    VALUES (s.gtfs_id, s.name, s.code, s.lat, s.lon, {1});";
        await _context.Database.ExecuteSqlRawAsync(sql, json, now);
    }

    public async Task<Stop?> GetStopAsync(string gtfsId) =>
        await _context.Stops.FirstOrDefaultAsync(s => s.GtfsId == gtfsId);

    public async Task<List<Stop>> GetAllStopsAsync(string? feedId = null, CancellationToken ct = default)
    {
        var q = _context.Stops.AsQueryable();
        if (!string.IsNullOrEmpty(feedId))
            q = q.Where(s => s.GtfsId.StartsWith(feedId + ":"));
        return await q.OrderBy(s => s.Name).ToListAsync(ct);
    }

    /// <summary>
    /// Stop IDs for polling, ordered by stop name. When <paramref name="updatedSinceUnix"/>
    /// is set, only stops whose updated_at is at or after that time are returned —
    /// discovery refreshes updated_at for every stop still present in the feed, so this
    /// excludes stops that have been removed from the feed.
    /// </summary>
    public async Task<List<string>> GetAllStopIdsAsync(string? feedId = null, long? updatedSinceUnix = null)
    {
        var q = _context.Stops.AsQueryable();
        if (!string.IsNullOrEmpty(feedId))
            q = q.Where(s => s.GtfsId.StartsWith(feedId + ":"));
        if (updatedSinceUnix.HasValue)
            q = q.Where(s => s.UpdatedAt >= updatedSinceUnix.Value);
        return await q.OrderBy(s => s.Name).Select(s => s.GtfsId).ToListAsync();
    }

    // -----------------------------------------------------------------------
    // Route operations
    // -----------------------------------------------------------------------

    public Task UpsertRouteAsync(string gtfsId, string? shortName, string? longName, string? mode) =>
        UpsertRoutesBatchAsync([new Dictionary<string, object?>
        {
            ["gtfs_id"] = gtfsId, ["short_name"] = shortName, ["long_name"] = longName, ["mode"] = mode,
        }]);

    /// <summary>Inserts new routes and updates changed ones; unchanged routes are not written.</summary>
    public async Task UpsertRoutesBatchAsync(List<Dictionary<string, object?>> routes)
    {
        if (routes.Count == 0) return;
        var json = ToJsonRows(LastPerKey(routes, r => (string)r["gtfs_id"]!), r => new object?[]
        {
            r["gtfs_id"], r.GetValueOrDefault("short_name"), r.GetValueOrDefault("long_name"), r.GetValueOrDefault("mode"),
        });
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var sql = IsSqlite
            ? @"INSERT INTO routes (gtfs_id, short_name, long_name, mode, updated_at)
                SELECT json_extract(j.value, '$[0]'), json_extract(j.value, '$[1]'),
                       json_extract(j.value, '$[2]'), json_extract(j.value, '$[3]'), {1}
                FROM json_each({0}) AS j WHERE true
                ON CONFLICT(gtfs_id) DO UPDATE SET
                    short_name=excluded.short_name, long_name=excluded.long_name,
                    mode=excluded.mode, updated_at=excluded.updated_at
                WHERE routes.short_name IS NOT excluded.short_name
                   OR routes.long_name IS NOT excluded.long_name
                   OR routes.mode IS NOT excluded.mode"
            : @"MERGE routes AS t
                USING (SELECT gtfs_id, short_name, long_name, mode
                       FROM OPENJSON({0}) WITH (gtfs_id NVARCHAR(450) '$[0]', short_name NVARCHAR(MAX) '$[1]',
                           long_name NVARCHAR(MAX) '$[2]', mode NVARCHAR(MAX) '$[3]')) AS s
                ON t.gtfs_id = s.gtfs_id
                WHEN MATCHED AND NOT EXISTS (SELECT t.short_name, t.long_name, t.mode
                                             INTERSECT SELECT s.short_name, s.long_name, s.mode)
                    THEN UPDATE SET short_name=s.short_name, long_name=s.long_name, mode=s.mode, updated_at={1}
                WHEN NOT MATCHED THEN INSERT (gtfs_id, short_name, long_name, mode, updated_at)
                    VALUES (s.gtfs_id, s.short_name, s.long_name, s.mode, {1});";
        await _context.Database.ExecuteSqlRawAsync(sql, json, now);
    }

    public async Task<List<string>> GetAllRoutesAsync(string? feedId = null, CancellationToken ct = default)
    {
        var q = _context.Routes.Where(r => r.ShortName != null);
        if (!string.IsNullOrEmpty(feedId))
            q = q.Where(r => r.GtfsId.StartsWith(feedId + ":"));
        return await q.Select(r => r.ShortName!).Distinct().OrderBy(r => r).ToListAsync(ct);
    }

    public async Task<List<string>> GetRoutesForStopAsync(string stopId, CancellationToken ct = default)
    {
        return await _context.Observations
            .Where(o => o.Stop!.GtfsId == stopId)
            .Select(o => o.Trip!.Route!.ShortName!)
            .Where(n => n != null)
            .Distinct().OrderBy(r => r).ToListAsync(ct);
    }

    public async Task<List<string>> GetAllHeadsignsAsync(string? feedId = null, CancellationToken ct = default)
    {
        var q = _context.Trips.Where(t => t.Headsign != null);
        if (!string.IsNullOrEmpty(feedId))
            q = q.Where(t => t.Route!.GtfsId.StartsWith(feedId + ":"));
        return await q.Select(t => t.Headsign!).Distinct().OrderBy(h => h).ToListAsync(ct);
    }

    public async Task<List<string>> GetHeadsignsForStopAsync(string stopId, CancellationToken ct = default)
    {
        return await _context.Observations
            .Where(o => o.Stop!.GtfsId == stopId)
            .Select(o => o.Trip!.Headsign!)
            .Where(h => h != null)
            .Distinct().OrderBy(h => h).ToListAsync(ct);
    }

    // -----------------------------------------------------------------------
    // Trip operations
    // -----------------------------------------------------------------------

    /// <summary>
    /// Inserts new trips and updates changed ones; unchanged trips are not written. Trips whose
    /// route is not stored yet are skipped.
    /// </summary>
    public async Task UpsertTripsBatchAsync(List<Dictionary<string, object?>> trips)
    {
        if (trips.Count == 0) return;
        var json = ToJsonRows(LastPerKey(trips, t => (string)t["gtfs_id"]!), t => new object?[]
        {
            t["gtfs_id"], t.GetValueOrDefault("route_gtfs_id"), t.GetValueOrDefault("headsign"), t.GetValueOrDefault("direction_id"),
        });
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var sql = IsSqlite
            ? @"INSERT INTO trips (gtfs_id, route_id, headsign, direction_id, updated_at)
                SELECT json_extract(j.value, '$[0]'), r.id, json_extract(j.value, '$[2]'), json_extract(j.value, '$[3]'), {1}
                FROM json_each({0}) AS j
                JOIN routes r ON r.gtfs_id = json_extract(j.value, '$[1]')
                WHERE true
                ON CONFLICT(gtfs_id) DO UPDATE SET
                    route_id=excluded.route_id, headsign=excluded.headsign,
                    direction_id=excluded.direction_id, updated_at=excluded.updated_at
                WHERE trips.route_id <> excluded.route_id
                   OR trips.headsign IS NOT excluded.headsign
                   OR trips.direction_id IS NOT excluded.direction_id"
            : @"MERGE trips AS t
                USING (SELECT j.gtfs_id, r.id AS route_id, j.headsign, j.direction_id
                       FROM OPENJSON({0}) WITH (gtfs_id NVARCHAR(450) '$[0]', route_gtfs_id NVARCHAR(450) '$[1]',
                           headsign NVARCHAR(MAX) '$[2]', direction_id INT '$[3]') AS j
                       JOIN routes r ON r.gtfs_id = j.route_gtfs_id) AS s
                ON t.gtfs_id = s.gtfs_id
                WHEN MATCHED AND NOT EXISTS (SELECT t.route_id, t.headsign, t.direction_id
                                             INTERSECT SELECT s.route_id, s.headsign, s.direction_id)
                    THEN UPDATE SET route_id=s.route_id, headsign=s.headsign,
                        direction_id=s.direction_id, updated_at={1}
                WHEN NOT MATCHED THEN INSERT (gtfs_id, route_id, headsign, direction_id, updated_at)
                    VALUES (s.gtfs_id, s.route_id, s.headsign, s.direction_id, {1});";
        await _context.Database.ExecuteSqlRawAsync(sql, json, now);
    }

    // -----------------------------------------------------------------------
    // Observation operations
    // -----------------------------------------------------------------------

    /// <summary>
    /// Inserts or updates the best known result per (stop, trip, service date). A higher
    /// delay_source always wins (MEASURED(2) > PROPAGATED(1) > SCHEDULED(0)); the scheduled
    /// departure is always refreshed. Rows that would not change are not written, and
    /// observations for unknown stops or trips are skipped.
    /// </summary>
    public async Task UpsertObservationsBatchAsync(List<Dictionary<string, object?>> observations)
    {
        if (observations.Count == 0) return;

        // A single statement cannot touch the same row twice, so fold duplicates of a key in
        // order, applying the same precedence the database applies between batches.
        var folded = new Dictionary<(string Stop, string Trip, int Date), ObservationRow>();
        foreach (var obs in observations)
        {
            var stateName = obs.GetValueOrDefault("realtime_state") as string;
            var row = new ObservationRow(
                (string)obs["stop_gtfs_id"]!, (string)obs["trip_gtfs_id"]!,
                Convert.ToInt32(obs["service_date"]), Convert.ToInt32(obs["scheduled_departure"]),
                GetNullableInt(obs, "departure_delay"), Convert.ToInt32(obs["delay_source"]),
                stateName != null && RealtimeStateIds.TryGetValue(stateName, out var stateId) ? stateId : null);
            var key = (row.StopGtfsId, row.TripGtfsId, row.ServiceDate);
            folded[key] = folded.TryGetValue(key, out var earlier) && row.DelaySource < earlier.DelaySource
                ? earlier with { ScheduledDeparture = row.ScheduledDeparture }
                : row;
        }
        var json = ToJsonRows(folded.Values, r => new object?[]
        {
            r.StopGtfsId, r.TripGtfsId, r.ServiceDate, r.ScheduledDeparture, r.DepartureDelay, r.DelaySource, r.RealtimeStateId,
        });

        var sql = IsSqlite
            ? @"INSERT INTO observations (stop_id, trip_id, service_date,
                    scheduled_departure, departure_delay, delay_source, realtime_state_id)
                SELECT st.id, tr.id, json_extract(j.value, '$[2]'), json_extract(j.value, '$[3]'),
                       json_extract(j.value, '$[4]'), json_extract(j.value, '$[5]'), json_extract(j.value, '$[6]')
                FROM json_each({0}) AS j
                JOIN stops st ON st.gtfs_id = json_extract(j.value, '$[0]')
                JOIN trips tr ON tr.gtfs_id = json_extract(j.value, '$[1]')
                WHERE true
                ON CONFLICT(stop_id, trip_id, service_date) DO UPDATE SET
                    scheduled_departure=excluded.scheduled_departure,
                    departure_delay=CASE WHEN excluded.delay_source >= delay_source
                        THEN excluded.departure_delay ELSE departure_delay END,
                    delay_source=CASE WHEN excluded.delay_source >= delay_source
                        THEN excluded.delay_source ELSE delay_source END,
                    realtime_state_id=CASE WHEN excluded.delay_source >= delay_source
                        THEN excluded.realtime_state_id ELSE realtime_state_id END
                WHERE observations.scheduled_departure <> excluded.scheduled_departure
                   OR (excluded.delay_source >= observations.delay_source
                       AND (observations.delay_source <> excluded.delay_source
                            OR observations.departure_delay IS NOT excluded.departure_delay
                            OR observations.realtime_state_id IS NOT excluded.realtime_state_id))"
            : @"MERGE observations AS t
                USING (SELECT st.id AS stop_id, tr.id AS trip_id, j.service_date, j.scheduled_departure,
                              j.departure_delay, j.delay_source, j.realtime_state_id
                       FROM OPENJSON({0}) WITH (stop_gtfs_id NVARCHAR(450) '$[0]', trip_gtfs_id NVARCHAR(450) '$[1]',
                           service_date INT '$[2]', scheduled_departure INT '$[3]', departure_delay INT '$[4]',
                           delay_source INT '$[5]', realtime_state_id INT '$[6]') AS j
                       JOIN stops st ON st.gtfs_id = j.stop_gtfs_id
                       JOIN trips tr ON tr.gtfs_id = j.trip_gtfs_id) AS s
                ON t.stop_id=s.stop_id AND t.trip_id=s.trip_id AND t.service_date=s.service_date
                WHEN MATCHED AND (t.scheduled_departure <> s.scheduled_departure
                        OR (s.delay_source >= t.delay_source
                            AND NOT EXISTS (SELECT t.departure_delay, t.delay_source, t.realtime_state_id
                                            INTERSECT SELECT s.departure_delay, s.delay_source, s.realtime_state_id)))
                    THEN UPDATE SET
                        scheduled_departure=s.scheduled_departure,
                        departure_delay=CASE WHEN s.delay_source >= t.delay_source
                            THEN s.departure_delay ELSE t.departure_delay END,
                        delay_source=CASE WHEN s.delay_source >= t.delay_source
                            THEN s.delay_source ELSE t.delay_source END,
                        realtime_state_id=CASE WHEN s.delay_source >= t.delay_source
                            THEN s.realtime_state_id ELSE t.realtime_state_id END
                WHEN NOT MATCHED THEN INSERT (stop_id, trip_id, service_date, scheduled_departure,
                    departure_delay, delay_source, realtime_state_id)
                VALUES (s.stop_id, s.trip_id, s.service_date, s.scheduled_departure,
                    s.departure_delay, s.delay_source, s.realtime_state_id);";
        await _context.Database.ExecuteSqlRawAsync(sql, json);
    }

    private sealed record ObservationRow(string StopGtfsId, string TripGtfsId, int ServiceDate,
        int ScheduledDeparture, int? DepartureDelay, int DelaySource, int? RealtimeStateId);

    /// <summary>Serializes rows as a JSON array of positional arrays, the input of the set-based upserts.</summary>
    private static string ToJsonRows<T>(IEnumerable<T> rows, Func<T, object?[]> columns) =>
        JsonSerializer.Serialize(rows.Select(columns));

    /// <summary>Keeps the last row per key, so one statement never touches the same row twice.</summary>
    private static IEnumerable<Dictionary<string, object?>> LastPerKey(
        List<Dictionary<string, object?>> rows, Func<Dictionary<string, object?>, string> key)
    {
        var byKey = new Dictionary<string, Dictionary<string, object?>>();
        foreach (var row in rows) byKey[key(row)] = row;
        return byKey.Values;
    }

    // -----------------------------------------------------------------------
    // Retention
    // -----------------------------------------------------------------------

    /// <summary>
    /// Deletes observations with a service date before <paramref name="cutoffServiceDate"/>
    /// (YYYYMMDD), at most <paramref name="batchSize"/> rows per statement and
    /// <paramref name="maxBatches"/> statements per call. Small batches keep each delete short
    /// and below the lock-escalation threshold, so collection and reports are not blocked.
    /// No further batch is started once <paramref name="timeBudget"/> is spent.
    /// Returns the number of rows deleted.
    /// </summary>
    public Task<int> PurgeObservationsBeforeAsync(int cutoffServiceDate, int batchSize = 1000,
        int maxBatches = 20, TimeSpan? timeBudget = null, CancellationToken ct = default) =>
        DeleteInBatchesAsync("observations", "service_date", cutoffServiceDate, batchSize, maxBatches, timeBudget, ct);

    /// <summary>Deletes collection log entries queried before <paramref name="cutoffUnix"/>, in batches.</summary>
    public Task<int> PurgeCollectionLogBeforeAsync(long cutoffUnix, int batchSize = 1000,
        int maxBatches = 20, TimeSpan? timeBudget = null, CancellationToken ct = default) =>
        DeleteInBatchesAsync("collection_log", "queried_at", cutoffUnix, batchSize, maxBatches, timeBudget, ct);

    public Task<bool> HasObservationsBeforeAsync(int cutoffServiceDate, CancellationToken ct = default) =>
        _context.Observations.AnyAsync(o => o.ServiceDate < cutoffServiceDate, ct);

    public Task<bool> HasCollectionLogBeforeAsync(long cutoffUnix, CancellationToken ct = default) =>
        _context.CollectionLog.AnyAsync(l => l.QueriedAt < cutoffUnix, ct);

    private async Task<int> DeleteInBatchesAsync(string table, string column, long cutoff,
        int batchSize, int maxBatches, TimeSpan? timeBudget, CancellationToken ct)
    {
        // Table and column are fixed identifiers supplied by the callers above, never user input.
        var sql = IsSqlite
            ? $"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE {column} < {{1}} LIMIT {{0}})"
            : $"DELETE TOP ({{0}}) FROM {table} WHERE {column} < {{1}}";

        // Purging runs in the background and may hit cold pages on a small database tier:
        // allow a batch more time than an interactive query, then restore the previous timeout.
        var previousTimeout = _context.Database.GetCommandTimeout();
        _context.Database.SetCommandTimeout(TimeSpan.FromSeconds(60));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            int total = 0;
            for (int batch = 0; batch < maxBatches; batch++)
            {
                var deleted = await _context.Database.ExecuteSqlRawAsync(sql, [batchSize, cutoff], ct);
                total += deleted;
                if (deleted < batchSize) break;
                if (timeBudget.HasValue && stopwatch.Elapsed >= timeBudget.Value) break;
            }
            return total;
        }
        finally
        {
            _context.Database.SetCommandTimeout(previousTimeout);
        }
    }

    public async Task<List<Observation>> GetObservationsAsync(string? stopId,
        int startDate, int endDate, string? route = null,
        int? timeFrom = null, int? timeTo = null, string? feedId = null, string? headsign = null,
        CancellationToken ct = default)
    {
        var allStops = string.IsNullOrEmpty(stopId);
        var filter = new ReportFilter(stopId, startDate, endDate, route, headsign, timeFrom, timeTo, feedId);
        var parms = new List<(string Name, object? Value)>();
        var fromWhere = ReportSql.FromWhere(filter, parms, scopeToFeed: true,
            joinStops: true, joinTrips: true, joinRoutes: true);
        var sql = allStops
            ? $"SELECT {ObsColumns}, s.name AS stop_name {fromWhere}"
            : $"SELECT {ObsColumns} {fromWhere}";
        sql += " ORDER BY o.service_date DESC, o.scheduled_departure DESC";
        sql += IsSqlite ? " LIMIT 300" : " OFFSET 0 ROWS FETCH NEXT 300 ROWS ONLY";
        return await ReadObservationsRawAsync("observations", sql, parms, includeStopName: allStops, ct: ct);
    }

    public async Task<List<Observation>> GetLatestObservationsAsync(int limit = 300, string? feedId = null,
        CancellationToken ct = default)
    {
        var parms = new List<(string Name, object? Value)>();
        var sql = $"SELECT {ObsColumns}, s.name AS stop_name {ObsJoins} WHERE o.delay_source>=1";
        if (!string.IsNullOrEmpty(feedId)) { sql += " AND s.gtfs_id LIKE @feed"; parms.Add(("@feed", $"{feedId}:%")); }
        sql += " ORDER BY o.service_date DESC, o.scheduled_departure DESC";
        sql += IsSqlite ? " LIMIT @lim" : " OFFSET 0 ROWS FETCH NEXT @lim ROWS ONLY";
        parms.Add(("@lim", limit));
        return await ReadObservationsRawAsync("latest observations", sql, parms, includeStopName: true, ct: ct);
    }

    // -----------------------------------------------------------------------
    // Collection log
    // -----------------------------------------------------------------------

    public async Task LogCollectionAsync(string stopGtfsId, string queryType,
        string? serviceDate = null, int departuresFound = 0, int noService = 0, string? error = null)
    {
        _context.CollectionLog.Add(new CollectionLogEntry
        {
            QueriedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            StopGtfsId = stopGtfsId,
            QueryType = queryType,
            ServiceDate = serviceDate,
            DeparturesFound = departuresFound,
            NoService = noService,
            Error = error,
        });
        await _context.SaveChangesAsync();
    }

    public async Task<CollectionLogEntry?> GetLatestCollectionAsync(string stopId, string queryType,
        CancellationToken ct = default) =>
        await _context.CollectionLog
            .Where(l => l.StopGtfsId == stopId && l.QueryType == queryType)
            .OrderByDescending(l => l.QueriedAt)
            .FirstOrDefaultAsync(ct);

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private const string ObsColumns = @"
        o.id, s.gtfs_id AS stop_gtfs_id, t.gtfs_id AS trip_gtfs_id,
        o.service_date, o.scheduled_departure,
        o.departure_delay, o.delay_source,
        CASE o.realtime_state_id
            WHEN 0 THEN 'SCHEDULED'
            WHEN 1 THEN 'UPDATED'
            WHEN 2 THEN 'CANCELED'
            WHEN 3 THEN 'SKIPPED'
            WHEN 4 THEN 'ADDED'
            WHEN 5 THEN 'MODIFIED'
        END AS realtime_state,
        r.short_name AS route_short_name, t.headsign, t.direction_id";

    private const string ObsJoins = @"
        FROM observations o
        JOIN stops s ON o.stop_id=s.id
        JOIN trips t ON o.trip_id=t.id
        JOIN routes r ON t.route_id=r.id";

    private static int? GetNullableInt(Dictionary<string, object?> dict, string key)
    {
        var val = dict.GetValueOrDefault(key);
        return val != null ? Convert.ToInt32(val) : null;
    }

    private async Task<List<Observation>> ReadObservationsRawAsync(
        string operation, string sql, List<(string Name, object? Value)> parms, bool includeStopName,
        CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var conn = _context.Database.GetDbConnection();
        bool wasOpen = conn.State == ConnectionState.Open;
        if (!wasOpen) await conn.OpenAsync(ct);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, val) in parms)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = val ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var result = new List<Observation>();
            while (await reader.ReadAsync(ct))
            {
                var obs = new Observation
                {
                    Id = reader.GetInt64(reader.GetOrdinal("id")),
                    StopGtfsId = reader.GetString(reader.GetOrdinal("stop_gtfs_id")),
                    TripGtfsId = reader.GetString(reader.GetOrdinal("trip_gtfs_id")),
                    ServiceDate = reader.GetInt32(reader.GetOrdinal("service_date")),
                    ScheduledDeparture = reader.GetInt32(reader.GetOrdinal("scheduled_departure")),
                    DepartureDelay = reader.IsDBNull(reader.GetOrdinal("departure_delay")) ? null : reader.GetInt32(reader.GetOrdinal("departure_delay")),
                    DelaySource = reader.GetInt32(reader.GetOrdinal("delay_source")),
                    RealtimeState = reader.IsDBNull(reader.GetOrdinal("realtime_state")) ? null : reader.GetString(reader.GetOrdinal("realtime_state")),
                    RouteShortName = reader.IsDBNull(reader.GetOrdinal("route_short_name")) ? null : reader.GetString(reader.GetOrdinal("route_short_name")),
                    Headsign = reader.IsDBNull(reader.GetOrdinal("headsign")) ? null : reader.GetString(reader.GetOrdinal("headsign")),
                    DirectionId = reader.IsDBNull(reader.GetOrdinal("direction_id")) ? null : reader.GetInt32(reader.GetOrdinal("direction_id")),
                };
                if (includeStopName)
                {
                    int stopNameOrd = reader.GetOrdinal("stop_name");
                    obs.StopName = reader.IsDBNull(stopNameOrd) ? null : reader.GetString(stopNameOrd);
                }
                result.Add(obs);
            }
            _logger.LogInformation("Database report query {Operation} completed in {ElapsedMs} ms with {RowCount} result rows",
                operation, stopwatch.ElapsedMilliseconds, result.Count);
            return result;
        }
        finally
        {
            if (!wasOpen) await conn.CloseAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Faceted filter options
    // -----------------------------------------------------------------------

    /// <summary>
    /// Options for the dashboard's filter dropdowns. Each list is narrowed by the other filters
    /// but not by its own, so the user can still switch to a different value.
    /// </summary>
    public async Task<FacetResult> GetFacetsAsync(string? stopId, string? route, string? headsign,
        int start, int end, int? timeFrom, int? timeTo, string? feedId,
        CancellationToken ct = default)
    {
        var filter = new ReportFilter(stopId, start, end, route, headsign, timeFrom, timeTo, feedId);

        // Stops: probe each stop for one matching observation instead of scanning the date range.
        var stopsParms = new List<(string Name, object? Value)>();
        var stopsFromWhere = ReportSql.FromWhere(filter, stopsParms, scopeToFeed: false, applyStop: false);
        var stopsSql = $"SELECT s.gtfs_id, s.name FROM stops s WHERE EXISTS (SELECT 1 {stopsFromWhere} AND o.stop_id=s.id)";
        if (!string.IsNullOrEmpty(feedId))
        {
            stopsSql += " AND s.gtfs_id LIKE @stop_feed";
            stopsParms.Add(("@stop_feed", ReportSql.FeedPattern(feedId)));
        }
        stopsSql += " ORDER BY s.name";
        // Without route/headsign filters the probe is a pure index seek per stop. The hint keeps
        // that plan for every range; a plan compiled for a short range would otherwise scan the
        // whole date range when reused for a long one. With those filters the probe needs joins,
        // where the hint was measured to pick a much worse plan, so it is left to the optimizer.
        if (string.IsNullOrEmpty(route) && string.IsNullOrEmpty(headsign))
            stopsSql += _reports.RangeScanHint;
        var stops = await _reports.QueryAsync("stop facets", stopsSql, stopsParms,
            r => new FacetStop(r.GetString(0), r.GetString(1)), ct);

        // Routes and headsigns: one scan finds the distinct trips in range; their (route, headsign)
        // pairs then yield both lists. Ranks and match flags are computed by the database so that
        // ordering and comparisons follow its collation exactly as the report queries do.
        var pairParms = new List<(string Name, object? Value)>();
        var tripsFromWhere = ReportSql.FromWhere(filter, pairParms,
            scopeToFeed: await _reports.NeedsFeedScopeAsync(filter, ct), applyRoute: false, applyHeadsign: false);
        var routeMatch = "1";
        if (!string.IsNullOrEmpty(route))
        {
            routeMatch = "CASE WHEN x.short_name=@route_match THEN 1 ELSE 0 END";
            pairParms.Add(("@route_match", route));
        }
        var headsignMatch = "1";
        if (!string.IsNullOrEmpty(headsign))
        {
            headsignMatch = "CASE WHEN x.headsign=@headsign_match THEN 1 ELSE 0 END";
            pairParms.Add(("@headsign_match", headsign));
        }
        var pairsSql = $@"SELECT x.short_name, x.headsign,
                   DENSE_RANK() OVER (ORDER BY x.short_name) AS route_rank,
                   DENSE_RANK() OVER (ORDER BY x.headsign) AS headsign_rank,
                   {routeMatch} AS route_match, {headsignMatch} AS headsign_match
            FROM (SELECT DISTINCT rt.short_name, tr.headsign
                  FROM (SELECT o.trip_id {tripsFromWhere} GROUP BY o.trip_id) AS a
                  JOIN trips tr ON tr.id=a.trip_id
                  JOIN routes rt ON rt.id=tr.route_id) AS x{_reports.RangeScanHint}";
        var pairs = await _reports.QueryAsync("route and headsign facets", pairsSql, pairParms, r => (
            Route: r.IsDBNull(0) ? null : r.GetString(0),
            Headsign: r.IsDBNull(1) ? null : r.GetString(1),
            RouteRank: Convert.ToInt64(r.GetValue(2)),
            HeadsignRank: Convert.ToInt64(r.GetValue(3)),
            RouteMatches: Convert.ToInt32(r.GetValue(4)) == 1,
            HeadsignMatches: Convert.ToInt32(r.GetValue(5)) == 1), ct);

        var routes = pairs.Where(p => p.Route != null && p.HeadsignMatches)
            .GroupBy(p => p.RouteRank).OrderBy(g => g.Key).Select(g => g.First().Route!).ToList();
        var headsigns = pairs.Where(p => p.Headsign != null && p.RouteMatches)
            .GroupBy(p => p.HeadsignRank).OrderBy(g => g.Key).Select(g => g.First().Headsign!).ToList();

        return new FacetResult(stops, routes, headsigns);
    }
}
