using System;
using System.Collections.Generic;
using SLSKDONET.Models;
using SLSKDONET.Services.Models;
using Xunit;

namespace SLSKDONET.Tests.Services.Search;

/// <summary>Plan S6: a failed source is replaced by the next one from the same search, without searching again.</summary>
public class AlternativeSourcesTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private static DownloadContext WithSources(DateTime foundAt, params string[] peers)
    {
        var ctx = new DownloadContext(new PlaylistTrack { Artist = "Artist", Title = "Title" });
        foreach (var peer in peers) ctx.Alternatives.Add(new Track { Username = peer, Filename = $"{peer}.flac" });
        ctx.AlternativesFoundAt = foundAt;
        return ctx;
    }

    [Fact]
    public void TheNextSource_IsTakenInOrder()
    {
        var ctx = WithSources(Now.AddMinutes(-5), "a", "b");

        Assert.Equal("a", ctx.TakeAlternative(Now)!.Username);
        Assert.Equal("b", ctx.TakeAlternative(Now)!.Username);
        Assert.Null(ctx.TakeAlternative(Now));
    }

    [Fact]
    public void APeerThatFailedThisTrack_IsSkipped()
    {
        var ctx = WithSources(Now.AddMinutes(-5), "a", "b");
        ctx.BlacklistUser("a");

        Assert.Equal("b", ctx.TakeAlternative(Now)!.Username);
    }

    [Fact]
    public void SourcesOlderThanAnHour_AreSearchedForAgain()
    {
        var ctx = WithSources(Now.AddMinutes(-61), "a");

        Assert.Null(ctx.TakeAlternative(Now));
        Assert.Empty(ctx.Alternatives);
    }

    [Fact]
    public void NoSearch_NoSources()
        => Assert.Null(new DownloadContext(new PlaylistTrack()).TakeAlternative(Now));
}
