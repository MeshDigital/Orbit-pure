using System;
using System.Collections.Generic;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services.Timeline;

namespace SLSKDONET.Services.Audio;

/// <summary>Minimal 3-band EQ interface driven per audio block by <see cref="AutoMixBusSampleProvider"/>.</summary>
internal interface IThreeBandEq
{
    bool Active { get; set; }
    float LowGain { get; set; }
    float MidGain { get; set; }
    float HighGain { get; set; }
    float LowCrossoverHz { get; set; }
    float HighCrossoverHz { get; set; }
}

/// <summary>
/// Represents one deck's audio chain feeding the unified <see cref="AutoMixBusSampleProvider"/> (#600 MX1).
/// </summary>
internal sealed class MixBusDeck
{
    public required ISampleProvider Source { get; init; }
    public required VolumeSampleProvider Gain { get; init; }
    public IThreeBandEq? Eq { get; init; }
    public TransitionFxSampleProvider? Fx { get; init; }
    public Func<double>? GetSpeed { get; init; }
    public Action<double>? SetSpeed { get; init; }
    /// <summary>The speed this deck settles at once a mix into it is done (its own tempo, or the
    /// mix target tempo). Null settles at <see cref="AutoMixBusSampleProvider.TargetPlaybackSpeed"/>.</summary>
    public Func<double>? GetRestSpeed { get; init; }
    /// <summary>File seconds this deck has gained or lost to a nudge since the last call.</summary>
    public Func<double>? TakeNudged { get; init; }
    public float LoudnessGain { get; set; } = 1f;
    /// <summary>Starting file offset in output frames (e.g., when preloaded at a mix-in cue &gt; 0 s).</summary>
    public long InitialFrameOffset { get; set; }
    public Action? PrepareBeforeStart { get; init; }
    public object? Tag { get; init; }
}

/// <summary>
/// Sample-accurate scheduled transition plan executed inside <see cref="AutoMixBusSampleProvider.Read"/> (#600 MX1).
/// </summary>
internal sealed record ScheduledMixTransition
{
    public required MixBusDeck Incoming { get; init; }
    /// <summary>Exact outgoing rendered frame at which the incoming deck's first sample enters the mix.
    /// Only right while the outgoing speed stays the same; <see cref="StartSourceSeconds"/> wins when set.</summary>
    public required long StartFrame { get; init; }
    /// <summary>Where the mix starts in the outgoing file, in that file's own seconds. The bus follows the
    /// deck through the file, so a speed change on the way doesn't move the start.</summary>
    public double? StartSourceSeconds { get; init; }
    /// <summary>Outgoing speed the length was worked out for, when it is a number of its beats. The bus
    /// stretches the mix to the speed the deck really has when it starts.</summary>
    public double? PlannedSpeed { get; init; }
    /// <summary>Duration of the transition in output frames, <see cref="HeldFrames"/> included.</summary>
    public required long DurationFrames { get; init; }
    /// <summary>Frames a loop during the mix keeps the outgoing track on longer.</summary>
    public long HeldFrames { get; init; }
    /// <summary>Optional preset-driven TransitionRegion; null uses equal-power cos/sin crossfade.</summary>
    public TransitionRegion? Region { get; init; }
    public string? PresetName { get; init; }
    public EnhancedMixPlan? Enhanced { get; init; }
    public double DurationSeconds { get; init; }
    public float FilterStartHz { get; init; } = 20_000f;
    public float FilterEndHz { get; init; } = 300f;
    public bool FilterSweepRising { get; init; }
    public double BeatDurationSeconds { get; init; } = 0.5;
}

/// <summary>
/// Unified single-output stereo float mixer for Library Auto-Mix (Epic #596 / MX1 #600).
/// <para>
/// Both outgoing and incoming decks feed this single <see cref="ISampleProvider"/>, which owns the
/// one audio output device. Incoming deck start is scheduled on the exact output sample clock
/// (splitting buffers at the exact <see cref="ScheduledMixTransition.StartFrame"/> so the first
/// audible incoming sample lands with 0-sample jitter), and gain/EQ automation from
/// <see cref="TransitionEngine.CalculateAutomation"/> is evaluated per sub-block (&lt;= 10 ms).
/// </para>
/// </summary>
internal sealed class AutoMixBusSampleProvider : ISampleProvider
{
    private const int DefaultSampleRate = 44100;
    private const int Channels = 2;
    /// <summary>Max automation sub-block size (~5.8 ms at 44.1 kHz, strictly &lt;= 10 ms per #600).</summary>
    internal const int MaxBlockFrames = 256;

    private readonly object _gate = new();
    private readonly TransitionEngine _transitionEngine = new();
    private readonly Limiter _limiter;

    private MixBusDeck? _active;
    private ScheduledMixTransition? _scheduled;
    private bool _transitionActive;
    private long _activeRenderedFrames;
    // Where each deck is in its own file. Followed here, at the speed of every block, because the reader
    // itself runs ahead (it is read in chunks) and rendered frames say nothing once the speed has changed.
    private double _activeSourceSeconds;
    private double _incomingSourceSeconds;
    private long _transitionStartFrame;
    private float _masterVolume = 1f;
    private volatile bool _isPaused;
    private float[] _mixScratch = new float[MaxBlockFrames * Channels];
    private double _targetPlaybackSpeed = 1.0;
    private long _speedRampTotalFrames;
    private long _speedRampRemainingFrames;
    // Speed as a share of the rest speed when the glide began, so moving the pitch fader works at once during it.
    private double _speedRampStartRatio = 1.0;

    /// <summary>Seconds of glide per 1 % of tempo, back to a tempo-matched track's rest speed (<see cref="MixBusDeck.GetRestSpeed"/>)
    /// after a mix. Speed and pitch move together, so 6 % (a semitone) needs far longer than 1 % to go unnoticed.</summary>
    internal const double GlideSecondsPerPercent = 8.0;
    internal const double MinGlideSeconds = 16.0;
    internal const double MaxGlideSeconds = 48.0;

    /// <summary>How long the glide from <paramref name="startRatio"/> × rest speed back to rest speed takes.</summary>
    internal static double GlideSeconds(double startRatio) =>
        Math.Clamp(Math.Abs(startRatio - 1) * 100 * GlideSecondsPerPercent, MinGlideSeconds, MaxGlideSeconds);

    /// <summary>True while the playing track glides back to its own tempo.</summary>
    public bool IsGliding
    {
        get { lock (_gate) return _speedRampRemainingFrames > 0; }
    }

    /// <summary>The playing track's rest speed has changed: glide to it, so nobody hears a jump. After a mix this happens by itself.</summary>
    public void GlideToRestSpeed()
    {
        lock (_gate) { if (_active != null && !_transitionActive) StartGlideLocked(_active); }
    }

    /// <summary>User's target playback speed (matches <c>AudioPlayerService.Pitch</c>).</summary>
    public double TargetPlaybackSpeed
    {
        get { lock (_gate) return _targetPlaybackSpeed; }
        set { lock (_gate) _targetPlaybackSpeed = value > 0 ? value : 1.0; }
    }

    /// <summary>Safety ceiling at the end of the live Auto-Mix bus (−1.0 dBFS).</summary>
    internal const float LimiterCeilingDb = -1.0f;

    public WaveFormat WaveFormat { get; }

    public AutoMixBusSampleProvider(int sampleRate = DefaultSampleRate)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, Channels);
        _limiter = new Limiter(thresholdDb: LimiterCeilingDb, sampleRate: sampleRate);
    }

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public float MasterVolume
    {
        get => _masterVolume;
        set
        {
            _masterVolume = Math.Clamp(value, 0f, 1f);
            lock (_gate)
            {
                if (_active != null && !_transitionActive)
                    _active.Gain.Volume = _masterVolume * _active.LoudnessGain;
            }
        }
    }

    public long ActiveRenderedFrames
    {
        get { lock (_gate) return _activeRenderedFrames; }
    }

    public long TransitionStartFrame
    {
        get { lock (_gate) return _transitionStartFrame; }
    }

    public bool IsTransitionActive
    {
        get { lock (_gate) return _transitionActive; }
    }

    public double TransitionProgress
    {
        get
        {
            lock (_gate)
            {
                if (!_transitionActive || _scheduled == null || _scheduled.DurationFrames <= 0)
                    return 0;
                return Math.Clamp((_activeRenderedFrames - _transitionStartFrame) / (double)_scheduled.DurationFrames, 0.0, 1.0);
            }
        }
    }

    public event Action<ScheduledMixTransition>? TransitionStarted;
    public event Action<MixBusDeck, MixBusDeck>? TransitionCompleted;
    public event Action<MixBusDeck>? ActiveDeckEnded;

    /// <summary>Adapts any input provider to the bus's stereo float format so one output device handles all tracks.</summary>
    public ISampleProvider AdaptToBusFormat(ISampleProvider source)
    {
        ISampleProvider adapted = source;
        if (adapted.WaveFormat.Channels == 1)
            adapted = new MonoToStereoSampleProvider(adapted);
        if (adapted.WaveFormat.SampleRate != WaveFormat.SampleRate)
            adapted = OffsetSafeResampler.Create(adapted, WaveFormat.SampleRate);
        return adapted;
    }

    public void SetActiveDeck(MixBusDeck? deck, long initialRenderedFrames = 0)
    {
        lock (_gate)
        {
            _active?.Fx?.Reset();
            _active = deck;
            _scheduled = null;
            _transitionActive = false;
            _speedRampRemainingFrames = 0;
            _activeRenderedFrames = Math.Max(0, initialRenderedFrames);
            _activeSourceSeconds = SourceSecondsLocked(_active, _activeRenderedFrames);
            if (_active == null)
            {
                _limiter.Reset();
            }
            else
            {
                _active.Gain.Volume = _masterVolume * _active.LoudnessGain;
                if (_active.Eq != null)
                {
                    _active.Eq.Active = false;
                    _active.Eq.LowGain = _active.Eq.MidGain = _active.Eq.HighGain = 1f;
                }
                _active.Fx?.Reset();
            }
        }
    }

    public void SetRenderedFrames(long frames)
    {
        lock (_gate)
        {
            _activeRenderedFrames = Math.Max(0, frames);
            _activeSourceSeconds = SourceSecondsLocked(_active, _activeRenderedFrames);
        }
    }

    private static double SpeedOf(MixBusDeck? deck) => Math.Max(0.01, deck?.GetSpeed?.Invoke() ?? 1.0);

    /// <summary>How much of its file <paramref name="deck"/> plays in <paramref name="frames"/> at its present speed.</summary>
    private double SourceSecondsLocked(MixBusDeck? deck, long frames) => frames * SpeedOf(deck) / WaveFormat.SampleRate;

    private long FramesUntilStartLocked(MixBusDeck active, ScheduledMixTransition plan) =>
        plan.StartSourceSeconds is double start
            ? (long)Math.Round((start - _activeSourceSeconds) / SpeedOf(active) * WaveFormat.SampleRate)
            : plan.StartFrame - _activeRenderedFrames;

    /// <summary>The plan at the speed the outgoing deck really has, so a mix of 16 bars stays 16 bars.</summary>
    private static ScheduledMixTransition AtSpeed(ScheduledMixTransition plan, double speed)
    {
        if (plan.PlannedSpeed is not double planned || planned <= 0 || Math.Abs(planned - speed) < 1e-6) return plan;
        double stretch = planned / speed;
        return plan with
        {
            PlannedSpeed = speed,
            DurationFrames = Math.Max(1, (long)Math.Round(plan.DurationFrames * stretch)),
            HeldFrames = (long)Math.Round(plan.HeldFrames * stretch),
            DurationSeconds = plan.DurationSeconds * stretch,
            BeatDurationSeconds = plan.BeatDurationSeconds * stretch,
        };
    }

    public void ScheduleTransition(ScheduledMixTransition? plan)
    {
        lock (_gate)
        {
            if (_transitionActive) return; // don't replace a transition already in flight
            _scheduled = plan;
        }
    }

    public void CancelScheduledTransition()
    {
        lock (_gate)
        {
            _scheduled?.Incoming.Fx?.Reset();
            _scheduled = null;
            // Preloading the next track cancels what was planned before it. That must not stop the glide back:
            // the track then stayed at the previous one's tempo. A mix cut short did pause its glide.
            if (_transitionActive && _active != null) StartGlideLocked(_active);
            _transitionActive = false;
            if (_active == null)
            {
                _limiter.Reset();
            }
            else
            {
                _active.Gain.Volume = _masterVolume * _active.LoudnessGain;
                if (_active.Eq != null) _active.Eq.Active = false;
                _active.Fx?.Reset();
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int totalFramesRequested = count / Channels;
        if (totalFramesRequested <= 0) return 0;

        // Silence goes through AsSpan, never Array.Clear: the output device passes a byte[] typed as
        // float[] (SampleToWaveProvider), and Array.Clear then clears only a quarter of it, so the
        // last block looped as a robot sound for as long as a seek kept the bus paused.
        if (_isPaused)
        {
            buffer.AsSpan(offset, totalFramesRequested * Channels).Clear();
            return totalFramesRequested * Channels;
        }

        int framesWritten = 0;

        while (framesWritten < totalFramesRequested)
        {
            ScheduledMixTransition? startedEvent = null;
            (MixBusDeck Outgoing, MixBusDeck Incoming)? completedEvent = null;
            MixBusDeck? endedEvent = null;

            int remainingFrames = totalFramesRequested - framesWritten;
            int blockFrames = Math.Min(remainingFrames, MaxBlockFrames);
            int writeOffset = offset + (framesWritten * Channels);

            lock (_gate)
            {
                if (_active == null)
                {
                    buffer.AsSpan(writeOffset, blockFrames * Channels).Clear();
                    framesWritten += blockFrames;
                    continue;
                }

                // Sample-accurate split: if a transition is scheduled inside this block, render ONLY
                // up to StartFrame first so the incoming deck starts on the EXACT scheduled sample.
                if (!_transitionActive && _scheduled != null)
                {
                    long framesUntilStart = FramesUntilStartLocked(_active, _scheduled);
                    if (framesUntilStart > 0)
                    {
                        if (framesUntilStart < blockFrames)
                            blockFrames = (int)framesUntilStart;
                    }
                    else
                    {
                        // Exact start reached: activate transition now.
                        _scheduled = AtSpeed(_scheduled, SpeedOf(_active));
                        _transitionActive = true;
                        _transitionStartFrame = _activeRenderedFrames;
                        _speedRampRemainingFrames = 0;
                        _scheduled.Incoming.PrepareBeforeStart?.Invoke();
                        _incomingSourceSeconds = SourceSecondsLocked(_scheduled.Incoming, Math.Max(0, _scheduled.Incoming.InitialFrameOffset));
                        ConfigureTransitionStagesLocked(_active, _scheduled);
                        startedEvent = _scheduled;
                    }
                }

                if (_transitionActive && _scheduled != null)
                {
                    long elapsedFrames = _activeRenderedFrames - _transitionStartFrame;
                    long remainingTransitionFrames = _scheduled.DurationFrames - elapsedFrames;
                    if (remainingTransitionFrames <= 0)
                    {
                        completedEvent = FinishTransitionLocked();
                        // Continue loop without advancing framesWritten so incoming fills the remaining buffer.
                    }
                    else
                    {
                        if (remainingTransitionFrames < blockFrames)
                            blockFrames = (int)remainingTransitionFrames;

                        double progress = _scheduled.DurationFrames > 0
                            ? Math.Clamp(elapsedFrames / (double)_scheduled.DurationFrames, 0.0, 1.0)
                            : 1.0;

                        var (outProgress, inProgress) = Progress(_scheduled, progress);
                        ApplyBlockAutomation(_active, _scheduled.Incoming, _scheduled.Region, outProgress, inProgress);
                        if (_scheduled.Enhanced is { } enhanced)
                            // The plan's seconds are the outgoing file's; pitch and "Mix now" change how long the
                            // window really takes, so follow its progress like the base shape does.
                            ApplyEnhancedAutomation(_active, _scheduled.Incoming, enhanced, inProgress * enhanced.Primary.DurationSeconds);

                        int samplesToRead = blockFrames * Channels;
                        EnsureScratch(samplesToRead);

                        int outRead = _active.Source.Read(buffer, writeOffset, samplesToRead);
                        if (outRead < samplesToRead)
                            buffer.AsSpan(writeOffset + outRead, samplesToRead - outRead).Clear();

                        int inRead = _scheduled.Incoming.Source.Read(_mixScratch, 0, samplesToRead);
                        for (int i = 0; i < inRead; i++)
                            buffer[writeOffset + i] += _mixScratch[i];

                        int framesProduced = Math.Max(outRead, inRead) / Channels;
                        if (framesProduced <= 0)
                        {
                            completedEvent = FinishTransitionLocked();
                        }
                        else
                        {
                            _activeRenderedFrames += framesProduced;
                            _activeSourceSeconds += SourceSecondsLocked(_active, outRead / Channels);
                            _incomingSourceSeconds += SourceSecondsLocked(_scheduled.Incoming, inRead / Channels)
                                + (_scheduled.Incoming.TakeNudged?.Invoke() ?? 0);
                            framesWritten += framesProduced;

                            // Outgoing ran out mid-transition OR transition reached its end sample.
                            if (outRead < samplesToRead || (_activeRenderedFrames - _transitionStartFrame) >= _scheduled.DurationFrames)
                            {
                                completedEvent = FinishTransitionLocked();
                            }
                        }
                    }
                }
                else
                {
                    AdvanceSpeedRampLocked(_active, blockFrames);

                    int samplesToRead = blockFrames * Channels;
                    int read = _active.Source.Read(buffer, writeOffset, samplesToRead);
                    _activeSourceSeconds += SourceSecondsLocked(_active, read / Channels)
                        + (_active.TakeNudged?.Invoke() ?? 0); // the end of a nudge made just before the mix was over
                    if (read < samplesToRead)
                    {
                        buffer.AsSpan(writeOffset + read, samplesToRead - read).Clear();
                        _activeRenderedFrames += read / Channels;
                        framesWritten += blockFrames;
                        endedEvent = _active;
                        _active = null;
                    }
                    else
                    {
                        _activeRenderedFrames += blockFrames;
                        framesWritten += blockFrames;
                    }
                }
            }

            // Fire notifications outside the audio lock to avoid deadlocks or lock-order inversions.
            if (startedEvent != null) TransitionStarted?.Invoke(startedEvent);
            if (completedEvent is { } comp) TransitionCompleted?.Invoke(comp.Outgoing, comp.Incoming);
            if (endedEvent != null) ActiveDeckEnded?.Invoke(endedEvent);
        }

        int samplesWritten = framesWritten * Channels;
        if (samplesWritten > 0)
            _limiter.Process(buffer, offset, samplesWritten);
        return samplesWritten;
    }

    private void ConfigureTransitionStagesLocked(MixBusDeck outgoing, ScheduledMixTransition plan)
    {
        var region = plan.Region;
        bool useEq = region != null;
        if (outgoing.Eq != null)
        {
            if (region != null)
            {
                outgoing.Eq.LowCrossoverHz = Math.Clamp(region.EqConfig.LowCrossover, 40f, 1000f);
                outgoing.Eq.HighCrossoverHz = Math.Clamp(region.EqConfig.HighCrossover, 1200f, 12000f);
            }
            outgoing.Eq.Active = useEq;
        }
        if (plan.Incoming.Eq != null)
        {
            if (region != null)
            {
                plan.Incoming.Eq.LowCrossoverHz = Math.Clamp(region.EqConfig.LowCrossover, 40f, 1000f);
                plan.Incoming.Eq.HighCrossoverHz = Math.Clamp(region.EqConfig.HighCrossover, 1200f, 12000f);
            }
            plan.Incoming.Eq.Active = useEq;
        }

        outgoing.Fx?.Reset();
        plan.Incoming.Fx?.Reset();

        if (region == null) return;

        if (region.Type == TransitionType.EchoOut && outgoing.Fx != null)
        {
            int delayFrames = Math.Max(1, (int)Math.Round(plan.BeatDurationSeconds * WaveFormat.SampleRate));
            outgoing.Fx.ConfigureEchoOut(delayFrames, region.EchoDecayFactor);
        }
        else if (region.Type == TransitionType.FilterSweep)
        {
            if (plan.FilterSweepRising && plan.Incoming.Fx != null)
            {
                plan.Incoming.Fx.ConfigureFilterSweep(highPass: true, plan.FilterStartHz, plan.FilterEndHz);
            }
            else if (outgoing.Fx != null)
            {
                outgoing.Fx.ConfigureFilterSweep(highPass: false, plan.FilterStartHz, plan.FilterEndHz);
            }
        }
    }

    private double RestSpeedLocked(MixBusDeck deck)
    {
        double rest = deck.GetRestSpeed?.Invoke() ?? _targetPlaybackSpeed;
        return rest > 0 ? rest : _targetPlaybackSpeed;
    }

    private void AdvanceSpeedRampLocked(MixBusDeck active, int blockFrames)
    {
        if (_speedRampRemainingFrames <= 0 || active.SetSpeed == null || _speedRampTotalFrames <= 0)
            return;

        double rest = RestSpeedLocked(active);
        _speedRampRemainingFrames = Math.Max(0, _speedRampRemainingFrames - blockFrames);
        if (_speedRampRemainingFrames == 0)
        {
            active.SetSpeed(rest);
            return;
        }

        double progress = 1.0 - (_speedRampRemainingFrames / (double)_speedRampTotalFrames);
        double eased = progress * progress * (3 - (2 * progress)); // starts and ends gently
        active.SetSpeed(rest * (_speedRampStartRatio + ((1 - _speedRampStartRatio) * eased)));
    }

    private void StartGlideLocked(MixBusDeck deck)
    {
        _speedRampRemainingFrames = 0;
        if (deck.GetSpeed == null || deck.SetSpeed == null) return;
        double ratio = deck.GetSpeed() / RestSpeedLocked(deck);
        if (Math.Abs(ratio - 1) <= 1e-4) return;
        _speedRampStartRatio = ratio;
        _speedRampTotalFrames = Math.Max(1L, (long)Math.Round(GlideSeconds(ratio) * WaveFormat.SampleRate));
        _speedRampRemainingFrames = _speedRampTotalFrames;
    }

    private (MixBusDeck Outgoing, MixBusDeck Incoming) FinishTransitionLocked()
    {
        var outgoing = _active!;
        var incoming = _scheduled!.Incoming;
        long incomingFramesRendered = Math.Max(0, _activeRenderedFrames - _transitionStartFrame);

        if (outgoing.Eq != null) outgoing.Eq.Active = false;
        outgoing.Fx?.Reset();
        if (incoming.Eq != null)
        {
            incoming.Eq.Active = false;
            incoming.Eq.LowGain = incoming.Eq.MidGain = incoming.Eq.HighGain = 1f;
        }
        incoming.Fx?.Reset();
        incoming.Gain.Volume = _masterVolume * incoming.LoudnessGain;

        StartGlideLocked(incoming);

        _active = incoming;
        _scheduled = null;
        _transitionActive = false;
        _activeRenderedFrames = Math.Max(0, incoming.InitialFrameOffset) + incomingFramesRendered;
        _activeSourceSeconds = _incomingSourceSeconds;

        return (outgoing, incoming);
    }

    /// <summary>
    /// How far each track is through its fades at <paramref name="t"/> (0–1 of the whole mix). A loop makes the
    /// mix longer. With a cue-timed shape the incoming track and the bass swap keep their moment, so the drops
    /// stay together; the outgoing track waits where its fade begins and fades once the extra time is over.
    /// Other shapes simply take longer.
    /// </summary>
    internal static (double Outgoing, double Incoming) Progress(ScheduledMixTransition plan, double t)
    {
        if (plan.HeldFrames <= 0 || plan.HeldFrames >= plan.DurationFrames || plan.Region?.EqConfig.DjShape is not { } shape) return (t, t);
        double held = plan.HeldFrames / (double)plan.DurationFrames, own = 1 - held;
        double fade = Math.Clamp(shape.OutgoingFadeStart, 0, 1) * own;
        double outgoing = t < fade ? t : t < fade + held ? fade : t - held;
        return (Math.Min(1, outgoing / own), Math.Min(1, t / own));
    }

    private void ApplyBlockAutomation(MixBusDeck outgoing, MixBusDeck incoming, TransitionRegion? region, double t, double incomingT)
    {
        if (region != null)
        {
            long samplePos = region.StartSample + (long)Math.Round(t * (region.EndSample - region.StartSample));
            var auto = _transitionEngine.CalculateAutomation(region, samplePos);
            if (incomingT != t)
            {
                // Everything but the outgoing fader follows the incoming track: the bass changes hands for both at once.
                float outgoingGain = auto.OutgoingGain;
                auto = _transitionEngine.CalculateAutomation(region,
                    region.StartSample + (long)Math.Round(incomingT * (region.EndSample - region.StartSample)));
                auto.OutgoingGain = outgoingGain;
            }

            bool hasRealEcho = region.Type == TransitionType.EchoOut && outgoing.Fx?.Mode == TransitionFxMode.EchoOut;
            bool hasRealFilterOut = region.Type == TransitionType.FilterSweep && outgoing.Fx?.Mode == TransitionFxMode.FilterSweepLowPass;
            bool hasRealFilterIn = region.Type == TransitionType.FilterSweep && incoming.Fx?.Mode == TransitionFxMode.FilterSweepHighPass;

            if (hasRealEcho)
            {
                // Real delay line provides the echo tail; fade dry+wet level smoothly instead of scalloping.
                outgoing.Fx!.Progress = (float)t;
                outgoing.Gain.Volume = _masterVolume * outgoing.LoudnessGain * (float)(1.0 - t);
                incoming.Gain.Volume = _masterVolume * incoming.LoudnessGain * (float)t;
            }
            else if (hasRealFilterOut || hasRealFilterIn)
            {
                if (hasRealFilterOut) outgoing.Fx!.Progress = (float)t;
                if (hasRealFilterIn) incoming.Fx!.Progress = (float)t;
                outgoing.Gain.Volume = _masterVolume * outgoing.LoudnessGain * (float)(1.0 - t);
                incoming.Gain.Volume = _masterVolume * incoming.LoudnessGain * (float)t;
                if (outgoing.Eq != null) outgoing.Eq.LowGain = outgoing.Eq.MidGain = outgoing.Eq.HighGain = 1f;
                if (incoming.Eq != null) incoming.Eq.LowGain = incoming.Eq.MidGain = incoming.Eq.HighGain = 1f;
            }
            else
            {
                outgoing.Gain.Volume = _masterVolume * outgoing.LoudnessGain * auto.OutgoingGain;
                incoming.Gain.Volume = _masterVolume * incoming.LoudnessGain * auto.IncomingGain;

                if (outgoing.Eq != null)
                {
                    outgoing.Eq.LowGain = auto.OutgoingLowGain;
                    outgoing.Eq.MidGain = auto.OutgoingMidGain;
                    outgoing.Eq.HighGain = auto.OutgoingHighGain;
                }
                if (incoming.Eq != null)
                {
                    incoming.Eq.LowGain = auto.IncomingLowGain;
                    incoming.Eq.MidGain = auto.IncomingMidGain;
                    incoming.Eq.HighGain = auto.IncomingHighGain;
                }
            }
        }
        else
        {
            // Equal-power crossfade keeps perceived loudness constant for uncorrelated tracks;
            // the -1 dBFS brickwall limiter at the end of Read() catches any coincident peaks.
            outgoing.Gain.Volume = (float)(_masterVolume * outgoing.LoudnessGain * Math.Cos(t * Math.PI / 2.0));
            incoming.Gain.Volume = (float)(_masterVolume * incoming.LoudnessGain * Math.Sin(t * Math.PI / 2.0));
        }
    }

    /// <summary>Executes planned bass ownership and vocal ducks after the base transition shape.</summary>
    private static void ApplyEnhancedAutomation(
        MixBusDeck outgoing, MixBusDeck incoming, EnhancedMixPlan plan, double timeSeconds)
    {
        ApplyEnhancedAutomation(outgoing, EnhancedMixDeck.Current, plan, timeSeconds);
        ApplyEnhancedAutomation(incoming, EnhancedMixDeck.Incoming, plan, timeSeconds);
    }

    private static void ApplyEnhancedAutomation(MixBusDeck deck, EnhancedMixDeck role, EnhancedMixPlan plan, double timeSeconds)
    {
        if (deck.Eq == null) return;
        deck.Eq.LowGain = (float)(ValueAt(plan.Automation, role, MixAutomationBand.LowEq, timeSeconds, deck.Eq.LowGain) ?? deck.Eq.LowGain);
        deck.Eq.MidGain = (float)(ValueAt(plan.Automation, role, MixAutomationBand.MidEq, timeSeconds, deck.Eq.MidGain) ?? deck.Eq.MidGain);
        deck.Eq.HighGain = (float)(ValueAt(plan.Automation, role, MixAutomationBand.HighEq, timeSeconds, deck.Eq.HighGain) ?? deck.Eq.HighGain);
    }

    internal static double? ValueAt(IReadOnlyList<MixAutomationEvent> events, EnhancedMixDeck deck,
        MixAutomationBand band, double timeSeconds, double current)
    {
        MixAutomationEvent? latest = null, prior = null;
        for (int i = 0; i < events.Count; i++) // audio thread: no enumerator allocation
        {
            var e = events[i];
            if (e.Deck != deck || e.Band != band || e.TimeSeconds > timeSeconds + 1e-9) continue;
            if (latest is null || e.TimeSeconds >= latest.TimeSeconds)
            {
                if (latest is not null && e.TimeSeconds > latest.TimeSeconds) prior = latest;
                latest = e;
            }
        }
        if (latest is null) return null;
        if (latest.RampSeconds <= 0 || timeSeconds >= latest.TimeSeconds + latest.RampSeconds) return latest.Value;
        double from = prior?.Value ?? current;
        double u = Math.Clamp((timeSeconds - latest.TimeSeconds) / latest.RampSeconds, 0, 1);
        return from + (latest.Value - from) * u;
    }

    private void EnsureScratch(int samples)
    {
        if (_mixScratch.Length < samples)
            _mixScratch = new float[samples];
    }

    /// <summary>Points in the curves of <see cref="SampleShape"/> (even spacing, both ends included).</summary>
    internal const int ShapePoints = 129;

    /// <summary>
    /// What <paramref name="plan"/> does to both decks, for drawing. Runs this bus's own automation on
    /// two silent decks instead of repeating its formulas: echo-out and the filter sweeps play other
    /// fades than <see cref="TransitionEngine"/> returns, and enhanced plans move the bass afterwards.
    /// Allocates; never call it on the audio thread.
    /// </summary>
    public static MixShape SampleShape(ScheduledMixTransition plan)
    {
        const int probeRate = 8000;
        var bus = new AutoMixBusSampleProvider(probeRate);
        var outgoing = SilentDeck(bus.WaveFormat);
        var incoming = SilentDeck(bus.WaveFormat);
        // The echo's delay line isn't heard here, so keep its buffer tiny.
        bus.ConfigureTransitionStagesLocked(outgoing, new ScheduledMixTransition
        {
            Incoming = incoming, StartFrame = 0, DurationFrames = 1, Region = plan.Region,
            FilterStartHz = plan.FilterStartHz, FilterEndHz = plan.FilterEndHz,
            FilterSweepRising = plan.FilterSweepRising, BeatDurationSeconds = 0.001,
        });

        void MoveTo(double t)
        {
            var (outProgress, inProgress) = Progress(plan, t);
            bus.ApplyBlockAutomation(outgoing, incoming, plan.Region, outProgress, inProgress);
            if (plan.Enhanced is { } enhanced)
                ApplyEnhancedAutomation(outgoing, incoming, enhanced, inProgress * enhanced.Primary.DurationSeconds);
        }

        var outGain = new float[ShapePoints];
        var inGain = new float[ShapePoints];
        for (int i = 0; i < ShapePoints; i++)
        {
            MoveTo(i / (double)(ShapePoints - 1));
            outGain[i] = outgoing.Gain.Volume;
            inGain[i] = incoming.Gain.Volume;
        }

        var handovers = new List<MixHandover>();
        // Who has more of something at t: +1 outgoing, -1 incoming, 0 neither.
        int Leader(double t, Func<MixBusDeck, float> level)
        {
            MoveTo(t);
            float d = level(outgoing) - level(incoming);
            return d > 1e-4f ? 1 : d < -1e-4f ? -1 : 0;
        }
        IEnumerable<(double Share, int To)> Changes(Func<MixBusDeck, float> level)
        {
            int leader = Leader(0, level);
            for (int i = 1; i < ShapePoints; i++)
            {
                double hi = i / (double)(ShapePoints - 1);
                int now = Leader(hi, level);
                if (now == 0 || now == leader) continue;
                if (leader == 0) { leader = now; continue; }
                double lo = (i - 1) / (double)(ShapePoints - 1);
                for (int k = 0; k < 24; k++)
                {
                    double mid = (lo + hi) / 2;
                    if (Leader(mid, level) == now) hi = mid; else lo = mid;
                }
                leader = now;
                yield return (hi, now);
            }
        }

        if (plan.Region is { Type: TransitionType.Cut })
        {
            foreach (var (share, _) in Changes(d => d.Gain.Volume)) handovers.Add(new MixHandover(share, "Cut"));
        }
        else if (outgoing.Eq!.Active)
        {
            var crossed = new List<string>();
            double crossedAt = 0.5;
            foreach (var (share, to) in Changes(d => d.Eq!.LowGain))
            {
                // A swap is over within a beat or so; a cross takes the whole window.
                MoveTo(Math.Max(0, share - 0.02));
                float before = outgoing.Eq.LowGain;
                MoveTo(Math.Min(1, share + 0.02));
                bool swap = Math.Abs(before - outgoing.Eq.LowGain) > 0.25f;
                if (swap || plan.Enhanced != null) handovers.Add(new MixHandover(share, to < 0 ? "Bass swap" : "Bass back"));
                else { crossed.Add("low"); crossedAt = share; }
            }
            if (plan.Enhanced == null) // its mid/high moves are vocal ducks, not handovers
            {
                foreach (var (share, _) in Changes(d => d.Eq!.MidGain)) { crossed.Add("mid"); crossedAt = share; }
                foreach (var (share, _) in Changes(d => d.Eq!.HighGain)) { crossed.Add("high"); crossedAt = share; }
            }
            if (crossed.Count > 0) handovers.Add(new MixHandover(crossedAt, "EQ " + string.Join("/", crossed) + " cross"));
        }
        handovers.Sort((a, b) => a.Share.CompareTo(b.Share));
        return new MixShape(outGain, inGain, handovers);
    }

    private static MixBusDeck SilentDeck(WaveFormat format)
    {
        var fx = new TransitionFxSampleProvider(new SilenceProvider(format).ToSampleProvider());
        return new MixBusDeck { Source = fx, Gain = new VolumeSampleProvider(fx), Eq = new EqLevels(), Fx = fx };
    }

    /// <summary>EQ knobs without a filter, for <see cref="SampleShape"/>.</summary>
    private sealed class EqLevels : IThreeBandEq
    {
        public bool Active { get; set; }
        public float LowGain { get; set; } = 1f;
        public float MidGain { get; set; } = 1f;
        public float HighGain { get; set; } = 1f;
        public float LowCrossoverHz { get; set; }
        public float HighCrossoverHz { get; set; }
    }

    /// <summary>Builds a <see cref="TransitionRegion"/> from a saved/planned <see cref="TransitionModel"/>.</summary>
    public static TransitionRegion BuildRegion(TransitionModel model, long durationFrames) => new()
    {
        StartSample = 0,
        EndSample = Math.Max(1, durationFrames),
        Type = model.Type.ToAutomationType(),
        Curve = TransitionCurve.SCurve,
        WaveDuckDepth = model.WaveDuckDepth,
        EchoDecayFactor = model.EchoDecayFactor,
        EqConfig = new EqBandSwapConfig
        {
            SwapLow = model.EqSwapLow,
            SwapMid = model.EqSwapMid,
            SwapHigh = model.EqSwapHigh,
            LowCrossover = model.EqLowCrossoverHz,
            HighCrossover = model.EqHighCrossoverHz,
            HardLowSwap = model.EqHardLowSwap,
            HardLowSwapAtEnd = model.EqHardLowSwapAtEnd,
            HardLowSwapPoint = model.EqHardLowSwapPoint,
            DropHandoverShape = model.EqDropHandoverShape,
            DjShape = model.EqDjShape,
        },
    };
}
