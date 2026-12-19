using System;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Home is a singleton loaded at start-up. Showing it again must refresh numbers that have gone
/// stale (a live run showed "0 lossless" right after a FLAC was downloaded), without stacking
/// refreshes on every page switch.
/// </summary>
public class HomeRefreshOnShowTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void StaleNumbers_AreRefreshed()
        => Assert.True(HomeViewModel.ShouldRefreshOnShow(Now - TimeSpan.FromMinutes(2), Now, refreshing: false));

    [Fact]
    public void RecentNumbers_AreKept()
        => Assert.False(HomeViewModel.ShouldRefreshOnShow(Now - TimeSpan.FromSeconds(5), Now, refreshing: false));

    [Fact]
    public void NeverFinishedRefresh_IsRetried()
        => Assert.True(HomeViewModel.ShouldRefreshOnShow(null, Now, refreshing: false));

    [Fact]
    public void RunningRefresh_IsNotStartedAgain()
    {
        Assert.False(HomeViewModel.ShouldRefreshOnShow(null, Now, refreshing: true));
        Assert.False(HomeViewModel.ShouldRefreshOnShow(Now - TimeSpan.FromMinutes(2), Now, refreshing: true));
    }
}
