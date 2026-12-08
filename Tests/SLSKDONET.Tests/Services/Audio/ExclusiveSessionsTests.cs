using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Services.Audio.Separation;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>Using a disposed or busy ONNX session crashes the process natively, so it must never happen.</summary>
public class ExclusiveSessionsTests
{
    private sealed class FakeSession : IDisposable
    {
        private int _users;
        public bool OnGpu { get; init; }
        public bool Disposed { get; private set; }

        public string Use()
        {
            if (Disposed) throw new InvalidOperationException("used after dispose");
            if (Interlocked.Increment(ref _users) != 1) throw new InvalidOperationException("used by two threads");
            Thread.Sleep(5);
            Interlocked.Decrement(ref _users);
            if (Disposed) throw new InvalidOperationException("disposed while in use");
            return OnGpu ? throw new OutOfMemoryException("GPU") : "cpu";
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task GpuFails_WhileOtherTracksWait_AllFinishOnTheCpu()
    {
        var created = new List<FakeSession>();
        var fallbacks = 0;
        using var sessions = new ExclusiveSessions<FakeSession>(
            (_, allowGpu) =>
            {
                var s = new FakeSession { OnGpu = allowGpu };
                created.Add(s);
                return (s, allowGpu);
            },
            ex => ex is OutOfMemoryException,
            (_, _) => fallbacks++);

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => sessions.Run("model.onnx", s => s.Use(), CancellationToken.None))));

        Assert.All(results, r => Assert.Equal("cpu", r));
        Assert.Equal(1, fallbacks);
        Assert.Equal(new[] { (true, true), (false, false) }, created.Select(s => (s.OnGpu, s.Disposed)));
    }

    [Fact]
    public void OtherErrors_AreNotRetriedOnTheCpu()
    {
        using var sessions = new ExclusiveSessions<FakeSession>((_, gpu) => (new FakeSession { OnGpu = gpu }, gpu), _ => false, (_, _) => { });
        Assert.Throws<OutOfMemoryException>(() => sessions.Run("model.onnx", s => s.Use(), CancellationToken.None));
    }

    [Theory]
    [InlineData("models/htdemucs_ext_stft.onnx", true)]
    [InlineData("models/htdemucs_ft_vocals_ext_stft.onnx", true)]
    [InlineData("models/htdemucs.onnx", false)]
    [InlineData("models/htdemucs_ft_vocals.onnx", false)]
    public void IsGpuCompatibleModel_OnlyAllowsExternalStftExports(string path, bool expected)
    {
        Assert.Equal(expected, DemucsOnnxSeparator.IsGpuCompatibleModel(path));
    }

    [Fact]
    public async Task IdleTimeout_DisposesCachedSession_AndRecreatesCleanlyNextRun()
    {
        var created = new List<FakeSession>();
        using var sessions = new ExclusiveSessions<FakeSession>(
            (_, _) =>
            {
                var s = new FakeSession { OnGpu = false };
                created.Add(s);
                return (s, false);
            },
            _ => false,
            (_, _) => { },
            idleTimeout: TimeSpan.FromMilliseconds(40));

        Assert.Equal("cpu", sessions.Run("m.onnx", s => s.Use(), CancellationToken.None));
        Assert.Single(created);
        Assert.False(created[0].Disposed);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!created[0].Disposed && sw.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(15);

        Assert.True(created[0].Disposed);
        Assert.Equal("cpu", sessions.Run("m.onnx", s => s.Use(), CancellationToken.None));
        Assert.Equal(2, created.Count);
        Assert.False(created[1].Disposed);
    }
}
