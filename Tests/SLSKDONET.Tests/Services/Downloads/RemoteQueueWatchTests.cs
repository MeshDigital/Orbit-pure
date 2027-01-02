using System;
using SLSKDONET.Services.Downloads;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

public class RemoteQueueWatchTests
{
    private static readonly DateTime Start = new(2026, 12, 21, 20, 0, 0, DateTimeKind.Utc);

    private static RemoteQueueWatch Joined(int maxMinutes = 60)
    {
        var watch = new RemoteQueueWatch(TimeSpan.FromMinutes(maxMinutes));
        watch.Join(Start);
        return watch;
    }

    [Fact]
    public void AsksForThePlace_After15Seconds_ThenEvery2Minutes()
    {
        var watch = Joined();

        Assert.False(watch.TryStartAsking(Start.AddSeconds(14)));
        Assert.True(watch.TryStartAsking(Start.AddSeconds(15)));
        Assert.False(watch.TryStartAsking(Start.AddSeconds(16)));
        Assert.True(watch.TryStartAsking(Start.AddSeconds(135)));
    }

    [Fact]
    public void Stays_WhenThePlaceDoesNotMove()
    {
        // Used to be dropped after 120 s without a place, or 5 minutes at the same one.
        var watch = Joined();
        for (var minute = 1; minute < 60; minute++)
        {
            watch.RecordPlace(592, Start.AddMinutes(minute));
            Assert.Null(watch.ReasonToLeave(Start.AddMinutes(minute)));
        }
    }

    [Fact]
    public void Leaves_AfterTheLongestWait()
    {
        var watch = Joined();
        watch.RecordPlace(2, Start.AddMinutes(60));

        Assert.Null(watch.ReasonToLeave(Start.AddMinutes(60)));
        Assert.Contains("60 minutes", watch.ReasonToLeave(Start.AddMinutes(61)));
    }

    [Fact]
    public void Leaves_After15MinutesOfSilence()
    {
        var watch = Joined();
        watch.RecordPlace(9, Start.AddMinutes(10));

        Assert.Null(watch.ReasonToLeave(Start.AddMinutes(25)));
        Assert.Contains("15 minutes", watch.ReasonToLeave(Start.AddMinutes(26)));
    }

    [Fact]
    public void Leaves_WhenThePeerIsOffline()
    {
        var watch = Joined();
        watch.RecordOffline();

        Assert.Contains("offline", watch.ReasonToLeave(Start.AddSeconds(20)));
    }

    [Fact]
    public void DoesNothing_BeforeThePeerQueuedUs()
    {
        var watch = new RemoteQueueWatch(TimeSpan.FromMinutes(60));

        Assert.False(watch.TryStartAsking(Start));
        Assert.Null(watch.ReasonToLeave(Start.AddDays(1)));
    }

    [Fact]
    public void ReportsOnlyNewPlaces()
    {
        var watch = Joined();

        Assert.True(watch.RecordPlace(5, Start));
        Assert.False(watch.RecordPlace(5, Start));
        Assert.False(watch.RecordPlace(0, Start)); // some clients answer 0 for "not known"
        Assert.Equal(5, watch.Place);
    }
}
