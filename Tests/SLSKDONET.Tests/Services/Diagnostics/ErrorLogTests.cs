using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using SLSKDONET.Services.Diagnostics;
using Xunit;

namespace SLSKDONET.Tests.Services.Diagnostics;

public sealed class ErrorLogTests
{
    private DateTime _now = new(2026, 12, 31, 0, 35, 37);
    private readonly ErrorLog _log;

    public ErrorLogTests() => _log = new ErrorLog { Now = () => _now };

    private static AggregateException Thrown(Exception error)
    {
        try { throw error; }
        catch (Exception thrown) { return new AggregateException("A Task's exception(s) were not observed", new InvalidOperationException("wrapper", thrown)); }
    }

    [Fact]
    public void AnError_ShowsItsRealCause_InPlainWords()
    {
        Assert.True(_log.Add(Thrown(new SocketException((int)SocketError.NoBufferSpaceAvailable)), "Unobserved Task Exception", out var item));
        Assert.Equal("Too many network connections at once", item.Title);
        Assert.DoesNotContain("not observed", item.Message);
        Assert.Contains("not observed", item.Details); // the whole trace stays there
        Assert.Equal((1, 1), (_log.Count, _log.Unseen));
    }

    [Fact]
    public void TheSameErrorAgain_IsCounted_AndOnlyAnnouncedAfterAWhile()
    {
        // The same place with another file name is the same problem.
        _log.Add(Thrown(new IOException("The process cannot access the file 'a.flac'")), "s", out _);
        _log.Add(Thrown(new InvalidCastException("other")), "s", out _);
        _now += TimeSpan.FromSeconds(20);
        Assert.False(_log.Add(Thrown(new IOException("The process cannot access the file 'b.flac'")), "s", out var again));
        Assert.Equal((2, _now, 2, 2), (again.Count, again.LastSeen, _log.Count, _log.Unseen));
        Assert.Same(again, _log.Errors[0]); // the newest is on top

        _log.MarkSeen();
        _now += ErrorLog.QuietTime;
        Assert.True(_log.Add(Thrown(new IOException("The process cannot access the file 'c.flac'")), "s", out _));
        Assert.Equal(1, _log.Unseen);
    }

    [Fact]
    public void TheList_DoesNotGrowForever_AndCanBeCleared()
    {
        for (int i = 0; i < 150; i++) _log.Add(new InvalidOperationException($"no trace {i}"), "s", out _);
        Assert.Equal(100, _log.Count);
        Assert.Equal("no trace 149", _log.Errors.First().Message);
        _log.Clear();
        Assert.Equal((0, 0), (_log.Count, _log.Unseen));
        Assert.True(_log.Add(null, "s", out var unknown));
        Assert.Equal("Unknown error", unknown.Message);
    }
}
