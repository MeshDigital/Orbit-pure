using System;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using Xunit;

namespace SLSKDONET.Tests;

public class AppExceptionNoiseFilterTests
{
    private static bool InvokeIsTransientSoulseekError(Exception ex)
    {
        var method = typeof(SLSKDONET.App).GetMethod(
            "IsTransientSoulseekError",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        return (bool)method!.Invoke(null, new object[] { ex })!;
    }

    [Fact]
    public void IsTransientSoulseekError_ReportedPeerReadTimeout_ReturnsTrue()
    {
        var socketEx = new SocketException(10060);
        var ioEx = new IOException(
            "Unable to read data from the transport connection: A connection attempt failed because the connected party did not properly respond after a period of time, or established connection failed because connected host has failed to respond.",
            socketEx);
        var connectionEx = new Exception(
            "Failed to read 4 bytes from 80.170.189.31:59688: Unable to read data from the transport connection.",
            ioEx);
        var aggregate = new AggregateException(connectionEx);

        var result = InvokeIsTransientSoulseekError(aggregate);

        Assert.True(result);
    }

    [Theory]
    [InlineData(SocketError.HostUnreachable, true)]    // the notice right after the PC woke up, 2026-12-31
    [InlineData(SocketError.NetworkUnreachable, true)]
    [InlineData(SocketError.NoBufferSpaceAvailable, false)] // too many connections: the user can do something about it
    public void AConnectionThatNobodyWaitsForAnyMore_IsNoErrorToShow(SocketError error, bool noise) =>
        Assert.Equal(noise, InvokeIsTransientSoulseekError(new AggregateException("not observed", new SocketException((int)error))));

    [Fact]
    public void IsTransientSoulseekError_UnrelatedLogicError_ReturnsFalse()
    {
        var ex = new InvalidOperationException("The collection was modified unexpectedly.");

        var result = InvokeIsTransientSoulseekError(ex);

        Assert.False(result);
    }
}
