using System.Data.Common;
using Microsoft.Extensions.Logging;
using WalttiAnalyzer.Core.Data;

namespace WalttiAnalyzer.Core.Services;

public class AnalyzerService
{
    private readonly ReportDb _db;

    public const int OutlierThreshold = DelayStats.OutlierThreshold;

    /// <summary>
    /// One row per distinct (delay, delay source, realtime state) with its row count. Grouping on
    /// these raw columns keeps the per-row work in the database to a plain COUNT; the
    /// classification into on-time/late/early then runs over the few resulting groups.
    /// </summary>
    private const string HistogramColumns = "o.departure_delay, o.delay_source, o.realtime_state_id";

    public AnalyzerService(WalttiDbContext context, ILogger<AnalyzerService> logger)
    {
        _db = new ReportDb(context, logger);
    }

    public static int? ParseTime(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var parts = value.Split(':');
        if (parts.Length != 2) return null;
        if (!int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m)) return null;
        return h * 3600 + m * 60;
    }

    /// <summary>Converts "2026-04-02" to 20260402. Returns null if the format is invalid.</summary>
    public static int? TryParseDateToInt(string? date)
    {
        if (string.IsNullOrEmpty(date)) return null;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var d)) return null;
        return d.Year * 10000 + d.Month * 100 + d.Day;
    }

    public static string FormatDelay(int? seconds)
    {
        if (seconds == null) return "N/A";
        if (seconds == 0) return "+0s";
        var sign = seconds >= 0 ? "+" : "-";
        var total = Math.Abs(seconds.Value);
        var minutes = total / 60;
        var secs = total % 60;
        return minutes > 0 ? $"{sign}{minutes}m {secs:D2}s" : $"{sign}{secs}s";
    }

    public async Task<Dictionary<string, object?>> GetSummaryAsync(string? stopId,
        string startDate, string endDate, string? route = null,
        int? timeFrom = null, int? timeTo = null, string? feedId = null, string? headsign = null,
        CancellationToken ct = default)
    {
        var startParsed = TryParseDateToInt(startDate);
        var endParsed = TryParseDateToInt(endDate);
        if (!startParsed.HasValue || !endParsed.HasValue)
            return new Dictionary<string, object?> { ["total_departures"] = 0, ["message"] = "Invalid date format" };

        var filter = new ReportFilter(stopId, startParsed.Value, endParsed.Value, route, headsign, timeFrom, timeTo, feedId);
        var parms = new List<(string Name, object? Value)>();
        var fromWhere = ReportSql.FromWhere(filter, parms, await _db.NeedsFeedScopeAsync(filter, ct));

        var stats = new DelayStats(trackMedian: true);
        var sql = $"SELECT {HistogramColumns}, COUNT(*) AS n {fromWhere} GROUP BY {HistogramColumns}{_db.RangeScanHint}";
        foreach (var group in await _db.QueryAsync("summary", sql, parms, r => ReadGroup(r, 0), ct))
            stats.Add(group.Delay, group.DelaySource, group.StateId, group.Count);

        if (stats.Total == 0)
            return new Dictionary<string, object?>
            {
                ["period"] = new { start = startDate, end = endDate },
                ["total_departures"] = 0,
                ["message"] = "No observations found"
            };

        var daysSql = $"SELECT COUNT(*) FROM (SELECT o.service_date AS service_date {fromWhere} GROUP BY o.service_date) AS days{_db.RangeScanHint}";
        var serviceDays = (await _db.QueryAsync("summary service days", daysSql, parms, r => Int(r, 0), ct)).Single();

        return new Dictionary<string, object?>
        {
            ["period"] = new { start = startDate, end = endDate },
            ["service_days"] = serviceDays,
            ["total_departures"] = (int)stats.Total,
            ["measured"] = (int)stats.Measured,
            ["measured_pct"] = Math.Round((double)stats.Measured / stats.Total * 100, 1),
            ["propagated"] = (int)stats.Propagated,
            ["canceled"] = (int)stats.Canceled,
            ["skipped"] = (int)stats.Skipped,
            ["static_only"] = (int)stats.StaticOnly,
            ["on_time"] = (int)stats.OnTime,
            ["on_time_pct"] = stats.OnTimePercent,
            ["slightly_late"] = (int)stats.SlightlyLate,
            ["very_late"] = (int)stats.VeryLate,
            ["slightly_early"] = (int)stats.SlightlyEarly,
            ["very_early"] = (int)stats.VeryEarly,
            ["suspect_gps"] = (int)stats.SuspectGps,
            ["avg_late_seconds"] = Math.Round(stats.AverageLate ?? 0, 1),
            ["avg_early_seconds"] = Math.Round(stats.AverageEarly ?? 0, 1),
            ["median_delay_seconds"] = Math.Round(stats.Median() ?? 0, 1),
            ["max_late_seconds"] = stats.MaxLate ?? 0,
            ["max_early_seconds"] = stats.MaxEarly ?? 0,
        };
    }

    public async Task<List<Dictionary<string, object?>>> GetRouteBreakdownAsync(string? stopId,
        string startDate, string endDate, string? route = null,
        int? timeFrom = null, int? timeTo = null, string? feedId = null, string? headsign = null,
        CancellationToken ct = default)
    {
        var startParsed = TryParseDateToInt(startDate);
        var endParsed = TryParseDateToInt(endDate);
        if (!startParsed.HasValue || !endParsed.HasValue) return [];

        var filter = new ReportFilter(stopId, startParsed.Value, endParsed.Value, route, headsign, timeFrom, timeTo, feedId);
        var parms = new List<(string Name, object? Value)>();
        var fromWhere = ReportSql.FromWhere(filter, parms, await _db.NeedsFeedScopeAsync(filter, ct), joinTrips: true);

        // Count per numeric route id first; the route names (and their sort order, taken from the
        // database collation as a rank) are attached afterwards to the few resulting groups.
        var sql = $@"SELECT names.name_rank, names.short_name, h.departure_delay, h.delay_source, h.realtime_state_id, h.n
            FROM (SELECT t.route_id, {HistogramColumns}, COUNT(*) AS n {fromWhere}
                  GROUP BY t.route_id, {HistogramColumns}) AS h
            JOIN (SELECT id, short_name, DENSE_RANK() OVER (ORDER BY short_name) AS name_rank FROM routes) AS names
              ON names.id = h.route_id{_db.RangeScanHint}";

        var byRoute = new SortedDictionary<long, (string Route, DelayStats Stats)>();
        var rows = await _db.QueryAsync("route breakdown", sql, parms,
            r => (Rank: Convert.ToInt64(r.GetValue(0)), Name: r.IsDBNull(1) ? "" : r.GetString(1), Group: ReadGroup(r, 2)), ct);
        foreach (var (rank, name, group) in rows)
        {
            if (!byRoute.TryGetValue(rank, out var entry))
                byRoute[rank] = entry = (name, new DelayStats());
            entry.Stats.Add(group.Delay, group.DelaySource, group.StateId, group.Count);
        }

        return byRoute.Values.Select(entry => new Dictionary<string, object?>
        {
            ["route"] = entry.Route,
            ["departures"] = (int)entry.Stats.Total,
            ["measured"] = (int)entry.Stats.Measured,
            ["on_time_pct"] = entry.Stats.OnTimePercent,
            ["avg_late_seconds"] = Math.Round(entry.Stats.AverageLate ?? 0, 1),
            ["avg_early_seconds"] = Math.Round(entry.Stats.AverageEarly ?? 0, 1),
            ["max_late_seconds"] = entry.Stats.MaxLate ?? 0,
            ["max_early_seconds"] = entry.Stats.MaxEarly ?? 0,
            ["suspect_gps"] = (int)entry.Stats.SuspectGps,
        }).ToList();
    }

    public async Task<List<Dictionary<string, object?>>> GetDelayByHourAsync(string? stopId,
        string startDate, string endDate, string? route = null,
        int? timeFrom = null, int? timeTo = null, string? feedId = null, string? headsign = null,
        CancellationToken ct = default)
    {
        var startParsed = TryParseDateToInt(startDate);
        var endParsed = TryParseDateToInt(endDate);
        if (!startParsed.HasValue || !endParsed.HasValue) return [];

        var filter = new ReportFilter(stopId, startParsed.Value, endParsed.Value, route, headsign, timeFrom, timeTo, feedId);
        var parms = new List<(string Name, object? Value)>();
        var fromWhere = ReportSql.FromWhere(filter, parms, await _db.NeedsFeedScopeAsync(filter, ct));

        var sql = $@"SELECT (o.scheduled_departure / 3600) AS hour, {HistogramColumns}, COUNT(*) AS n {fromWhere}
            GROUP BY (o.scheduled_departure / 3600), {HistogramColumns}{_db.RangeScanHint}";

        var byHour = new SortedDictionary<int, DelayStats>();
        foreach (var (hour, group) in await _db.QueryAsync("delay by hour", sql, parms,
                     r => (Hour: Int(r, 0), Group: ReadGroup(r, 1)), ct))
        {
            if (!byHour.TryGetValue(hour, out var stats))
                byHour[hour] = stats = new DelayStats();
            stats.Add(group.Delay, group.DelaySource, group.StateId, group.Count);
        }

        return byHour.Select(entry => new Dictionary<string, object?>
        {
            ["hour"] = entry.Key,
            ["departures"] = (int)entry.Value.Total,
            ["measured"] = (int)entry.Value.Measured,
            ["avg_late_seconds"] = Math.Round(entry.Value.AverageLate ?? 0, 1),
            ["avg_early_seconds"] = Math.Round(entry.Value.AverageEarly ?? 0, 1),
            ["avg_delay_seconds"] = Math.Round(entry.Value.AverageDelay ?? 0, 1),
        }).ToList();
    }

    /// <summary>Reads (departure_delay, delay_source, realtime_state_id, count) starting at <paramref name="ordinal"/>.</summary>
    private static (int? Delay, int DelaySource, int? StateId, long Count) ReadGroup(DbDataReader reader, int ordinal) =>
        (NullableInt(reader, ordinal), Int(reader, ordinal + 1), NullableInt(reader, ordinal + 2),
            Convert.ToInt64(reader.GetValue(ordinal + 3)));

    private static int Int(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal));

    private static int? NullableInt(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal));
}
