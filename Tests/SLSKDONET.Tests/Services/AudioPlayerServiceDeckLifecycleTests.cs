using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// Regression tests for "I started a track and it kept playing after I switched albums / played
/// another track / opened Cue Forge — it could not be stopped".
///
/// Cause (verified against NAudio 2.2.1 on Windows): a WASAPI output raises
/// <see cref="IWavePlayer.PlaybackStopped"/> <em>synchronously from inside Stop()</em>. The service
/// stops a deck by disposing it, so on a track change the end-of-track handler ran while that deck
/// was still <c>_current</c>; it read a deliberate stop as "the track ended", promoted the
/// preloaded deck and started it at full level. <see cref="AudioPlayerService.Stop"/> then cleared
/// <c>_current</c>, leaving the promoted deck playing with nothing referencing it — no pause, stop
/// or track change could reach it again.
///
/// <see cref="FakeOutput"/> reproduces both output behaviours: WASAPI (event raised inside Stop())
/// and WaveOutEvent (event raised after Stop() returns, on another thread).
/// </summary>
public class AudioPlayerServiceDeckLifecycleTests : IDisposable
{
    private readonly List<string> _files = new();
    private readonly List<FakeOutput> _outputs = new();

    public void Dispose()
    {
        foreach (var file in _files)
        {
            try { File.Delete(file); } catch { /* the reader may still be closing */ }
        }
    }

    [Theory]
    [InlineData(true)]  // WASAPI: PlaybackStopped fires inside Stop()
    [InlineData(false)] // WaveOutEvent: PlaybackStopped fires after Stop() returns
    public void PlayingAnotherTrack_DoesNotStartOrLoseThePreloadedDeck(bool stopRaisesEventSynchronously)
    {
        using var sut = NewService(stopRaisesEventSynchronously);

        var trackA = NewWav();
        var trackB = NewWav();
        var trackC = NewWav();

        sut.Play(trackA);
        sut.PreloadNext(trackB);
        // MX1 (#600): Unified mix bus opens exactly ONE shared audio output device across decks.
        Assert.Single(_outputs);

        sut.Play(trackC); // the user picks a different track while one is playing

        // Give an asynchronous PlaybackStopped (WaveOutEvent) time to arrive and be ignored.
        Thread.Sleep(100);

        Assert.Single(_outputs);
        Assert.Equal(trackC, sut.LoadedFilePath);
        Assert.True(sut.IsPlaying);

        sut.Stop();
        Assert.DoesNotContain(_outputs, o => o.IsPlaying);
        Assert.False(sut.IsPlaying);
    }

    /// <summary>A file Windows can't decode plays from a decoded copy. Cue Forge compares the loaded file with
    /// its own to know whose position it is: with the copy's path it never showed its play line.</summary>
    [Fact]
    public void AFilePlayedFromItsDecodedCopy_IsReportedAsTheFileThatWasAskedFor()
    {
        using var sut = NewService(true);
        var copy = NewWav();
        var original = Path.Combine(Path.GetTempPath(), $"orbit-{Guid.NewGuid():N}.flac");
        var resolved = (System.Collections.Concurrent.ConcurrentDictionary<string, string>)typeof(SLSKDONET.Services.Audio.PlayableAudio)
            .GetField("Resolved", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        resolved[original] = copy;
        try
        {
            sut.LoadWithoutPlaying(original);
            Assert.Equal(original, sut.LoadedFilePath);
        }
        finally
        {
            resolved.TryRemove(original, out _);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_DoesNotPromoteThePreloadedDeck(bool stopRaisesEventSynchronously)
    {
        using var sut = NewService(stopRaisesEventSynchronously);

        sut.Play(NewWav());
        sut.PreloadNext(NewWav());
        Assert.Single(_outputs);

        sut.Stop();
        Thread.Sleep(100);

        Assert.Null(sut.LoadedFilePath);
        Assert.DoesNotContain(_outputs, o => o.IsPlaying);
        Assert.False(sut.IsPlaying);
    }

    [Fact]
    public void EndOfTrack_StillPromotesThePreloadedDeck()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);

        var advanced = new ManualResetEventSlim(false);
        sut.TrackAdvanced += (_, _) => advanced.Set();

        var trackA = NewWav(seconds: 0.15);
        var trackB = NewWav(seconds: 0.5);
        sut.Play(trackA);
        sut.PreloadNext(trackB);
        Assert.Single(_outputs);

        // Drain the single shared mix bus until Track A runs out and Track B is promoted.
        var buf = new float[2048];
        var source = _outputs[0].Source!;
        for (int i = 0; i < 60 && sut.LoadedFilePath != trackB; i++)
            source.Read(buf, 0, buf.Length);

        // The handover itself happens inside Read; only the event goes through the thread pool.
        Assert.Equal(trackB, sut.LoadedFilePath);
        Assert.True(advanced.Wait(TestTimeouts.Background), "a natural end of track must still hand over to the next track");
        Assert.Single(_outputs);
        Assert.Equal(trackB, sut.LoadedFilePath);
        Assert.True(sut.IsPlaying);
    }

    [Fact]
    public void UnifiedBus_CrossfadeUsesSingleOutput_AndPromotesOnExactSampleClock()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);

        var started = new ManualResetEventSlim(false);
        var ended = new ManualResetEventSlim(false);
        var advanced = new ManualResetEventSlim(false);
        sut.CrossfadeStarted += (_, _) => started.Set();
        sut.CrossfadeEnded += (_, _) => ended.Set();
        sut.TrackAdvanced += (_, _) => advanced.Set();

        var trackA = NewWav(seconds: 1.0, amplitude: 0.25f);
        var trackB = NewWav(seconds: 1.0, amplitude: 0.75f);
        var transition = new SLSKDONET.Models.Timeline.TransitionModel
        {
            Type = SLSKDONET.Models.Timeline.TransitionType.EqSwap,
            DurationBeats = 1, // 0.5 s at 120 BPM
            EqSwapLow = true,
            EqHardLowSwap = true,
        };

        sut.Play(trackA);
        sut.PreloadNext(trackB, transition: transition, transitionBpm: 120.0, sourceTriggerSeconds: 0.25, presetName: "Blend");
        Assert.Single(_outputs);

        var source = _outputs[0].Source!;
        var buf = new float[2048];
        for (int i = 0; i < 120 && !advanced.IsSet; i++)
            source.Read(buf, 0, buf.Length);

        Assert.True(started.Wait(TestTimeouts.Background), "CrossfadeStarted should fire on the scheduled sample");
        Assert.True(ended.Wait(TestTimeouts.Background), "CrossfadeEnded should fire when transition finishes");
        Assert.True(advanced.Wait(TestTimeouts.Background), "TrackAdvanced should fire after promotion");
        Assert.Single(_outputs);
        Assert.Equal(trackB, sut.LoadedFilePath);
        Assert.True(sut.IsPlaying);
    }

    [Fact]
    public void AbortMix_PutsTheOutgoingTrackBack_AndTheMixPlaysAgainFromItsStart()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        int starts = 0, ends = 0;
        var restarted = new ManualResetEventSlim(false);
        var first = new ManualResetEventSlim(false);
        sut.CrossfadeStarted += (_, _) => { if (Interlocked.Increment(ref starts) == 1) first.Set(); else restarted.Set(); };
        sut.CrossfadeEnded += (_, _) => Interlocked.Increment(ref ends);

        var trackA = NewWav(seconds: 4.0, amplitude: 0.25f);
        var trackB = NewWav(seconds: 4.0, amplitude: 0.75f);
        var transition = new SLSKDONET.Models.Timeline.TransitionModel
        {
            Type = SLSKDONET.Models.Timeline.TransitionType.EqSwap,
            DurationBeats = 4, // 2 s at 120 BPM
            EqSwapLow = true,
        };
        sut.Play(trackA);
        sut.PreloadNext(trackB, transition: transition, transitionBpm: 120.0, sourceTriggerSeconds: 1.0, targetTriggerSeconds: 0.5, presetName: "Blend");
        Assert.Equal(1.0, sut.ScheduledMixStartSeconds!.Value, 3);

        var source = _outputs[0].Source!;
        var buf = new float[2048];
        for (int i = 0; i < 200 && !sut.IsCrossfading; i++) source.Read(buf, 0, buf.Length);
        Assert.True(first.Wait(TestTimeouts.Background), "the mix should start");
        Assert.True(sut.IsCrossfading);

        Assert.True(sut.AbortMix(0.5));

        Assert.False(sut.IsCrossfading);
        Assert.Equal(trackA, sut.LoadedFilePath);          // still the outgoing track, not its start
        Assert.Equal(0.5, sut.Position * 4.0, 1);
        Assert.Equal(1.0, sut.ScheduledMixStartSeconds!.Value, 3); // the mix is armed again
        Assert.Equal(0, Volatile.Read(ref ends));           // undone, not completed

        for (int i = 0; i < 200 && !restarted.IsSet; i++) source.Read(buf, 0, buf.Length);
        Assert.True(restarted.Wait(TestTimeouts.Background), "the mix should play again at its mix-out point");
    }

    [Fact]
    public void AbortMix_WithoutAMix_DoesNothing()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        sut.Play(NewWav(seconds: 4.0));
        Assert.False(sut.AbortMix(1.0));
    }

    [Fact]
    public void OutputDelay_ShownPlayheadTrailsTheDecoder_HoldsAfterStartAndSeek_AndCatchesUpOnPause()
    {
        var config = new AppConfig { OutputDelays = "Buds=200|Speakers=40" };
        using var sut = NewService(stopRaisesEventSynchronously: true, config);
        sut.OutputDeviceKeyOverride = () => "Buds";

        sut.Play(NewWav(seconds: 4.0));
        Assert.Equal(0.2, sut.OutputDelaySeconds, 6);
        var source = _outputs[0].Source!;
        var buf = new float[2048];
        void PlayFor(double seconds)
        {
            int reads = (int)Math.Ceiling(seconds * 44100 * 2 / buf.Length);
            for (int i = 0; i < reads; i++) source.Read(buf, 0, buf.Length);
        }

        // Just started: the first sound hasn't come out yet, so the playhead holds at the start.
        PlayFor(0.1);
        Assert.True(sut.Time > 50, $"decoder should have moved, was {sut.Time} ms");
        Assert.Equal(0, sut.DisplayTimeMs);

        // Running: the playhead trails the decoder by the delay.
        PlayFor(0.5);
        Assert.InRange(sut.DisplayTimeMs, sut.Time - 201, sut.Time - 199);

        // Seek: holds at the target until that sound arrives, never jumps back before it.
        sut.Position = 0.5f;
        Assert.Equal(2000, sut.DisplayTimeMs, 1.0);
        PlayFor(0.1);
        Assert.Equal(2000, sut.DisplayTimeMs, 1.0);
        PlayFor(0.3);
        Assert.InRange(sut.DisplayTimeMs, sut.Time - 201, sut.Time - 199);

        // Paused: playback resumes from the decoder position, so that is what's shown.
        long? emitted = null;
        sut.TimeChanged += (_, ms) => emitted = ms;
        sut.Pause();
        Assert.Equal(sut.Time, sut.DisplayTimeMs);
        Assert.Equal(sut.Time, emitted);

        // Another device: its own delay.
        sut.OutputDeviceKeyOverride = () => "Speakers";
        sut.RefreshOutputDelay();
        Assert.Equal(0.04, sut.OutputDelaySeconds, 6);
    }

    [Theory]
    [InlineData(true, 175.0, 174.0, 175.0 / 174.0)]
    [InlineData(true, 175.0, 87.0, 175.0 / 174.0)]  // half time folds
    [InlineData(true, 175.0, 128.0, 1.0)]           // too far: keeps its own tempo
    [InlineData(true, 175.0, null, 1.0)]            // BPM unknown
    [InlineData(false, 175.0, 174.0, 1.0)]          // setting off
    public void TargetTempoRatio_PlaysNearbyTracksAtTheTarget(bool enabled, double target, double? fileBpm, double expected)
    {
        Assert.Equal(expected, AudioPlayerService.TargetTempoRatio(enabled, target, fileBpm), 9);
    }

    [Fact]
    public void MixTargetTempo_ATrackStartsAtTheTarget_AndTheSettingAppliesLive()
    {
        var config = new AppConfig { MixTargetTempoEnabled = true, MixTargetBpm = 175.0 };
        using var sut = NewService(stopRaisesEventSynchronously: true, config);

        sut.Play(NewWav(seconds: 2.0), fileBpm: 174.0);
        Assert.Equal(175.0 / 174.0, sut.CurrentPlaybackSpeed, 9);

        config.MixTargetTempoEnabled = false;
        sut.ApplyTargetTempo();
        Assert.Equal(1.0, sut.CurrentPlaybackSpeed, 9);

        config.MixTargetTempoEnabled = true;
        config.MixTargetBpm = 172.0;
        sut.ApplyTargetTempo();
        Assert.Equal(172.0 / 174.0, sut.CurrentPlaybackSpeed, 9);

        // The pitch fader multiplies on top instead of wiping the target out.
        sut.Pitch = 1.02;
        Assert.Equal(1.02 * 172.0 / 174.0, sut.CurrentPlaybackSpeed, 9);
    }

    [Fact]
    public void AfterAMix_TheNewTrackGlidesToItsOwnTempo_AlsoWhenTheNextTrackLoads()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        var trackB = NewWav(seconds: 40);
        var transition = new SLSKDONET.Models.Timeline.TransitionModel { DurationBeats = 1 };
        sut.Play(NewWav(seconds: 6), fileBpm: 174);
        sut.PreloadNext(trackB);
        sut.SetPendingTransitionForNext(trackB, transition, 170, sourceTriggerSeconds: 0.25, outgoingBpm: 174);

        var source = _outputs[0].Source!;
        var buf = new float[8192];
        for (int i = 0; i < 40 && sut.LoadedFilePath != trackB; i++) source.Read(buf, 0, buf.Length);
        Assert.Equal(trackB, sut.LoadedFilePath);
        double matched = sut.CurrentPlaybackSpeed;
        Assert.InRange(matched, 1.02, 174.0 / 170.0 + 1e-9);

        sut.PreloadNext(NewWav()); // what the player does as soon as a track has taken over

        double before = matched;
        int seconds = 0;
        for (; seconds < 25 && sut.CurrentPlaybackSpeed != 1.0; seconds++)
        {
            for (int frames = 0; frames < 44100; frames += buf.Length / 2) source.Read(buf, 0, buf.Length);
            Assert.True(before - sut.CurrentPlaybackSpeed < 0.003, $"a step of {before - sut.CurrentPlaybackSpeed:P2} in one second");
            before = sut.CurrentPlaybackSpeed;
        }
        Assert.Equal(1.0, sut.CurrentPlaybackSpeed, 9);
        Assert.InRange(seconds, 16, 21);
    }

    [Fact]
    public void OutputDelay_None_ShownPlayheadIsTheDecoder()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        sut.OutputDeviceKeyOverride = () => "Wired";
        sut.Play(NewWav(seconds: 2.0));
        var source = _outputs[0].Source!;
        var buf = new float[2048];
        for (int i = 0; i < 20; i++) source.Read(buf, 0, buf.Length);

        Assert.Equal(0, sut.OutputDelaySeconds);
        Assert.True(sut.Time > 0);
        Assert.Equal(sut.Time, sut.DisplayTimeMs);
    }

    [Fact]
    public void SessionRunsAtDeviceNativeRate_DoesNotRestartDeviceAcrossDifferentTrackSampleRates()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        sut.PreferredSampleRateOverride = () => 48000;

        var wav48a = NewWav(seconds: 1.0, sampleRate: 48000);
        var wav44 = NewWav(seconds: 1.0, sampleRate: 44100);
        var wav48b = NewWav(seconds: 1.0, sampleRate: 48000);

        sut.Play(wav48a);
        Assert.Single(_outputs);
        Assert.Equal(48000, _outputs[0].Source!.WaveFormat.SampleRate);

        // Switching to a 44.1 kHz track and back to 48 kHz MUST NOT restart the audio device.
        sut.Play(wav44);
        Assert.Single(_outputs);
        Assert.Equal(48000, _outputs[0].Source!.WaveFormat.SampleRate);

        sut.PreloadNext(wav48b);
        Assert.Single(_outputs);
        Assert.Equal(48000, _outputs[0].Source!.WaveFormat.SampleRate);
    }

    [Fact]
    public void ApplyOutputSettings_RestartsDeviceAndUpdatesBusRate_WhenDeviceChangesInSettings()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        int currentRate = 48000;
        sut.PreferredSampleRateOverride = () => currentRate;

        sut.Play(NewWav(seconds: 2.0, sampleRate: 48000));
        Assert.Single(_outputs);
        Assert.Equal(48000, _outputs[0].Source!.WaveFormat.SampleRate);

        // User changes output device in Settings to a 44.1 kHz device.
        currentRate = 44100;
        sut.ApplyOutputSettings();

        Assert.Equal(2, _outputs.Count);
        Assert.False(_outputs[0].IsPlaying);
        Assert.True(_outputs[1].IsPlaying);
        Assert.Equal(44100, _outputs[1].Source!.WaveFormat.SampleRate);
    }

    [Fact]
    public void Stop_AlsoStopsADeckThatLostItsReference()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);

        sut.Play(NewWav());
        var playing = _outputs.Single(o => o.IsPlaying);

        // Simulate any future code path that drops a playing deck without disposing it.
        Set(sut, "_current", null);

        sut.Stop();

        Assert.False(playing.IsPlaying, "a playing deck with no reference must still be stopped");
    }

    [Fact]
    public async Task Dispose_DuringSlowBackgroundSeek_DefersFileDisposeWithoutBlockingOrCrashing()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        using var seekEntered = new ManualResetEventSlim(false);
        using var allowSeekToFinish = new ManualResetEventSlim(false);
        Exception? readExceptionDuringSeek = null;
        AudioFileReader? capturedReader = null;

        sut.SeekActionOverride = (file, filePath, seconds) =>
        {
            capturedReader = file;
            seekEntered.Set();
            Assert.True(allowSeekToFinish.Wait(TestTimeouts.Background), "test should release the slow seek");
            try
            {
                // Must still be readable (not disposed mid-read by Deck.Dispose).
                var buf = new float[64];
                int samplesRead = file.Read(buf, 0, buf.Length);
                Assert.True(samplesRead >= 0);
            }
            catch (Exception ex)
            {
                readExceptionDuringSeek = ex;
            }
        };

        var trackA = NewWav(seconds: 4.0);
        var trackB = NewWav(seconds: 4.0);
        sut.Play(trackA);
        sut.PreloadNext(trackB, targetTriggerSeconds: 1.0);

        Assert.True(seekEntered.Wait(TestTimeouts.Background), "preloaded deck should have started background seek");

        var nextDeck = Get<object>(sut, "_next");
        Assert.NotNull(nextDeck);
        var seekTask = (Task?)nextDeck!.GetType().GetField("SeekTask")!.GetValue(nextDeck);
        Assert.NotNull(seekTask);

        // Dispose the preloaded deck while the slow seek is actively running: must NOT block.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        sut.Stop();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Stop() must not block on slow seek (took {sw.Elapsed})");

        // Let the slow seek finish its read — it must NOT fail with ObjectDisposedException / COM crash.
        allowSeekToFinish.Set();
        await seekTask!.WaitAsync(TestTimeouts.Background);
        Assert.Null(readExceptionDuringSeek);
        Assert.NotNull(capturedReader);
    }

    [Fact]
    public async Task BackgroundSeekFailure_IsCaughtAndNeverBecomesUnobservedTaskException()
    {
        using var sut = NewService(stopRaisesEventSynchronously: true);
        sut.SeekActionOverride = (_, _, _) => throw new InvalidCastException("Simulated Media Foundation COM failure");

        sut.Play(NewWav(seconds: 4.0));
        sut.PreloadNext(NewWav(seconds: 4.0), targetTriggerSeconds: 1.0);

        var nextDeck = Get<object>(sut, "_next");
        Assert.NotNull(nextDeck);
        var seekTask = (Task?)nextDeck!.GetType().GetField("SeekTask")!.GetValue(nextDeck);
        Assert.NotNull(seekTask);

        await seekTask!.WaitAsync(TestTimeouts.Background);
        Assert.False(seekTask.IsFaulted, "SeekInBackground must catch and log errors instead of faulting the task");
    }

    private AudioPlayerService NewService(bool stopRaisesEventSynchronously, AppConfig? config = null)
    {
        var sut = new AudioPlayerService(config ?? new AppConfig());
        // Drive nothing by timer: these tests are about the explicit play/stop calls.
        Get<System.Timers.Timer>(sut, "_timer")!.Stop();
        sut.OutputFactory = source =>
        {
            var output = new FakeOutput(stopRaisesEventSynchronously);
            output.Init(source);
            _outputs.Add(output);
            return output;
        };
        return sut;
    }

    private string NewWav(double seconds = 4.0, float amplitude = 0f, int sampleRate = 8000)
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-deck-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            int samples = (int)Math.Round(sampleRate * seconds);
            for (int i = 0; i < samples; i++) writer.WriteSample(amplitude);
        }
        _files.Add(path);
        return path;
    }

    private static void Set(object o, string field, object? value) =>
        o.GetType().GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(o, value);

    private static T? Get<T>(object o, string field) =>
        (T?)o.GetType().GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(o);

    /// <summary>An output device that records what was asked of it; no sound, no device needed.</summary>
    private sealed class FakeOutput : IWavePlayer
    {
        private readonly bool _stopRaisesEventSynchronously;
        private bool _stopEventRaised;

        public FakeOutput(bool stopRaisesEventSynchronously)
            => _stopRaisesEventSynchronously = stopRaisesEventSynchronously;

        public PlaybackState PlaybackState { get; private set; } = PlaybackState.Stopped;
        public float Volume { get; set; } = 1f;
        public int PlayCount { get; private set; }
        public bool WasEverPlayed => PlayCount > 0;
        public bool IsPlaying => PlaybackState == PlaybackState.Playing;

        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public ISampleProvider? Source { get; private set; }
        public void Init(ISampleProvider sampleProvider) => Source = sampleProvider;

        public void Init(IWaveProvider waveProvider) { }

        public WaveFormat OutputWaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(8000, 2);

        public void Play()
        {
            PlayCount++;
            PlaybackState = PlaybackState.Playing;
            _stopEventRaised = false;
        }

        public void Pause() => PlaybackState = PlaybackState.Paused;

        public void Stop()
        {
            if (PlaybackState == PlaybackState.Stopped) return;
            PlaybackState = PlaybackState.Stopped;
            if (_stopRaisesEventSynchronously) RaiseStopped();
            else _ = Task.Run(RaiseStopped);
        }

        /// <summary>What the device does when the file runs out.</summary>
        public void RaiseEndOfStream()
        {
            PlaybackState = PlaybackState.Stopped;
            RaiseStopped();
        }

        private void RaiseStopped()
        {
            lock (this)
            {
                if (_stopEventRaised) return;
                _stopEventRaised = true;
            }
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Dispose() => Stop();
    }
}
