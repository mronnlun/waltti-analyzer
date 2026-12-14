namespace WalttiAnalyzer.Core.Services;

/// <summary>
/// Accumulates punctuality statistics from grouped observation counts. Report queries let the
/// database count rows per distinct (delay, delay source, realtime state) and feed those few
/// groups in here, instead of evaluating every classification rule against every stored row.
/// </summary>
internal sealed class DelayStats
{
    /// <summary>Deviations larger than this are treated as GPS errors and kept out of delay statistics.</summary>
    public const int OutlierThreshold = 1800; // 30 minutes

    private const int OnTimeEarlyBoundary = -60;
    private const int OnTimeLateBoundary = 180;
    private const int SlightlyLateBoundary = 480;
    private const int VeryEarlyBoundary = -180;

    private const int DelaySourceScheduled = 0;
    private const int DelaySourcePropagated = 1;
    private const int DelaySourceMeasured = 2;
    private const int StateCanceled = 2;
    private const int StateSkipped = 3;

    /// <summary>Count per clean delay value, offset by <see cref="OutlierThreshold"/>; only kept when the median is needed.</summary>
    private readonly long[]? _cleanDelayCounts;
    private long _sumClean, _sumLate, _lateCount, _sumEarly, _earlyCount;

    public DelayStats(bool trackMedian = false)
    {
        if (trackMedian) _cleanDelayCounts = new long[2 * OutlierThreshold + 1];
    }

    public long Total { get; private set; }
    public long Measured { get; private set; }
    public long Propagated { get; private set; }
    public long StaticOnly { get; private set; }
    public long Canceled { get; private set; }
    public long Skipped { get; private set; }
    public long SuspectGps { get; private set; }
    public long OnTime { get; private set; }
    public long SlightlyLate { get; private set; }
    public long VeryLate { get; private set; }
    public long SlightlyEarly { get; private set; }
    public long VeryEarly { get; private set; }

    /// <summary>Measured, not canceled or skipped, and within the outlier threshold.</summary>
    public long CleanCount { get; private set; }
    public int? MaxLate { get; private set; }
    public int? MaxEarly { get; private set; }

    public double? AverageDelay => CleanCount > 0 ? (double)_sumClean / CleanCount : null;
    public double? AverageLate => _lateCount > 0 ? (double)_sumLate / _lateCount : null;
    public double? AverageEarly => _earlyCount > 0 ? (double)_sumEarly / _earlyCount : null;
    public double OnTimePercent => CleanCount > 0 ? Math.Round((double)OnTime / CleanCount * 100, 1) : 0;

    /// <summary>Adds <paramref name="count"/> observations that share the same delay, source and state.</summary>
    public void Add(int? delay, int delaySource, int? realtimeStateId, long count)
    {
        Total += count;
        switch (delaySource)
        {
            case DelaySourceMeasured: Measured += count; break;
            case DelaySourcePropagated: Propagated += count; break;
            case DelaySourceScheduled: StaticOnly += count; break;
        }
        if (realtimeStateId == StateCanceled) Canceled += count;
        if (realtimeStateId == StateSkipped) Skipped += count;

        // Delay statistics only use departures that were actually measured and actually served.
        if (delaySource != DelaySourceMeasured || delay is not int d) return;
        if (realtimeStateId is StateCanceled or StateSkipped) return;

        if (Math.Abs((long)d) > OutlierThreshold)
        {
            SuspectGps += count;
            return;
        }

        CleanCount += count;
        _sumClean += (long)d * count;
        if (MaxLate is null || d > MaxLate) MaxLate = d;
        if (MaxEarly is null || d < MaxEarly) MaxEarly = d;
        if (_cleanDelayCounts != null) _cleanDelayCounts[d + OutlierThreshold] += count;

        if (d > 0) { _sumLate += (long)d * count; _lateCount += count; }
        else if (d < 0) { _sumEarly += (long)d * count; _earlyCount += count; }

        if (d > OnTimeEarlyBoundary && d < OnTimeLateBoundary) OnTime += count;
        else if (d >= OnTimeLateBoundary && d <= SlightlyLateBoundary) SlightlyLate += count;
        else if (d > SlightlyLateBoundary) VeryLate += count;
        else if (d >= VeryEarlyBoundary) SlightlyEarly += count;
        else VeryEarly += count;
    }

    /// <summary>Median of the clean delays; the mean of the two middle values for an even count.</summary>
    public double? Median()
    {
        if (_cleanDelayCounts == null)
            throw new InvalidOperationException("Median tracking was not enabled for this instance.");
        if (CleanCount == 0) return null;

        long lowerIndex = (CleanCount - 1) / 2, upperIndex = CleanCount / 2;
        int? lower = null;
        long seen = 0;
        for (int i = 0; i < _cleanDelayCounts.Length; i++)
        {
            if (_cleanDelayCounts[i] == 0) continue;
            seen += _cleanDelayCounts[i];
            var value = i - OutlierThreshold;
            if (lower == null && seen > lowerIndex) lower = value;
            if (seen > upperIndex) return (lower!.Value + value) / 2.0;
        }
        return null;
    }
}
