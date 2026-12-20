using System;
using System.Linq;
using SLSKDONET.Configuration;
using SLSKDONET.Services.Audio;
using SLSKDONET.ViewModels.Settings;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>Bluetooth output delay: per-device storage, the shown-playhead clock, the tap estimator,
/// the click track and the Settings measuring flow.</summary>
public class OutputDelayTests
{
    // ── Per-device storage ────────────────────────────────────────────────

    [Fact]
    public void Settings_RoundTripPerDevice_AndZeroRemovesTheEntry()
    {
        string raw = OutputDelaySettings.Set("", "Headphones (WH-1000XM4)", 220);
        raw = OutputDelaySettings.Set(raw, "Speakers (Realtek)", 30);

        Assert.Equal(220, OutputDelaySettings.Get(raw, "Headphones (WH-1000XM4)"));
        Assert.Equal(220, OutputDelaySettings.Get(raw, "headphones (wh-1000xm4)"));
        Assert.Equal(30, OutputDelaySettings.Get(raw, "Speakers (Realtek)"));
        Assert.Equal(0, OutputDelaySettings.Get(raw, "Some other device"));
        Assert.Equal(0, OutputDelaySettings.Get(raw, null));

        raw = OutputDelaySettings.Set(raw, "Speakers (Realtek)", 0);
        Assert.Equal(0, OutputDelaySettings.Get(raw, "Speakers (Realtek)"));
        Assert.DoesNotContain("Speakers", raw);
    }

    [Fact]
    public void Settings_SurviveAwkwardNames_AndIgnoreJunk()
    {
        string raw = OutputDelaySettings.Set("", "A=B|C", 150);
        Assert.Equal(150, OutputDelaySettings.Get(raw, "A=B|C"));

        var parsed = OutputDelaySettings.Parse("Good=100|=5|NoNumber=abc|Huge=99999|  |Neg=-20");
        Assert.Equal(100, parsed["Good"]);
        Assert.Equal(OutputDelaySettings.MaxDelayMs, parsed["Huge"]);
        Assert.Equal(0, parsed["Neg"]);
        Assert.False(parsed.ContainsKey("NoNumber"));
    }

    [Fact]
    public void ResolveDeviceKey_UsesTheBackendsNameForTheDefaultDevice()
    {
        var backend = new NamedBackend("Buds Pro (Bluetooth)");
        Assert.Equal("Buds Pro (Bluetooth)", OutputDelaySettings.ResolveDeviceKey("WasapiShared", null, backend));
        Assert.Equal("Chosen", OutputDelaySettings.ResolveDeviceKey("WasapiShared", "Chosen", backend));
    }

    // ── Shown-playhead clock ──────────────────────────────────────────────

    [Theory]
    [InlineData(10.0, 0.0, 0.2, 1.0, true, 9.8)]    // trails the decoder
    [InlineData(10.1, 10.0, 0.2, 1.0, true, 10.0)]  // just resumed/seeked: holds at the anchor
    [InlineData(10.0, 0.0, 0.2, 1.1, true, 9.78)]   // faster playback: more file time per delay
    [InlineData(10.0, 0.0, 0.2, 1.0, false, 10.0)]  // paused: the decoder is the truth
    [InlineData(10.0, 0.0, 0.0, 1.0, true, 10.0)]   // no delay
    [InlineData(10.0, 12.0, 0.2, 1.0, true, 10.0)]  // never ahead of the decoder
    public void Clock_ShowsWhatIsHeard(double decoder, double anchor, double delay, double speed, bool playing, double expected)
    {
        Assert.Equal(expected, OutputDelayClock.DisplaySeconds(decoder, anchor, delay, speed, playing), 6);
    }

    // ── Tap estimator ─────────────────────────────────────────────────────

    [Fact]
    public void Estimator_MeasuresTheDelay_IgnoringWarmUpAndTheOddMiss()
    {
        var est = new TapLatencyEstimator(0.8);
        var rng = new Random(7);
        // Warm-up taps anywhere; then taps 230 ms after each click with ±15 ms jitter and one miss.
        est.AddTap(0.55);
        est.AddTap(1.9);
        for (int beat = 3; beat < 3 + TapLatencyEstimator.RequiredTaps; beat++)
        {
            double jitter = beat == 6 ? 0.21 : (rng.NextDouble() - 0.5) * 0.03;
            est.AddTap(beat * 0.8 + 0.23 + jitter);
        }

        Assert.True(est.HasResult);
        Assert.InRange(est.DelayMs!.Value, 220, 240);
        Assert.True(est.IsTrusted, $"spread {est.SpreadMs}");
    }

    [Fact]
    public void Estimator_EarlyTaps_CountAsEarly_NotAsAlmostAWholeBeatLate()
    {
        var est = new TapLatencyEstimator(0.8);
        for (int beat = 1; beat <= TapLatencyEstimator.WarmupTaps + TapLatencyEstimator.RequiredTaps; beat++)
            est.AddTap(beat * 0.8 - 0.02); // 20 ms before each click (wired output, eager tapper)

        Assert.Equal(0, est.DelayMs); // clamped: a delay is never negative
    }

    [Fact]
    public void Estimator_UnevenTaps_AreFlaggedAsUntrusted_AndNoResultBeforeEnoughTaps()
    {
        var est = new TapLatencyEstimator(0.8);
        for (int i = 0; i < TapLatencyEstimator.WarmupTaps + TapLatencyEstimator.RequiredTaps - 1; i++)
            est.AddTap(i * 0.8 + 0.2);
        Assert.False(est.HasResult);
        Assert.Null(est.DelayMs);

        est.Reset();
        double[] offsets = { 0.05, 0.35, 0.1, 0.4, 0.15, 0.45, 0.02, 0.38, 0.2, 0.5 };
        for (int i = 0; i < offsets.Length; i++) est.AddTap(i * 0.8 + offsets[i]);
        Assert.True(est.HasResult);
        Assert.False(est.IsTrusted);
    }

    // ── Click track ───────────────────────────────────────────────────────

    [Fact]
    public void ClickTrack_ClicksOncePerPeriod_AndCountsItsClock()
    {
        var clicks = new ClickTrackSampleProvider(8000, 0.5);
        var buf = new float[8000 * 2]; // 1 s stereo
        Assert.Equal(buf.Length, clicks.Read(buf, 0, buf.Length));
        Assert.Equal(1.0, clicks.ClockSeconds, 6);

        // Sound right after 0 s and 0.5 s, silence in between.
        float Peak(double from, double to) => Enumerable.Range((int)(from * 8000), (int)((to - from) * 8000))
            .Max(f => Math.Abs(buf[2 * f]));
        Assert.True(Peak(0, 0.02) > 0.1f);
        Assert.True(Peak(0.5, 0.52) > 0.1f);
        Assert.Equal(0f, Peak(0.1, 0.45));
        Assert.Equal(buf[2 * 10], buf[2 * 10 + 1]); // both channels
    }

    // ── Settings → Output delay ───────────────────────────────────────────

    [Fact]
    public void Measuring_TapsGiveADelay_UseSavesItForThisDeviceOnly()
    {
        var config = new AppConfig { OutputDelays = "Speakers=40" };
        int saves = 0;
        var clickTrack = new FakeClickTrack();
        using var vm = new OutputDelayViewModel(config, () => { saves++; return true; }, () => "Buds", () => null, () => clickTrack);
        Assert.Equal("Buds", vm.DeviceName);
        Assert.Equal(0, vm.DelayMs);

        vm.MeasureCommand.Execute(null);
        Assert.True(vm.IsMeasuring);
        Assert.True(clickTrack.Started);

        for (int beat = 1; beat <= vm.TotalTaps; beat++)
        {
            clickTrack.ClockSeconds = beat * OutputDelayViewModel.ClickPeriodSeconds + 0.24;
            vm.TapCommand.Execute(null);
        }

        Assert.False(vm.IsMeasuring);
        Assert.True(clickTrack.Stopped); // clicks stop once measured
        Assert.Equal(240, vm.MeasuredDelayMs);
        Assert.Equal("Use 240 ms", vm.UseResultLabel);
        Assert.Contains("240 ms", vm.ResultText);

        vm.UseResultCommand.Execute(null);
        Assert.Equal(240, vm.DelayMs);
        Assert.Equal(1, saves);
        Assert.Equal(240, OutputDelaySettings.Get(config.OutputDelays, "Buds"));
        Assert.Equal(40, OutputDelaySettings.Get(config.OutputDelays, "Speakers"));
        Assert.False(vm.IsPanelOpen);
    }

    [Fact]
    public void Measuring_WhenTheClicksCannotPlay_ShowsWhyAndSavesNothing()
    {
        var config = new AppConfig();
        int saves = 0;
        using var vm = new OutputDelayViewModel(config, () => { saves++; return true; }, () => "Buds", () => null,
            () => new FakeClickTrack { FailToStart = true });

        vm.MeasureCommand.Execute(null);

        Assert.False(vm.IsMeasuring);
        Assert.True(vm.HasError);
        Assert.Contains("Buds", vm.ErrorText);
        Assert.True(vm.IsPanelOpen);
        Assert.Equal(0, saves);

        vm.CancelCommand.Execute(null);
        Assert.False(vm.IsPanelOpen);
    }

    [Fact]
    public void Cancel_StopsTheClicks_AndKeepsTheSavedDelay()
    {
        var config = new AppConfig { OutputDelays = "Buds=180" };
        var clickTrack = new FakeClickTrack();
        using var vm = new OutputDelayViewModel(config, () => true, () => "Buds", () => null, () => clickTrack);
        Assert.Equal(180, vm.DelayMs);

        vm.MeasureCommand.Execute(null);
        vm.TapCommand.Execute(null);
        vm.CancelCommand.Execute(null);

        Assert.True(clickTrack.Stopped);
        Assert.False(vm.IsPanelOpen);
        Assert.Equal(180, vm.DelayMs);
    }

    private sealed class FakeClickTrack : IClickTrackPlayer
    {
        public bool FailToStart;
        public bool Started;
        public bool Stopped;
        public double PeriodSeconds => OutputDelayViewModel.ClickPeriodSeconds;
        public double ClockSeconds { get; set; }
        public void Start()
        {
            if (FailToStart) throw new InvalidOperationException("device busy");
            Started = true;
        }
        public void Stop() => Stopped = true;
        public void Dispose() => Stop();
    }

    private sealed class NamedBackend : IAudioOutputBackend
    {
        private readonly string _defaultName;
        public NamedBackend(string defaultName) => _defaultName = defaultName;
        public string BackendName => "test";
        public NAudio.Wave.IWavePlayer CreateDevice(AudioOutputMode mode, string? deviceName) => throw new NotSupportedException();
        public NAudio.Wave.IWavePlayer CreateSharedDevice(string? deviceName, int latencyMs = 100) => throw new NotSupportedException();
        public NAudio.Wave.IWavePlayer CreateDefaultFallbackDevice(int latencyMs = 100) => throw new NotSupportedException();
        public System.Collections.Generic.IEnumerable<string> GetOutputDeviceNames() => new[] { _defaultName };
        public System.Collections.Generic.IEnumerable<string> GetAsioDriverNames() => Array.Empty<string>();
        public string ResolveOutputDeviceName(AudioOutputMode mode, string? deviceName) => deviceName ?? _defaultName;
    }
}
