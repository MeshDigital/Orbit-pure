using System;
using SLSKDONET.Models;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

public class SearchSilenceWatchTests
{
    private DateTime _now = new(2026, 12, 30, 16, 0, 0, DateTimeKind.Utc);
    private readonly SearchSilenceWatch _watch;

    public SearchSilenceWatchTests() => _watch = new SearchSilenceWatch(() => _now);

    private void Silent(int times)
    {
        for (var i = 0; i < times; i++) _watch.Searched($"rare {i}", 0);
    }

    [Fact]
    public void FiveSilentSearches_AskForTheKnownSearch_NotForAnAlarm()
    {
        _watch.Searched("known", 12);
        Silent(4);
        Assert.Null(_watch.CheckAt);

        Silent(1);

        Assert.Equal(("known", _now, ThrottleStatus.None), (_watch.KnownSearch, _watch.CheckAt, _watch.Status));
    }

    [Fact]
    public void AnAnsweredCheck_MeansTheSilentOnesWereRare()
    {
        _watch.Searched("known", 12);
        Silent(5);

        Assert.False(_watch.Checked(true));

        Assert.Equal((ThrottleStatus.None, (DateTime?)null), (_watch.Status, _watch.CheckAt));
        Silent(4);
        Assert.Null(_watch.CheckAt); // counting starts again
    }

    [Fact]
    public void ASilentCheck_HoldsSearches_AndTestsAgain_UntilOneIsAnswered()
    {
        _watch.Searched("known", 12);
        Silent(5);

        Assert.True(_watch.Checked(false));
        Assert.True(_watch.HoldsSearches);
        Assert.Equal(_now.AddMinutes(5), _watch.CheckAt);

        _now = _now.AddMinutes(5);
        Assert.False(_watch.Checked(false)); // nothing new to say
        Assert.Equal(_now.AddMinutes(5), _watch.CheckAt);

        Assert.True(_watch.Checked(true));
        Assert.False(_watch.HoldsSearches);
        Assert.Null(_watch.CheckAt);
    }

    [Fact]
    public void ACheckThatCouldNotBeSent_SaysNothing()
    {
        _watch.Searched("known", 12);
        Silent(5);

        Assert.False(_watch.Checked(null));

        Assert.Equal((ThrottleStatus.None, _now.AddMinutes(1)), (_watch.Status, _watch.CheckAt));
    }

    [Fact]
    public void WithNothingToTestWith_ItOnlySuspects_AndNeverHoldsSearches()
    {
        _watch.Searched("one peer", 1); // may have gone offline since: no fair test
        Silent(9);
        Assert.Equal(ThrottleStatus.None, _watch.Status);

        Silent(1);
        Assert.Equal(ThrottleStatus.Suspected, _watch.Status);
        Assert.False(_watch.HoldsSearches);

        Assert.True(_watch.Searched("found", 1));
        Assert.Equal(ThrottleStatus.None, _watch.Status);
    }

    [Fact]
    public void AnAnnouncedBan_LastsUntilItsEnd_EvenIfALateReplyComesIn()
    {
        var end = _now.AddMinutes(30);
        Assert.True(_watch.Banned(end));
        _watch.Searched("sent just before", 8);
        Assert.True(_watch.HoldsSearches);
        Assert.Equal(end, _watch.CheckAt);
        Assert.False(_watch.BanEndedWithoutTest());

        _now = end;
        Assert.True(_watch.BanEndedWithoutTest());
        Assert.False(_watch.HoldsSearches);
    }

    [Theory]
    [InlineData("You have been banned for 30 minutes", true)]
    [InlineData("Temporary ban", true)]
    [InlineData("Welcome to the urban music room", false)] // used to stop all searches for 30 minutes
    public void OnlyAWordAboutABan_IsABan(string message, bool expected) =>
        Assert.Equal(expected, SoulseekAdapter.IsBanMessage(message));
}
