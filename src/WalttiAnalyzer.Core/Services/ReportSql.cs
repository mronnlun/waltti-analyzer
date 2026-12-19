using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WalttiAnalyzer.Core.Data;

namespace WalttiAnalyzer.Core.Services;

/// <summary>The filter shared by every report query (dashboard statistics, departures, facets).</summary>
internal sealed record ReportFilter(
    string? StopId, int Start, int End, string? Route, string? Headsign,
    int? TimeFrom, int? TimeTo, string? FeedId);

/// <summary>Builds the shared FROM/WHERE part of report queries over the observations table.</summary>
internal static class ReportSql
{
    private static readonly TimeZoneInfo HelsinkiTz =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");

    /// <summary>
    /// Returns "FROM observations o [joins] WHERE ..." and appends the parameters it uses.
    /// Tables are joined only when a filter (or the caller) needs them, because every join
    /// is paid once per observation row in the date range.
    /// </summary>
    /// <param name="scopeToFeed">Restrict to stops of <see cref="ReportFilter.FeedId"/> when no stop is selected.</param>
    public static string FromWhere(ReportFilter filter, List<(string Name, object? Value)> parms,
        bool scopeToFeed, bool joinStops = false, bool joinTrips = false, bool joinRoutes = false,
        bool applyStop = true, bool applyRoute = true, bool applyHeadsign = true)
    {
        var stopId = applyStop ? filter.StopId : null;
        var route = applyRoute ? filter.Route : null;
        var headsign = applyHeadsign ? filter.Headsign : null;
        var feedScoped = string.IsNullOrEmpty(stopId) && scopeToFeed && !string.IsNullOrEmpty(filter.FeedId);

        var needRoutes = joinRoutes || !string.IsNullOrEmpty(route);
        var needTrips = joinTrips || needRoutes || !string.IsNullOrEmpty(headsign);
        var needStops = joinStops || feedScoped || !string.IsNullOrEmpty(stopId);

        var sql = "FROM observations o";
        if (needStops) sql += " JOIN stops s ON o.stop_id=s.id";
        if (needTrips) sql += " JOIN trips t ON o.trip_id=t.id";
        if (needRoutes) sql += " JOIN routes r ON t.route_id=r.id";

        sql += " WHERE o.service_date>=@start AND o.service_date<=@end";
        parms.Add(("@start", filter.Start));
        parms.Add(("@end", filter.End));

        if (!string.IsNullOrEmpty(stopId)) { sql += " AND s.gtfs_id=@sid"; parms.Add(("@sid", stopId)); }
        else if (feedScoped) { sql += " AND s.gtfs_id LIKE @feed"; parms.Add(("@feed", FeedPattern(filter.FeedId!))); }

        if (!string.IsNullOrEmpty(route)) { sql += " AND r.short_name=@route"; parms.Add(("@route", route)); }
        if (!string.IsNullOrEmpty(headsign)) { sql += " AND t.headsign=@headsign"; parms.Add(("@headsign", headsign)); }
        if (filter.TimeFrom.HasValue) { sql += " AND o.scheduled_departure>=@tf"; parms.Add(("@tf", filter.TimeFrom.Value)); }
        if (filter.TimeTo.HasValue) { sql += " AND o.scheduled_departure<=@tt"; parms.Add(("@tt", filter.TimeTo.Value)); }

        // Only departures that have already happened: today's future rows are still predictions.
        var helsinkiNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, HelsinkiTz);
        sql += " AND (o.service_date < @today OR o.scheduled_departure <= @now_secs)";
        parms.Add(("@today", int.Parse(helsinkiNow.ToString("yyyyMMdd"))));
        parms.Add(("@now_secs", (int)helsinkiNow.TimeOfDay.TotalSeconds));

        return sql;
    }

    public static string FeedPattern(string feedId) => $"{feedId}:%";
}

/// <summary>Runs raw report queries on the context's connection and logs their duration.</summary>
internal sealed class ReportDb
{
    private readonly WalttiDbContext _context;
    private readonly ILogger _logger;

    public ReportDb(WalttiDbContext context, ILogger logger)
    {
        _context = context;
        _logger = logger;
    }

    public bool IsSqlite => _context.Database.ProviderName?.Contains("Sqlite") ?? false;

    /// <summary>
    /// Appended to date-range scans on SQL Server. Without it the plan compiled for the first
    /// request (usually the dashboard's two-day default) is reused for month-long ranges, where
    /// it is several times slower. Optimizing for an unknown range yields one plan that suits
    /// both, without paying for a recompile on every request.
    /// </summary>
    public string RangeScanHint => IsSqlite ? "" : " OPTION (OPTIMIZE FOR UNKNOWN)";

    /// <summary>
    /// True when the "all stops" view must be restricted to the feed with a join. Normally every
    /// stored stop belongs to the configured feed, so the join would only add cost per row.
    /// </summary>
    public async Task<bool> NeedsFeedScopeAsync(ReportFilter filter, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(filter.StopId) || string.IsNullOrEmpty(filter.FeedId)) return false;
        var pattern = ReportSql.FeedPattern(filter.FeedId);
        return await _context.Stops.AnyAsync(s => !EF.Functions.Like(s.GtfsId, pattern), ct);
    }

    public async Task<List<T>> QueryAsync<T>(string operation, string sql,
        List<(string Name, object? Value)> parms, Func<DbDataReader, T> mapper,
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
            var result = new List<T>();
            while (await reader.ReadAsync(ct)) result.Add(mapper(reader));
            _logger.LogInformation("Database report query {Operation} completed in {ElapsedMs} ms with {RowCount} result rows",
                operation, stopwatch.ElapsedMilliseconds, result.Count);
            return result;
        }
        finally
        {
            if (!wasOpen) await conn.CloseAsync();
        }
    }
}
