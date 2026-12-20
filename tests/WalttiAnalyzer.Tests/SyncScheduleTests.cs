using WalttiAnalyzer.Core.Services;
using Xunit;

namespace WalttiAnalyzer.Tests;

public class SyncScheduleTests
{
    // Helsinki is UTC+2 in December (EET) and UTC+3 in July (EEST).
    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static bool ShouldDiscover(DateTimeOffset lastDiscovery, DateTimeOffset now) =>
        SyncSchedule.ShouldDiscover(lastDiscovery.ToUnixTimeSeconds(), now);

    [Fact]
    public void DiscoveryIsDueWhenItHasNeverRun() =>
        Assert.True(SyncSchedule.ShouldDiscover(null, Utc(2026, 12, 19, 10, 0)));

    [Theory]
    [InlineData(12)]   // winter time
    [InlineData(7)]    // summer time
    public void DiscoveryIsNotDueOnTheNextSyncCycle(int month) =>
        Assert.False(ShouldDiscover(Utc(2026, month, 19, 10, 0), Utc(2026, month, 19, 10, 3)));

    [Fact]
    public void DiscoveryIsNotDueJustBeforeTheInterval() =>
        Assert.False(ShouldDiscover(Utc(2026, 12, 19, 10, 0), Utc(2026, 12, 19, 10, 49)));

    [Fact]
    public void DiscoveryIsDueWhenTheIntervalHasPassed() =>
        Assert.True(ShouldDiscover(Utc(2026, 12, 19, 10, 0), Utc(2026, 12, 19, 10, 50)));

    [Fact]
    public void DiscoveryIsDueOnTheFirstCycleOfANewHelsinkiDay() =>
        // 23:58 and 00:01 Helsinki time: three minutes apart, but a new service day.
        Assert.True(ShouldDiscover(Utc(2026, 12, 19, 21, 58), Utc(2026, 12, 19, 22, 1)));

    [Fact]
    public void ANewUtcDayWithinTheSameHelsinkiDayDoesNotMakeDiscoveryDue() =>
        // 01:30 and 02:10 Helsinki time: the UTC date changes in between, the Helsinki date does not.
        Assert.False(ShouldDiscover(Utc(2026, 12, 19, 23, 30), Utc(2026, 12, 20, 0, 10)));
}
