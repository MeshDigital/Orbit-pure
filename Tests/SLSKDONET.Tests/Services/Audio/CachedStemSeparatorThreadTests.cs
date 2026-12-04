using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Audio.Separation;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

public class CachedStemSeparatorThreadTests
{
    private sealed class Inner : IStemSeparator
    {
        public int TagThread;
        public string Name => "fake";
        public bool IsAvailable => true;
        public bool CanSeparateVocalsAlone => true;
        public Task<Dictionary<StemType, string>> SeparateVocalsAsync(string i, string o, CancellationToken ct = default) => SeparateAsync(i, o, ct);
        public string ModelTag { get { TagThread = Environment.CurrentManagedThreadId; return "fake-" + Guid.NewGuid().ToString("N"); } }
        public Task<Dictionary<StemType, string>> SeparateAsync(string i, string o, CancellationToken ct = default) =>
            Task.FromResult(new Dictionary<StemType, string>());
    }

    /// <summary>Edit Lab and the Sets page call this from the UI thread; the model tag hashes up to 1.27 GB of model files.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Separate_DoesNoWorkOnTheCallersThread(bool vocalsOnly)
    {
        var wav = Path.Combine(Path.GetTempPath(), $"orbit-stem-{Guid.NewGuid():N}.wav");
        using (var w = new NAudio.Wave.WaveFileWriter(wav, new NAudio.Wave.WaveFormat(44100, 2)))
            w.Write(new byte[4410 * 4], 0, 4410 * 4);
        try
        {
            var inner = new Inner();
            var separator = new CachedStemSeparator(inner, new StemCacheService(NullLogger<StemCacheService>.Instance), NullLogger<CachedStemSeparator>.Instance);
            int caller = 0;
            var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var finished = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                caller = Environment.CurrentManagedThreadId;
                started.SetResult(vocalsOnly ? separator.SeparateVocalsAsync(wav, Path.GetTempPath()) : separator.SeparateAsync(wav, Path.GetTempPath()));
                finished.Wait(TimeSpan.FromSeconds(60)); // stays alive, so the pool can't reuse its id
            });
            thread.Start();
            try { await (await started.Task).WaitAsync(TimeSpan.FromSeconds(30)); }
            finally { finished.Set(); thread.Join(); }

            Assert.NotEqual(0, inner.TagThread);
            Assert.NotEqual(caller, inner.TagThread);
        }
        finally
        {
            File.Delete(wav);
        }
    }
}
