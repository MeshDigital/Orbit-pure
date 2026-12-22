using System;
using SLSKDONET.Models;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services.Search;

/// <summary>Plan S7: a name Soulseek seems to block is explained, not searched again and again.</summary>
public class BlockedNameMonitorTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Three silent titles by Grafix, each with another artist's answered search a minute later.</summary>
    private static BlockedNameMonitor ThreeSilentTitles()
    {
        var monitor = new BlockedNameMonitor();
        var at = Now;
        foreach (var title in new[] { "We're On Fire", "Pictures", "Pretty Lights" })
        {
            monitor.Record("Grafix", title, anyoneAnswered: false, at);
            monitor.Record("Sub Focus", "Solar System", anyoneAnswered: true, at.AddMinutes(1));
            at = at.AddMinutes(2);
        }
        return monitor;
    }

    [Fact]
    public void ThreeSilentTitles_WhileOthersAreAnswered_AskForTheNameAlone_NotABlockYet()
    {
        var monitor = ThreeSilentTitles();

        Assert.True(monitor.NameCheckDue("Grafix"));
        Assert.Null(monitor.SuspectedUntil("Grafix", Now.AddMinutes(10)));
    }

    [Fact]
    public void TheNameAlone_Silent_TooSeemsBlocked_ForAWeek()
    {
        var monitor = ThreeSilentTitles();
        monitor.RecordNameCheck("grafix", anyoneAnswered: false, Now.AddMinutes(10));

        Assert.False(monitor.NameCheckDue("Grafix"));
        Assert.Equal(Now.AddMinutes(10) + BlockedNameMonitor.SuspicionLasts, monitor.SuspectedUntil("GRAFIX ", Now.AddMinutes(11)));
        Assert.Null(monitor.SuspectedUntil("Grafix", Now.AddMinutes(10) + BlockedNameMonitor.SuspicionLasts));
    }

    [Fact]
    public void TheNameAlone_Answered_MeansRare_AndIsNotAskedAgainSoon()
    {
        var monitor = ThreeSilentTitles();
        monitor.RecordNameCheck("Grafix", anyoneAnswered: true, Now.AddMinutes(10));

        Assert.Null(monitor.SuspectedUntil("Grafix", Now.AddMinutes(11)));
        monitor.Record("Grafix", "A fourth title", anyoneAnswered: false, Now.AddMinutes(12));
        monitor.Record("Sub Focus", "Rock It", anyoneAnswered: true, Now.AddMinutes(13));
        Assert.False(monitor.NameCheckDue("Grafix"));
    }

    [Fact]
    public void SilenceEverywhere_IsAnOutage_NotABlockedName()
    {
        var monitor = new BlockedNameMonitor();
        foreach (var title in new[] { "A", "B", "C", "D" })
            monitor.Record("Grafix", title, anyoneAnswered: false, Now);
        monitor.Record("Sub Focus", "Solar System", anyoneAnswered: false, Now);

        Assert.False(monitor.NameCheckDue("Grafix"));
    }

    [Fact]
    public void OneTitleSilentThreeTimes_IsOneRareTrack_NotABlockedName()
    {
        var monitor = new BlockedNameMonitor();
        for (var i = 0; i < 3; i++)
        {
            monitor.Record("Grafix", "We're On Fire", anyoneAnswered: false, Now.AddMinutes(i));
            monitor.Record("Sub Focus", "Solar System", anyoneAnswered: true, Now.AddMinutes(i));
        }

        Assert.False(monitor.NameCheckDue("Grafix"));
    }

    [Fact]
    public void AControlSearchHoursLater_DoesNotCount()
    {
        var monitor = new BlockedNameMonitor();
        foreach (var title in new[] { "A", "B", "C" })
            monitor.Record("Grafix", title, anyoneAnswered: false, Now);
        monitor.Record("Sub Focus", "Solar System", anyoneAnswered: true, Now.AddHours(2));

        Assert.False(monitor.NameCheckDue("Grafix"));
    }

    [Fact]
    public void AnyReplyForTheArtist_ClearsTheSuspicion()
    {
        var monitor = ThreeSilentTitles();
        monitor.RecordNameCheck("Grafix", anyoneAnswered: false, Now.AddMinutes(10));

        monitor.Record("Grafix", "Pictures", anyoneAnswered: true, Now.AddMinutes(20));

        Assert.Null(monitor.SuspectedUntil("Grafix", Now.AddMinutes(21)));
        Assert.False(monitor.NameCheckDue("Grafix"));
    }

    [Fact]
    public void ASkippedSearch_SaysTheNameSeemsBlocked()
    {
        var log = new SearchAttemptLog { SeemsBlocked = true };

        Assert.Equal(DownloadFailureReason.SeemsBlocked, log.ToFailureReason());
        Assert.Contains("seems to block", DownloadFailureReason.SeemsBlocked.ToDisplayMessage());
    }
}
