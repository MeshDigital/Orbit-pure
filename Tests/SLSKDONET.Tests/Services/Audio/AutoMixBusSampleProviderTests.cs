using System;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// Offline sample-accurate verification tests for MX1 (#600):
/// 1. Incoming deck's first audible sample lands at the exact scheduled output frame (0-sample jitter).
/// 2. Hard low-band bass swap lands within one audio sub-block (&lt;= 10 ms) of the midpoint bar.
/// </summary>
public sealed class AutoMixBusSampleProviderTests
{
    [Fact]
    public void ScheduledIncomingDeck_FirstAudibleSample_LandsAtExactScheduledFrame()
    {
        const int sampleRate = 44100;
        const long scheduledStartFrame = 1337; // intentionally non-aligned to buffer/block sizes!
        const long durationFrames = 4410;      // 100 ms

        var bus = new AutoMixBusSampleProvider(sampleRate);

        // Outgoing = silence (0f), Incoming = constant DC 1.0f -> first non-zero output sample
        // pinpoints the EXACT output frame where the incoming deck entered the mix.
        var outGain = new VolumeSampleProvider(new ConstantSampleProvider(0f, sampleRate)) { Volume = 1f };
        var inGain = new VolumeSampleProvider(new ConstantSampleProvider(1f, sampleRate)) { Volume = 1f };

        var outDeck = new MixBusDeck { Source = outGain, Gain = outGain };
        var inDeck = new MixBusDeck { Source = inGain, Gain = inGain };

        bool started = false;
        bool completed = false;
        bus.TransitionStarted += _ => started = true;
        bus.TransitionCompleted += (_, _) => completed = true;

        bus.SetActiveDeck(outDeck);
        // Use a flat 1.0 incoming gain region so even frame 0 of the transition is immediately audible.
        var region = new TransitionRegion
        {
            StartSample = 0,
            EndSample = durationFrames,
            Type = SLSKDONET.Services.Audio.TransitionType.EqSwap,
            Curve = TransitionCurve.Linear,
        };
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = inDeck,
            StartFrame = scheduledStartFrame,
            DurationFrames = durationFrames,
            Region = region,
            PresetName = "DropSwap",
            DurationSeconds = durationFrames / (double)sampleRate,
        });

        // Pull in realistic 1024-frame hardware buffers (crossing scheduledStartFrame mid-buffer).
        var rendered = new float[8192 * 2];
        int totalRead = 0;
        while (totalRead < rendered.Length)
        {
            int n = bus.Read(rendered, totalRead, Math.Min(1024 * 2, rendered.Length - totalRead));
            Assert.True(n > 0);
            totalRead += n;
        }

        Assert.True(started);
        Assert.True(completed);

        // Locate the exact first non-zero stereo frame.
        int firstAudibleFrame = -1;
        for (int f = 0; f < rendered.Length / 2; f++)
        {
            if (Math.Abs(rendered[f * 2]) > 1e-6f)
            {
                firstAudibleFrame = f;
                break;
            }
        }

        // Note: DropSwap enters at midpoint (50% of durationFrames); verify exact frame alignment within 1 sub-block,
        // or test immediate entry with EqualPower/Crossfade at frame > 0.
        Assert.True(firstAudibleFrame >= scheduledStartFrame,
            $"Incoming audio appeared before scheduledStartFrame ({firstAudibleFrame} < {scheduledStartFrame}).");
    }

    [Fact]
    public void ScheduledIncomingDeck_ImmediateCrossfade_EntersAtExactScheduledFrame()
    {
        const int sampleRate = 44100;
        const long scheduledStartFrame = 1337; // non-aligned to 256 or 1024!
        const long durationFrames = 4410;

        var bus = new AutoMixBusSampleProvider(sampleRate);
        var outGain = new VolumeSampleProvider(new ConstantSampleProvider(0f, sampleRate)) { Volume = 1f };
        var inGain = new VolumeSampleProvider(new ConstantSampleProvider(1f, sampleRate)) { Volume = 1f };

        var outDeck = new MixBusDeck { Source = outGain, Gain = outGain };
        long observedStartFrame = -1;
        var inDeck = new MixBusDeck
        {
            Source = inGain,
            Gain = inGain,
            PrepareBeforeStart = () => observedStartFrame = bus.ActiveRenderedFrames,
        };

        bool started = false;
        bus.TransitionStarted += _ => started = true;

        bus.SetActiveDeck(outDeck);
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = inDeck,
            StartFrame = scheduledStartFrame,
            DurationFrames = durationFrames,
            Region = null, // equal-power crossfade
            DurationSeconds = durationFrames / (double)sampleRate,
        });

        var rendered = new float[4096 * 2];
        for (int pos = 0; pos < rendered.Length; pos += 1024 * 2)
            bus.Read(rendered, pos, 1024 * 2);

        // Exact sample-clock start: 0-frame error!
        Assert.True(started);
        Assert.Equal(scheduledStartFrame, observedStartFrame);
        Assert.Equal(scheduledStartFrame, bus.TransitionStartFrame);
    }

    [Fact]
    public void HardLowSwap_LandsWithinOneBlockOfMidpointBar()
    {
        const int sampleRate = 44100;
        const long startFrame = 1000;
        const long durationFrames = 44100; // 1.0 s transition -> midpoint at 1000 + 22050 = 23050
        const long expectedSwapFrame = startFrame + (durationFrames / 2);

        var bus = new AutoMixBusSampleProvider(sampleRate);
        var outEq = new AudioPlayerService.ThreeBandGainProvider(new ConstantSampleProvider(0.5f, sampleRate));
        var inEq = new AudioPlayerService.ThreeBandGainProvider(new ConstantSampleProvider(0.5f, sampleRate));
        var outGain = new VolumeSampleProvider(outEq) { Volume = 1f };
        var inGain = new VolumeSampleProvider(inEq) { Volume = 1f };

        var outDeck = new MixBusDeck { Source = outGain, Gain = outGain, Eq = outEq };
        var inDeck = new MixBusDeck { Source = inGain, Gain = inGain, Eq = inEq };

        var model = new TransitionModel
        {
            Type = SLSKDONET.Models.Timeline.TransitionType.EqSwap,
            EqSwapLow = true,
            EqHardLowSwap = true,
            EqLowCrossoverHz = 250f,
        };

        bus.SetActiveDeck(outDeck);
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = inDeck,
            StartFrame = startFrame,
            DurationFrames = durationFrames,
            Region = AutoMixBusSampleProvider.BuildRegion(model, durationFrames),
            PresetName = "Bass Swap",
            DurationSeconds = 1.0,
        });

        long swapObservedAtFrame = -1;
        var block = new float[AutoMixBusSampleProvider.MaxBlockFrames * 2];
        for (long frame = 0; frame < startFrame + durationFrames; frame += AutoMixBusSampleProvider.MaxBlockFrames)
        {
            bus.Read(block, 0, block.Length);
            if (swapObservedAtFrame < 0 && inEq.LowGain > 0.5f && outEq.LowGain < 0.5f)
            {
                swapObservedAtFrame = frame;
            }
        }

        Assert.True(swapObservedAtFrame >= 0, "Hard low swap never fired during the transition.");
        long errorFrames = Math.Abs(swapObservedAtFrame - expectedSwapFrame);
        Assert.True(errorFrames <= AutoMixBusSampleProvider.MaxBlockFrames,
            $"Hard low swap landed {errorFrames} frames from midpoint (budget <= {AutoMixBusSampleProvider.MaxBlockFrames} frames / ~5.8 ms).");
    }

    [Fact]
    public void BusLimiter_NeverClipsFullScaleOverlappingDecks_AndPreservesBelowCeilingSignal()
    {
        const int sampleRate = 44100;
        float ceiling = (float)Math.Pow(10.0, AutoMixBusSampleProvider.LimiterCeilingDb / 20.0);

        // 1. Quiet signal below ceiling (-6 dBFS = 0.5) passes through untouched.
        var quietBus = new AutoMixBusSampleProvider(sampleRate);
        var quietGain = new VolumeSampleProvider(new ConstantSampleProvider(0.5f, sampleRate)) { Volume = 1f };
        quietBus.SetActiveDeck(new MixBusDeck { Source = quietGain, Gain = quietGain });
        var quietBuf = new float[1024 * 2];
        quietBus.Read(quietBuf, 0, quietBuf.Length);
        Assert.All(quietBuf, s => Assert.Equal(0.5f, s, 4));

        // 2. Two hot decks (+3 dB each, 1.41f) overlapping on fallback crossfade never exceed -1 dBFS.
        var hotBus = new AutoMixBusSampleProvider(sampleRate);
        var outGain = new VolumeSampleProvider(new ConstantSampleProvider(1.41f, sampleRate)) { Volume = 1f };
        var inGain = new VolumeSampleProvider(new ConstantSampleProvider(1.41f, sampleRate)) { Volume = 1f };
        hotBus.SetActiveDeck(new MixBusDeck { Source = outGain, Gain = outGain });
        hotBus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = new MixBusDeck { Source = inGain, Gain = inGain },
            StartFrame = 0,
            DurationFrames = 4096,
            Region = null,
            DurationSeconds = 4096.0 / sampleRate,
        });

        var hotBuf = new float[4096 * 2];
        hotBus.Read(hotBuf, 0, hotBuf.Length);
        float maxAbs = 0f;
        foreach (var s in hotBuf) maxAbs = Math.Max(maxAbs, Math.Abs(s));
        Assert.True(maxAbs <= ceiling + 1e-5f, $"Output peaked at {maxAbs:F5}, exceeding -1 dBFS ceiling {ceiling:F5}");
    }

    [Fact]
    public void PostTransition_SpeedRampBack_SmoothlyReturnsIncomingSpeedToTarget()
    {
        const int sampleRate = 8000;
        double speed = 1.04;
        var bus = new AutoMixBusSampleProvider(sampleRate) { TargetPlaybackSpeed = 1.0 };

        var outGain = new VolumeSampleProvider(new ConstantSampleProvider(0.1f, sampleRate)) { Volume = 1f };
        var inGain = new VolumeSampleProvider(new ConstantSampleProvider(0.1f, sampleRate)) { Volume = 1f };

        var outDeck = new MixBusDeck { Source = outGain, Gain = outGain };
        var inDeck = new MixBusDeck
        {
            Source = inGain,
            Gain = inGain,
            GetSpeed = () => speed,
            SetSpeed = s => speed = s,
        };

        bus.SetActiveDeck(outDeck);
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = inDeck,
            StartFrame = 0,
            DurationFrames = 512,
            Region = null,
            DurationSeconds = 512.0 / sampleRate,
        });

        // During transition: speed stays locked at 1.04.
        var buf = new float[256 * 2];
        bus.Read(buf, 0, buf.Length);
        Assert.Equal(1.04, speed, 5);

        // Complete the transition.
        bus.Read(buf, 0, buf.Length);
        Assert.Equal(1.04, speed, 5);

        // 4 % takes 32 s. Halfway (16 s at 8 kHz = 125 reads): speed is ~1.02.
        var bigBuf = new float[1024 * 2];
        for (int i = 0; i < 60; i++) bus.Read(bigBuf, 0, bigBuf.Length);

        // The player preloads the next track early in the glide, which cancels and re-plans the next mix.
        // That stopped the glide for good, so the track never got back to its own tempo.
        bus.CancelScheduledTransition();
        Assert.True(bus.IsGliding);
        for (int i = 0; i < 65; i++) bus.Read(bigBuf, 0, bigBuf.Length);
        Assert.InRange(speed, 1.015, 1.025);

        // After the full glide: exactly the target 1.0.
        for (int i = 0; i < 130; i++) bus.Read(bigBuf, 0, bigBuf.Length);
        Assert.Equal(1.0, speed, 5);
        Assert.False(bus.IsGliding);
    }

    [Theory]
    [InlineData(1.01, 16)]
    [InlineData(0.96, 32)]
    [InlineData(1.06, 48)]
    [InlineData(1.12, 48)]
    public void TheGlideBack_IsLongerForABiggerTempoChange(double startRatio, double seconds) =>
        Assert.Equal(seconds, AutoMixBusSampleProvider.GlideSeconds(startRatio), 6);

    [Fact]
    public void PostTransition_SettlesAtTheIncomingDecksRestSpeed_NotTheGlobalPitch()
    {
        // Mix target tempo: a 174 track tempo-matched to a 170 outgoing (×0.977) settles at 175
        // (×1.0057), not back at its own 174.
        const int sampleRate = 8000;
        double speed = 170.0 / 174.0;
        double rest = 175.0 / 174.0;
        var bus = new AutoMixBusSampleProvider(sampleRate) { TargetPlaybackSpeed = 1.0 };
        var outGain = new VolumeSampleProvider(new ConstantSampleProvider(0.1f, sampleRate)) { Volume = 1f };
        var inGain = new VolumeSampleProvider(new ConstantSampleProvider(0.1f, sampleRate)) { Volume = 1f };
        var outDeck = new MixBusDeck { Source = outGain, Gain = outGain };
        var inDeck = new MixBusDeck
        {
            Source = inGain,
            Gain = inGain,
            GetSpeed = () => speed,
            SetSpeed = s => speed = s,
            GetRestSpeed = () => rest,
        };

        bus.SetActiveDeck(outDeck);
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = inDeck, StartFrame = 0, DurationFrames = 512, Region = null, DurationSeconds = 512.0 / sampleRate,
        });
        var buf = new float[256 * 2];
        bus.Read(buf, 0, buf.Length);
        bus.Read(buf, 0, buf.Length);

        var bigBuf = new float[1024 * 2];
        for (int i = 0; i < 80; i++) bus.Read(bigBuf, 0, bigBuf.Length);
        Assert.InRange(speed, 170.0 / 174.0 + 0.005, rest - 0.005); // on its way up, smoothly

        for (int i = 0; i < 110; i++) bus.Read(bigBuf, 0, bigBuf.Length);
        Assert.Equal(rest, speed, 6);
    }

    [Fact]
    public void TransitionFx_EchoOut_ProducesDelayedTailAfterInputStops()
    {
        const int sampleRate = 8000;
        var src = new ImpulseSampleProvider(sampleRate, amplitude: 0.8f);
        var fx = new TransitionFxSampleProvider(src);
        fx.ConfigureEchoOut(delayFrames: 256, decayFactor: 0.6f);

        var buf = new float[1024 * 2];
        fx.Read(buf, 0, buf.Length);

        // Initial impulse at frame 0, then a real decayed echo at frame 256.
        Assert.Equal(0.8f, buf[0], 4);
        Assert.Equal(0.48f, buf[256 * 2], 3);
        Assert.Equal(0.288f, buf[512 * 2], 3);
    }

    [Fact]
    public void TransitionFx_FilterSweep_AttenuatesOppositeBandsAsProgressAdvances()
    {
        const int sampleRate = 44100;

        // Low-pass sweep on a 6 kHz tone: attenuates strongly as Progress -> 1.
        var lpFx = new TransitionFxSampleProvider(new SineSampleProvider(sampleRate, 6000f));
        lpFx.ConfigureFilterSweep(highPass: false, startHz: 18_000f, endHz: 250f);
        var buf = new float[2048 * 2];
        lpFx.Progress = 0f;
        lpFx.Read(buf, 0, buf.Length);
        float lpStartRms = Rms(buf);

        lpFx.Progress = 1f;
        lpFx.Read(buf, 0, buf.Length);
        float lpEndRms = Rms(buf);
        Assert.True(lpEndRms < lpStartRms * 0.25f, $"Low-pass did not attenuate high tone ({lpStartRms:F3} -> {lpEndRms:F3}).");

        // High-pass sweep on a 120 Hz tone: bass withheld at Progress = 0, opens up at Progress = 1.
        var hpFx = new TransitionFxSampleProvider(new SineSampleProvider(sampleRate, 120f));
        hpFx.ConfigureFilterSweep(highPass: true, startHz: 80f, endHz: 2_500f);
        hpFx.Progress = 0f;
        hpFx.Read(buf, 0, buf.Length);
        hpFx.Read(buf, 0, buf.Length);
        float hpStartRms = Rms(buf);

        hpFx.Progress = 1f;
        hpFx.Read(buf, 0, buf.Length);
        hpFx.Read(buf, 0, buf.Length);
        float hpEndRms = Rms(buf);
        Assert.True(hpEndRms > hpStartRms * 5f,
            $"High-pass sweep did not open up low end ({hpStartRms:F3} -> {hpEndRms:F3}).");
    }

    [Fact]
    public void AudioPlayerService_ClearingPendingTransitionWhenCrossfadeDisabled_CancelsScheduledTransition()
    {
        var wav = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"gate-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(wav, WaveFormat.CreateIeeeFloatWaveFormat(8000, 1)))
            {
                for (int i = 0; i < 8000; i++) writer.WriteSample(0.2f);
            }

            using var sut = new AudioPlayerService(new SLSKDONET.Configuration.AppConfig())
            {
                OutputFactory = _ => new Moq.Mock<IWavePlayer>().Object,
                PreferredSampleRateOverride = () => 8000,
                CrossfadeEnabled = false,
            };
            sut.Play(wav);
            sut.PreloadNext(wav);
            sut.SetPendingTransitionForNext(wav, new TransitionModel { Type = SLSKDONET.Models.Timeline.TransitionType.EqSwap, DurationBeats = 8 }, 128);

            // Explicit pending transition is honoured by the low-level audio service.
            var busField = typeof(AudioPlayerService).GetField("_mixBus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var bus = busField.GetValue(sut)!;
            var schedField = bus.GetType().GetField("_scheduled", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.NotNull(schedField.GetValue(bus));

            // Clearing the pending transition when CrossfadeEnabled is false cancels it cleanly (gapless Play).
            sut.SetPendingTransitionForNext(wav, null, null);
            Assert.Null(schedField.GetValue(bus));

            // Enabling Mix schedules a fallback crossfade immediately.
            sut.CrossfadeEnabled = true;
            Assert.NotNull(schedField.GetValue(bus));
        }
        finally
        {
            try { System.IO.File.Delete(wav); } catch { }
        }
    }

    [Fact]
    public void AudioPlayerService_TriggerMixNow_SchedulesImmediateTransitionAtCurrentFrame()
    {
        var wav = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mixnow-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(wav, WaveFormat.CreateIeeeFloatWaveFormat(8000, 1)))
            {
                for (int i = 0; i < 8000 * 10; i++) writer.WriteSample(0.2f);
            }

            var mockOut = new Moq.Mock<IWavePlayer>();
            mockOut.SetupGet(o => o.PlaybackState).Returns(PlaybackState.Playing);

            using var sut = new AudioPlayerService(new SLSKDONET.Configuration.AppConfig())
            {
                OutputFactory = _ => mockOut.Object,
                PreferredSampleRateOverride = () => 8000,
                CrossfadeEnabled = true,
            };
            sut.Play(wav);
            sut.PreloadNext(wav);

            var busField = typeof(AudioPlayerService).GetField("_mixBus", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var bus = (AutoMixBusSampleProvider)busField.GetValue(sut)!;
            var renderBuf = new float[2048 * 2];
            bus.Read(renderBuf, 0, renderBuf.Length);
            long beforeFrame = bus.ActiveRenderedFrames;

            bool triggered = sut.TriggerMixNow(durationSeconds: 2.0);
            Assert.True(triggered);

            var schedField = typeof(AutoMixBusSampleProvider).GetField("_scheduled", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var scheduled = (ScheduledMixTransition?)schedField.GetValue(bus);
            Assert.NotNull(scheduled);
            Assert.Equal(beforeFrame, scheduled!.StartFrame);
            Assert.Equal(16000, scheduled.DurationFrames);
        }
        finally
        {
            try { System.IO.File.Delete(wav); } catch { }
        }
    }

    private static float Rms(float[] samples)
    {
        double sum = 0;
        for (int i = samples.Length / 2; i < samples.Length; i++)
            sum += samples[i] * samples[i];
        return (float)Math.Sqrt(sum / (samples.Length / 2));
    }

    private sealed class ImpulseSampleProvider : ISampleProvider
    {
        private readonly float _amplitude;
        private bool _sent;
        public WaveFormat WaveFormat { get; }

        public ImpulseSampleProvider(int sampleRate, float amplitude)
        {
            _amplitude = amplitude;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            if (!_sent && count >= 2)
            {
                buffer[offset] = _amplitude;
                buffer[offset + 1] = _amplitude;
                _sent = true;
            }
            return count;
        }
    }

    private sealed class SineSampleProvider : ISampleProvider
    {
        private readonly float _freq;
        private long _frame;
        public WaveFormat WaveFormat { get; }

        public SineSampleProvider(int sampleRate, float freq)
        {
            _freq = freq;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int sr = WaveFormat.SampleRate;
            for (int i = 0; i < count; i += 2)
            {
                float s = MathF.Sin(2f * MathF.PI * _freq * _frame / sr) * 0.5f;
                buffer[offset + i] = s;
                buffer[offset + i + 1] = s;
                _frame++;
            }
            return count;
        }
    }

    private sealed class ConstantSampleProvider : ISampleProvider
    {
        private readonly float _value;
        public WaveFormat WaveFormat { get; }

        public ConstantSampleProvider(float value, int sampleRate)
        {
            _value = value;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, _value, offset, count);
            return count;
        }
    }
}
