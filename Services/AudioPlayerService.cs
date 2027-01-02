using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Timers;
using SLSKDONET.Configuration;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;

namespace SLSKDONET.Services
{
    public class AudioPlayerService : IAudioPlayerService, IDisposable
    {
        private readonly AppConfig _config;

        /// <summary>
        /// One decoded/opened audio stream + its output device. Two decks let the engine have
        /// the next track already open and ready (preloaded) while the current one is still
        /// playing, which is what makes gapless transitions and crossfading possible.
        /// </summary>
        public string? LoadedFilePath
        {
            get { lock (_deckLock) return _current is { IsDisposed: false } d && !string.IsNullOrEmpty(d.SourcePath) ? d.SourcePath : null; }
        }

        private class Deck : IDisposable
        {
            public AudioFileReader? AudioFile;
            public IWavePlayer? Output;
            public MeteringSampleProvider? Metering;
            public MixBusDeck? BusDeck;
            public VariSpeedSampleProvider? VariSpeed;
            /// <summary>Holds this deck in a loop around the mix out of it. Pass-through without one.</summary>
            public SLSKDONET.Services.Audio.HoldLoopSampleProvider? Hold;
            /// <summary>Where this deck is in its file; goes round with a loop, where the reader itself waits.</summary>
            public double PlayedSeconds => Hold?.PlayedSeconds ?? TrackSeconds;
            /// <summary>Where the mix that brought this track in ended, in its own seconds; null once it was seeked.
            /// The mix out of it can't start before.</summary>
            public double? MixedInUntil;
            public double TrackSeconds => Hold?.TrackSeconds ?? AudioFile?.CurrentTime.TotalSeconds ?? 0;
            public ThreeBandGainProvider? Eq;
            public TransitionFxSampleProvider? Fx;
            /// <summary>Optional metronome click mixed in before the gain stage (Cue Forge audition).
            /// A pass-through when disabled, so it is always in the chain.</summary>
            public SLSKDONET.Services.Audio.MetronomeSampleProvider? Metronome;
            /// <summary>In-process gain stage for master volume/crossfade/loudness automation.
            /// Deliberately NOT <see cref="IWavePlayer.Volume"/> — on WASAPI that setter writes
            /// through to the OS-level per-app session volume (the same control behind the
            /// Windows Volume Mixer slider for this process), not an internal signal multiply.
            /// Driving that ~20x/sec from the crossfade timer was a real bug: it round-trips
            /// through the Windows Audio Session API on every tick, and any dropped/out-of-order
            /// update (process suspend, COM call failure, a deck disposed mid-write) leaves the
            /// OS-visible session sitting at whatever the last write was — reported as "audio
            /// gets muted in Windows". <see cref="Output"/>'s own Volume is pinned to 1.0 once at
            /// creation and never touched again; all real gain changes go through this instead.</summary>
            public NAudio.Wave.SampleProviders.VolumeSampleProvider? Gain;
            /// <summary>Linear gain applied on top of the master volume: mix headroom and loudness normalisation (<see cref="ComputeDeckGain"/>).</summary>
            public float LoudnessGain = 1f;

            /// <summary>Mix-saved transition to apply to the crossfade into this deck (set via
            /// PreloadNext), or null to fall back to the legacy fixed CrossfadeSeconds/curve.</summary>
            public SLSKDONET.Models.Timeline.TransitionModel? PendingTransition;
            public double PendingTransitionBpm = 128.0;

            /// <summary>This file's analysed BPM, when known. With the mix target tempo on, decides
            /// the speed the deck rests at (see AudioPlayerService.RestSpeed).</summary>
            public double? FileBpm;

            /// <summary>This file's beats, when Sync has asked for them.</summary>
            public SyncGrid? Grid;

            /// <summary>Display name of the preset behind <see cref="PendingTransition"/> (e.g.
            /// "Wave") — carried purely for UI visibility (CrossfadeStartedEventArgs.PresetName),
            /// not consulted by the DSP itself.</summary>
            public string? PendingTransitionPresetName;
            public EnhancedMixPlan? PendingEnhancedPlan;

            /// <summary>Absolute position (seconds) into the OUTGOING (currently-playing) deck
            /// where the crossfade into this deck should begin — the analysis-suggested or saved
            /// mix-out point, not "duration minus crossfade length". Null falls back to legacy
            /// countdown-from-end behavior.</summary>
            public double? PendingSourceTriggerSeconds;

            /// <summary>Position (seconds) this deck's own file should be seeked to on load — the
            /// analysis-suggested or saved mix-in point (may skip a low-energy intro straight to
            /// the first drop). Null means start at 0 as usual.</summary>
            public double? PendingTargetTriggerSeconds;

            /// <summary>The correction by ear for the mix into this deck.</summary>
            public SLSKDONET.Services.Audio.MixNudge? Nudge;
            /// <summary>"Mix now" waits for the next bar; planning the mix again would take that away.</summary>
            public bool MixNowArmed;

            /// <summary>File BPM of the OUTGOING track for this pending transition (the incoming
            /// file BPM is <see cref="PendingTransitionBpm"/>). With both known, the incoming deck is
            /// tempo-matched when the mix starts and transition lengths follow the outgoing beat.</summary>
            public double? PendingSourceBpm;

            /// <summary>File this deck plays (for <see cref="SLSKDONET.Services.Audio.ExactSeek"/>).</summary>
            public string FilePath = string.Empty;
            /// <summary>The file that was asked for. <see cref="FilePath"/> is its decoded copy when Windows can't read it.</summary>
            public string SourcePath = string.Empty;

            /// <summary>Background exact seek in flight (Media Foundation formats decode forward to
            /// the target, ~70–300 ms). The deck must not start playing until it finishes.</summary>
            public System.Threading.Tasks.Task? SeekTask;

            /// <summary>Live-seek hand-off (see the Position setter): latest target not yet applied,
            /// and whether a worker is draining it. Guarded by <see cref="SeekLock"/>.</summary>
            public readonly object SeekLock = new();
            public double? RequestedSeekSeconds;
            public bool SeekWorkerRunning;

            /// <summary>File position (seconds) this deck last started, resumed or was seeked from.
            /// The shown playhead holds here until that sound has come out of a delayed (Bluetooth)
            /// output — see <see cref="SLSKDONET.Services.Audio.OutputDelayClock"/>.</summary>
            public double DisplayAnchorSeconds;

            /// <summary>Marks "playback (re)starts from here" for the output-delay playhead.</summary>
            public void AnchorDisplayHere() => DisplayAnchorSeconds = PlayedSeconds;

            /// <summary>Set by <see cref="Dispose"/> before the output is stopped. WASAPI raises
            /// <c>PlaybackStopped</c> synchronously from <c>Stop()</c> (verified on NAudio 2.2.1,
            /// shared + event-sync), i.e. while this deck may still be the service's <c>_current</c>.
            /// The output's PlaybackStopped handler must ignore a deck that is being torn down on
            /// purpose, or it mistakes a track change for a natural end-of-track and starts the
            /// preloaded deck (see AudioPlayerService.PromoteNextDeck).</summary>
            public volatile bool IsDisposed;

            /// <summary>Told the owning service to drop this deck from its live set.</summary>
            public Action<Deck>? OnDisposed;

            /// <summary>Blocks until a pending background seek is done (normally long finished —
            /// preload happens minutes before the crossfade). Bounded so playback can never hang.</summary>
            public void WaitForSeek()
            {
                try
                {
                    SeekTask?.Wait(TimeSpan.FromSeconds(3));
                }
                catch (Exception ex)
                {
                    Serilog.Log.Debug(ex, "[AudioPlayerService] Background seek wait failed for {File}; continuing from current position", FilePath);
                }
            }

            /// <summary>Test seam: replaces <see cref="SLSKDONET.Services.Audio.ExactSeek.Seek"/> so
            /// tests can simulate a slow decode-forward seek racing with <see cref="Dispose"/>.</summary>
            internal Action<AudioFileReader, string, double>? SeekAction;

            /// <summary>Seeks this (not yet playing) deck exactly to <paramref name="seconds"/> in the background.</summary>
            public void SeekInBackground(double seconds)
            {
                var file = AudioFile;
                if (IsDisposed || file == null) return;
                bool useBackground = SeekAction != null || SLSKDONET.Services.Audio.ExactSeek.NeedsDecodeForward(FilePath);
                if (!useBackground)
                {
                    WaitForSeek();
                    if (IsDisposed) return;
                    file.CurrentTime = TimeSpan.FromSeconds(seconds);
                    Hold?.Reset();
                    MixedInUntil = null;
                    VariSpeed?.Reset();
                    Metronome?.Seek(seconds);
                    return;
                }
                var previous = SeekTask;
                var seekFn = SeekAction ?? SLSKDONET.Services.Audio.ExactSeek.Seek;
                SeekTask = System.Threading.Tasks.Task.Run(async () =>
                {
                    if (previous != null)
                    {
                        try { await previous; }
                        catch (Exception ex) { Serilog.Log.Warning(ex, "[AudioPlayerService] Previous seek task failed"); }
                    }
                    if (IsDisposed) return;
                    try
                    {
                        seekFn(file, FilePath, seconds);
                        if (IsDisposed) return;
                        Hold?.Reset();
                        MixedInUntil = null;
                        VariSpeed?.Reset();
                        Metronome?.Seek(seconds);
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "[AudioPlayerService] Background exact seek failed for {File}", FilePath);
                    }
                });
            }

            public void Dispose()
            {
                if (IsDisposed) return;
                IsDisposed = true;
                var output = Output;
                var file = AudioFile;
                var seekTask = SeekTask;
                Output = null;
                AudioFile = null;
                try
                {
                    if (output != null)
                    {
                        try { output.Stop(); }
                        catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Stopping deck output during dispose failed for {File}", FilePath); }
                        try { output.Dispose(); }
                        catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Disposing deck output failed for {File}", FilePath); }
                    }

                    if (file != null)
                    {
                        // Never dispose an NAudio Media Foundation reader while a background exact seek
                        // is actively decoding on it (that triggers COM InvalidCastException / use-after-free).
                        // Defer disposal to a continuation on SeekTask without blocking the caller/UI thread.
                        if (seekTask is { IsCompleted: false })
                        {
                            string path = FilePath;
                            _ = seekTask.ContinueWith(_ =>
                            {
                                try { file.Dispose(); }
                                catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Deferred AudioFile dispose failed for {File}", path); }
                            }, System.Threading.Tasks.TaskScheduler.Default);
                        }
                        else
                        {
                            try { file.Dispose(); }
                            catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Disposing AudioFile failed for {File}", FilePath); }
                        }
                    }
                }
                finally
                {
                    OnDisposed?.Invoke(this);
                }
            }
        }

        /// <summary>
        /// Live per-channel 3-band gain stage (one-pole crossover split, same technique as
        /// <see cref="SLSKDONET.Services.Timeline.TransitionDsp"/>'s EqSwapProvider/FilterSweepProvider)
        /// inserted into each deck's chain so Mix presets that need audible EQ movement during a
        /// transition (Blend/Wave/Melt) — not just a plain volume crossfade — actually sound
        /// different during real queue playback. Gains default to 1.0 (a no-op fast path) outside
        /// a transition window.
        /// </summary>
        internal sealed class ThreeBandGainProvider : ISampleProvider, IThreeBandEq
        {
            private readonly ISampleProvider _source;
            private float _lowCrossoverHz;
            private float _highCrossoverHz;
            private float[] _lowState = Array.Empty<float>();
            private float[] _midHighSplitState = Array.Empty<float>();

            private volatile bool _active;
            public bool Active { get => _active; set => _active = value; }
            public float LowGain { get; set; } = 1f;
            public float MidGain { get; set; } = 1f;
            public float HighGain { get; set; } = 1f;
            public float LowCrossoverHz
            {
                get => _lowCrossoverHz;
                set => _lowCrossoverHz = Math.Clamp(value, 40f, 1000f);
            }
            public float HighCrossoverHz
            {
                get => _highCrossoverHz;
                set => _highCrossoverHz = Math.Clamp(value, 1200f, 12000f);
            }

            public WaveFormat WaveFormat => _source.WaveFormat;

            public ThreeBandGainProvider(ISampleProvider source, float lowCrossoverHz = 250f, float highCrossoverHz = 4000f)
            {
                _source = source;
                _lowCrossoverHz = lowCrossoverHz;
                _highCrossoverHz = highCrossoverHz;
                int channels = Math.Max(1, source.WaveFormat.Channels);
                _lowState = new float[channels];
                _midHighSplitState = new float[channels];
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int read = _source.Read(buffer, offset, count);
                if (!Active || (LowGain == 1f && MidGain == 1f && HighGain == 1f)) return read;

                int channels = WaveFormat.Channels;
                int sampleRate = WaveFormat.SampleRate;
                float dt = 1f / sampleRate;
                float alphaLow = dt / ((1f / (2f * MathF.PI * _lowCrossoverHz)) + dt);
                float alphaHigh = dt / ((1f / (2f * MathF.PI * _highCrossoverHz)) + dt);

                for (int i = 0; i < read; i++)
                {
                    int ch = i % channels;
                    float x = buffer[offset + i];

                    _lowState[ch] += alphaLow * (x - _lowState[ch]);
                    float highPassAtLow = x - _lowState[ch];
                    _midHighSplitState[ch] += alphaHigh * (highPassAtLow - _midHighSplitState[ch]);
                    float high = highPassAtLow - _midHighSplitState[ch];
                    float mid = _midHighSplitState[ch];

                    buffer[offset + i] = (_lowState[ch] * LowGain) + (mid * MidGain) + (high * HighGain);
                }

                return read;
            }
        }

        private Deck? _current;
        private Deck? _next;
        private string? _nextFilePath;
        private bool _isCrossfading;
        private double _crossfadeProgress;
        private float _masterVolumeFraction = 1f;

        /// <summary>MX1 (#600): Unified single-output stereo mix graph owning the one audio device,
        /// running fixed at the output device's current sample rate for the whole session.</summary>
        private AutoMixBusSampleProvider _mixBus;
        private ListeningEqSampleProvider _listeningEq;
        private bool _listeningEqEnabled;
        private float _listeningEqLowDb;
        private float _listeningEqMidDb;
        private float _listeningEqHighDb;
        private IWavePlayer? _sharedOutput;

        /// <summary>Guards <see cref="_current"/>, <see cref="_next"/>, <see cref="_nextFilePath"/>,
        /// <see cref="_stopping"/> and <see cref="_liveDecks"/>: the deck fields are touched by the
        /// UI thread (play/pause/stop), the crossfade timer thread and each output's
        /// PlaybackStopped thread (which WASAPI raises synchronously from inside Stop()).</summary>
        private readonly object _deckLock = new();

        /// <summary>True while a deliberate Stop() is tearing the decks down. Set before the
        /// outputs are stopped, so a PlaybackStopped raised by that Stop() can never be mistaken
        /// for an end-of-track that should hand over to the preloaded deck.</summary>
        private bool _stopping;

        /// <summary>Every deck this service created and has not disposed yet. Exists so Stop() can
        /// guarantee "nothing is still making sound": a deck that lost its <see cref="_current"/>/
        /// <see cref="_next"/> reference would otherwise keep playing with no way to reach it.</summary>
        private readonly HashSet<Deck> _liveDecks = new();

        /// <summary>Test seam: replaces the real output device. Production leaves this null.</summary>
        internal Func<ISampleProvider, IWavePlayer>? OutputFactory { get; set; }

        /// <summary>Test seam: overrides the queried output device sample rate. Production leaves this null.</summary>
        internal Func<int>? PreferredSampleRateOverride { get; set; }

        /// <summary>Test seam: names the output device the delay is looked up for. Production leaves this null.</summary>
        internal Func<string>? OutputDeviceKeyOverride { get; set; }

        private double _outputDelaySeconds;
        /// <summary>The configured playback delay of the output in use (0 for most wired outputs). The
        /// shown playhead trails the decoder by this much so it matches what you hear.</summary>
        public double OutputDelaySeconds => _outputDelaySeconds;

        /// <summary>Re-reads the delay saved for the configured output device (Settings → Playback).</summary>
        public void RefreshOutputDelay()
        {
            try
            {
                string key = OutputDeviceKeyOverride?.Invoke()
                    ?? SLSKDONET.Services.Audio.OutputDelaySettings.ResolveDeviceKey(_config.AudioOutputMode, _config.AudioOutputDeviceName, AudioOutputBackend.Current);
                int ms = SLSKDONET.Services.Audio.OutputDelaySettings.Get(_config.OutputDelays, key);
                _outputDelaySeconds = ms / 1000.0;
                if (ms > 0)
                    Serilog.Log.Information("[AudioPlayerService] Output delay for {Device}: {Ms} ms", key, ms);
            }
            catch (Exception ex)
            {
                _outputDelaySeconds = 0;
                Serilog.Log.Warning(ex, "[AudioPlayerService] Could not read the output delay; showing the playhead uncompensated");
            }
        }

        /// <summary>File seconds to show for <paramref name="deck"/>: what is being heard now.</summary>
        private double DisplaySeconds(Deck deck, bool playing)
        {
            double played = DisplayPlayedSeconds(deck, playing);
            return deck.Hold?.TrackTimeAt(played) ?? played;
        }

        /// <summary>The same in played time, which runs on while a loop goes round.</summary>
        private double DisplayPlayedSeconds(Deck deck, bool playing) => SLSKDONET.Services.Audio.OutputDelayClock.DisplaySeconds(
            deck.PlayedSeconds, deck.DisplayAnchorSeconds, _outputDelaySeconds, deck.VariSpeed?.Speed ?? 1.0, playing);

        public double LoopedSeconds
        {
            get
            {
                if (_current is not { Hold: { } hold } deck) return 0;
                double played = DisplayPlayedSeconds(deck, IsPlaying);
                return played - hold.TrackTimeAt(played);
            }
        }

        private static float FractionOf(Deck deck, double seconds)
        {
            double total = deck.AudioFile?.TotalTime.TotalSeconds ?? 0;
            return total > 0 ? (float)Math.Clamp(seconds / total, 0, 1) : 0f;
        }

        /// <summary>The playhead as shown (ms): <see cref="Time"/> minus the output delay while playing.</summary>
        internal long DisplayTimeMs
        {
            get
            {
                var deck = _current;
                return deck?.AudioFile == null ? 0 : (long)(DisplaySeconds(deck, IsPlaying) * 1000);
            }
        }

        /// <summary>Test seam: replaces <see cref="SLSKDONET.Services.Audio.ExactSeek.Seek"/> for background seeks. Production leaves this null.</summary>
        internal Action<AudioFileReader, string, double>? SeekActionOverride { get; set; }

        private bool _isInitialized;
        private System.Timers.Timer? _timer;

        public event EventHandler<long>? TimeChanged;
        public event EventHandler<float>? PositionChanged;
        public event EventHandler<long>? LengthChanged;
        public event EventHandler<AudioLevelsEventArgs>? AudioLevelsChanged;
        public event EventHandler<float[]>? SpectrumChanged;
        /// <summary>Mono time-domain block (2048 samples) of what is playing, while a visualizer is attached.</summary>
        public event EventHandler<float[]>? WaveformChanged;
        public event EventHandler? EndReached;
        public event EventHandler? PausableChanged;

        /// <summary>True while an active crossfade is in progress. Previously computed
        /// entirely internally (the <c>_isCrossfading</c> field) with no way for any ViewModel
        /// to know a mix was even happening, let alone how far through it was or which preset.</summary>
        public bool IsCrossfading => _isCrossfading;

        public float IncomingPosition
        {
            get
            {
                Deck? incoming;
                lock (_deckLock)
                {
                    if (!_isCrossfading) return 0f;
                    incoming = _next;
                }
                return incoming?.AudioFile is { Length: > 0 } && !incoming.IsDisposed
                    ? FractionOf(incoming, DisplaySeconds(incoming, IsPlaying))
                    : 0f;
            }
        }

        /// <summary>0.0-1.0 progress through the active crossfade; 0 when none is active.</summary>
        public double CrossfadeProgress => _crossfadeProgress;

        public event EventHandler<CrossfadeStartedEventArgs>? CrossfadeStarted;
        public event EventHandler<double>? CrossfadeProgressChanged;
        public event EventHandler? CrossfadeEnded;
        public event EventHandler<OutputFallbackEventArgs>? OutputFellBack;

        /// <summary>Fired when the engine autonomously advances to a preloaded track (gapless
        /// swap or crossfade completion), so listeners can sync "now playing" state without
        /// re-triggering Play() themselves.</summary>
        public event EventHandler? TrackAdvanced;

        private int _vuMeterSkipCounter = 0;
        private const int VU_METER_SKIP_FRAMES = 5; // Only update VU meter every 5th buffer
        private const double TimerIntervalSeconds = 0.05; // 50ms tick, matches _timer below

        private double _pitch = 1.0;
        /// <summary>Turntable-style pitch: 1.0 = normal, &gt;1.0 = faster/higher, &lt;1.0 =
        /// slower/lower. Speed and pitch move together, matching a real turntable/CDJ pitch
        /// fader rather than tempo-only time-stretching.</summary>
        public double Pitch
        {
            get => _pitch;
            set
            {
                _pitch = value;
                _mixBus.TargetPlaybackSpeed = value > 0 ? value : 1.0;
                // A glide back to rest speed follows the new rest speed by itself; setting it here would end in a jump.
                if (_current is { VariSpeed: not null } current && !_mixBus.IsGliding) current.VariSpeed.Speed = RestSpeed(current);
                if (_next is { VariSpeed: not null } next) next.VariSpeed.Speed = RestSpeed(next);
                RefreshScheduledBusTransition();
            }
        }

        /// <summary>Speed multiplier that plays a <paramref name="fileBpm"/> track at
        /// <paramref name="targetBpm"/> (half/double time folded), or 1 when the target is off, the
        /// BPM unknown, or the track too far from the target (more than the tempo-sync limit).</summary>
        public static double TargetTempoRatio(bool enabled, double targetBpm, double? fileBpm) =>
            enabled && targetBpm > 0 && fileBpm is > 0 ? TempoSyncRatio(targetBpm, fileBpm.Value) : 1.0;

        /// <summary>The speed <paramref name="deck"/> plays at outside a mix: the pitch fader, times the
        /// mix target tempo ratio when that is on and the track is near it.</summary>
        private double RestSpeed(Deck deck) =>
            (_pitch > 0 ? _pitch : 1.0) * TargetTempoRatio(HeldBpm != null, HeldBpm ?? 0, deck.FileBpm);

        /// <summary>The tempo tracks are held at, before the pitch fader: the one from Settings, else the one Sync took over.</summary>
        private double? HeldBpm => _config.MixTargetTempoEnabled ? _config.MixTargetBpm : _syncBpm;

        private bool _syncEnabled;
        private double? _syncBpm;

        public bool SyncEnabled
        {
            get => _syncEnabled;
            set
            {
                if (_syncEnabled == value) return;
                _syncEnabled = value;
                Deck? current, next;
                bool mixing;
                lock (_deckLock) (current, next, mixing) = (_current, _next, _isCrossfading);
                _syncBpm = null;
                if (value) HoldTempoOf(current, atItsOwnTempo: false);
                else if (current != null) current.Grid = null;
                if (!value && next != null) next.Grid = null;
                _mixBus.GlideToRestSpeed(); // during a mix the incoming track settles after it
                if (!mixing && next?.VariSpeed != null) next.VariSpeed.Speed = RestSpeed(next);
                RefreshScheduledBusTransition();
                LiveMixChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public double? SyncBpm => _syncEnabled && HeldBpm is { } bpm ? bpm * (_pitch > 0 ? _pitch : 1.0) : null;

        /// <summary>Sync takes over this track's tempo when it holds none yet, or one this track can't be played at.</summary>
        private void HoldTempoOf(Deck? deck, bool atItsOwnTempo)
        {
            if (!_syncEnabled || deck?.FileBpm is not > 0) return;
            double bpm = deck.FileBpm.Value;
            if (_syncBpm is { } held && Math.Abs(TempoFold.Ratio(held, bpm) - 1) <= MaxTempoSyncRatio) return;
            _syncBpm = atItsOwnTempo ? bpm : bpm * (deck.VariSpeed?.Speed ?? 1.0) / (_pitch > 0 ? _pitch : 1.0);
        }

        public void SetSyncGrids(string nextFilePath, SyncGrid? outgoing, SyncGrid? incoming)
        {
            Deck? current, next;
            bool mixing;
            lock (_deckLock)
            {
                if (!_syncEnabled || _current == null || _next == null || _nextFilePath != nextFilePath) return;
                (current, next, mixing) = (_current, _next, _isCrossfading);
            }
            if (mixing) return;
            (current.Grid, next.Grid) = (outgoing, incoming);
            // Without a transition nobody told the engine these BPMs; without an analysis it was told a stand-in.
            if (outgoing is { Bpm: > 0 }) current.FileBpm ??= outgoing.Bpm;
            next.FileBpm = incoming is { Bpm: > 0 } ? incoming.Bpm : null;
            if (next.PendingTransition != null)
            {
                // The analysed tempo: the library's BPM is rounded, and that adds up over a long mix.
                if (outgoing is { Bpm: > 0 }) next.PendingSourceBpm = outgoing.Bpm;
                if (incoming is { Bpm: > 0 }) next.PendingTransitionBpm = incoming.Bpm;
            }
            HoldTempoOf(current, atItsOwnTempo: false);
            if (next.VariSpeed != null) next.VariSpeed.Speed = RestSpeed(next);
            RefreshScheduledBusTransition();
            LiveMixChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Both grids, when Sync may line this pair up: trusted, and beating at the same rate in the mix.</summary>
        private (SyncGrid Outgoing, SyncGrid Incoming)? GridsToAlign(Deck current, Deck next) =>
            _syncEnabled && current.Grid is { Trusted: true } o && next.Grid is { Trusted: true } i
            && BeatSync.SameTempoAt(o.Bpm, current.VariSpeed?.Speed ?? 1.0, i.Bpm, MixSpeed(current, next)) ? (o, i) : null;

        /// <summary>The speed the incoming deck plays at during the mix.</summary>
        private double MixSpeed(Deck current, Deck next) =>
            TempoSyncRatio(next.PendingSourceBpm, next.PendingTransitionBpm) is var ratio && ratio != 1.0
                ? (current.VariSpeed?.Speed ?? 1.0) * ratio
                : RestSpeed(next);

        /// <summary>Where the incoming file starts: its mix-in point.</summary>
        private static double MixInSeconds(Deck next) =>
            next.PendingTargetTriggerSeconds is double t && t > 0 && t < (next.AudioFile?.TotalTime.TotalSeconds ?? 0) ? t : 0;

        private MixSync? MeasureSync(Deck current, Deck next, double outSeconds, double outSpeed, double inSeconds, double inSpeed)
        {
            if (!_syncEnabled) return null;
            if (!BeatSync.SameTempoAt(current.Grid?.Bpm ?? current.FileBpm ?? 0, outSpeed, next.Grid?.Bpm ?? next.FileBpm ?? 0, inSpeed)) return MixSync.None;
            if (current.Grid is not { Trusted: true } o || next.Grid is not { Trusted: true } i) return MixSync.Tempo;
            if (!(o.Heard && i.Heard) && Math.Abs(BeatSync.Offset(o, outSeconds, i, inSeconds, 1)) <= BeatSync.InSyncBeats) return MixSync.Grids;
            return Math.Abs(BeatSync.Offset(o, outSeconds, i, inSeconds, 4)) <= BeatSync.InSyncBeats ? MixSync.Bars
                : Math.Abs(BeatSync.Offset(o, outSeconds, i, inSeconds, 1)) <= BeatSync.InSyncBeats ? MixSync.Beats
                : MixSync.Tempo;
        }

        /// <summary>Speed the current track is playing at (1 = its own tempo).</summary>
        public double CurrentPlaybackSpeed => _current?.VariSpeed?.Speed ?? 1.0;

        /// <summary>Re-applies the mix target tempo (Settings changed) to what is playing. During a
        /// mix the decks stay tempo-matched; the incoming one settles at the new rest speed after.</summary>
        public void ApplyTargetTempo()
        {
            Deck? current, next;
            bool crossfading;
            lock (_deckLock)
            {
                current = _current;
                next = _next;
                crossfading = _isCrossfading;
            }
            if (crossfading) return;
            if (current?.VariSpeed != null && !_mixBus.IsGliding) current.VariSpeed.Speed = RestSpeed(current);
            if (next?.VariSpeed != null) next.VariSpeed.Speed = RestSpeed(next);
            RefreshScheduledBusTransition();
        }

        private bool _crossfadeEnabled;
        /// <summary>When enabled, the preloaded next track fades in while the current track
        /// fades out over <see cref="CrossfadeSeconds"/>, instead of a hard gapless cut.</summary>
        public bool CrossfadeEnabled
        {
            get => _crossfadeEnabled;
            set
            {
                _crossfadeEnabled = value;
                RefreshScheduledBusTransition();
            }
        }

        private double _crossfadeSeconds = 3.0;
        /// <summary>Length of the crossfade overlap, in seconds. Only used when
        /// <see cref="CrossfadeEnabled"/> is true.</summary>
        public double CrossfadeSeconds
        {
            get => _crossfadeSeconds;
            set
            {
                _crossfadeSeconds = value;
                RefreshScheduledBusTransition();
            }
        }

        public AudioPlayerService(AppConfig config)
        {
            _config = config;
            _isInitialized = true;
            _mixBus = CreateMixBus(44100);
            _listeningEq = new ListeningEqSampleProvider(_mixBus);
            _timer = new System.Timers.Timer(TimerIntervalSeconds * 1000);
            _timer.Elapsed += OnTimerElapsed;
            _timer.Start();
        }

        private AutoMixBusSampleProvider CreateMixBus(int sampleRate)
        {
            var bus = new AutoMixBusSampleProvider(sampleRate)
            {
                MasterVolume = _masterVolumeFraction,
                TargetPlaybackSpeed = _pitch > 0 ? _pitch : 1.0,
                IsPaused = true,
            };
            bus.TransitionStarted += OnBusTransitionStarted;
            bus.TransitionCompleted += OnBusTransitionCompleted;
            bus.ActiveDeckEnded += OnBusActiveDeckEnded;
            return bus;
        }

        private void DetachMixBusEvents(AutoMixBusSampleProvider bus)
        {
            bus.TransitionStarted -= OnBusTransitionStarted;
            bus.TransitionCompleted -= OnBusTransitionCompleted;
            bus.ActiveDeckEnded -= OnBusActiveDeckEnded;
        }

        private int ResolveSessionSampleRate()
        {
            if (PreferredSampleRateOverride != null)
            {
                int overridden = PreferredSampleRateOverride();
                return overridden > 0 ? overridden : 44100;
            }
            if (OutputFactory != null)
                return 44100;

            var mode = Enum.TryParse<AudioOutputMode>(_config.AudioOutputMode, out var parsed)
                ? parsed
                : AudioOutputMode.WasapiShared;
            int rate = AudioOutputBackend.Current.GetPreferredSampleRate(mode, _config.AudioOutputDeviceName);
            return rate > 0 ? rate : 44100;
        }

        /// <summary>
        /// Aligns <see cref="_mixBus"/> to the output device's current native sample rate once
        /// before opening <see cref="_sharedOutput"/>. Never called again between tracks — the
        /// mixer stays fixed at the device's rate for the whole session.
        /// </summary>
        private void EnsureSessionBusRate()
        {
            if (_sharedOutput != null) return;
            int deviceRate = ResolveSessionSampleRate();
            if (_mixBus.WaveFormat.SampleRate == deviceRate) return;

            DetachMixBusEvents(_mixBus);
            _mixBus = CreateMixBus(deviceRate);
            _listeningEq = CreateListeningEq(_mixBus);
            Serilog.Log.Information("[AudioPlayerService] Mix bus aligned to output device rate: {Rate} Hz", deviceRate);
        }

        private void OnBusTransitionStarted(ScheduledMixTransition plan)
        {
            lock (_deckLock)
            {
                _isCrossfading = true;
                _crossfadeProgress = 0;
                _next?.AnchorDisplayHere();
                if (_next != null) _next.MixNowArmed = false;
                if (LiveMix is { } armed)
                {
                    // Now it is known where both tracks really were when the mix began, and how fast they run.
                    double inSpeed = Math.Max(0.01, plan.Incoming.GetSpeed?.Invoke() ?? 1.0);
                    LiveMix = armed with
                    {
                        IsRunning = true,
                        Sync = _current is { } outDeck && _next is { } inDeck
                            ? MeasureSync(outDeck, inDeck, armed.Planned.Outgoing, Math.Max(0.01, outDeck.VariSpeed?.Speed ?? 1.0),
                                plan.Incoming.InitialFrameOffset * inSpeed / _mixBus.WaveFormat.SampleRate, inSpeed)
                            : armed.Sync,
                        DurationSeconds = plan.DurationSeconds,
                        BeatSeconds = plan.BeatDurationSeconds,
                        OutgoingStartSeconds = armed.Loop is null && _current is { } cur ? cur.TrackSeconds : armed.OutgoingStartSeconds,
                        IncomingStartSeconds = plan.Incoming.InitialFrameOffset * inSpeed / _mixBus.WaveFormat.SampleRate,
                        OutgoingSpeed = Math.Max(0.01, _current?.VariSpeed?.Speed ?? armed.OutgoingSpeed),
                        IncomingSpeed = inSpeed,
                    };
                }
            }
            System.Threading.Tasks.Task.Run(() =>
            {
                LiveMixChanged?.Invoke(this, EventArgs.Empty);
                CrossfadeStarted?.Invoke(this, new CrossfadeStartedEventArgs
                {
                    PresetName = plan.PresetName,
                    DurationSeconds = plan.DurationSeconds,
                });
            });
        }

        private void OnBusTransitionCompleted(MixBusDeck outgoingBus, MixBusDeck incomingBus)
        {
            var outgoing = outgoingBus.Tag as Deck;
            var incoming = incomingBus.Tag as Deck;
            if (outgoing == null || incoming == null) return;

            lock (_deckLock)
            {
                if (!ReferenceEquals(_current, outgoing)) return;
                _isCrossfading = false;
                _crossfadeProgress = 0;
                LiveMix = null;
                _current = incoming;
                incoming.MixedInUntil = incoming.PlayedSeconds;
                HoldTempoOf(incoming, atItsOwnTempo: true);
                if (ReferenceEquals(_next, incoming))
                {
                    _next = null;
                    _nextFilePath = null;
                }
            }

            System.Threading.Tasks.Task.Run(() =>
            {
                LiveMixChanged?.Invoke(this, EventArgs.Empty);
                LengthChanged?.Invoke(this, (long)(incoming.AudioFile?.TotalTime.TotalMilliseconds ?? 0));
                try { outgoing.Dispose(); }
                catch (Exception ex) { Serilog.Log.Warning(ex, "[AudioPlayerService] Deferred disposal of finished deck failed"); }
                CrossfadeEnded?.Invoke(this, EventArgs.Empty);
                TrackAdvanced?.Invoke(this, EventArgs.Empty);
            });
        }

        private void OnBusActiveDeckEnded(MixBusDeck endedBus)
        {
            var ended = endedBus.Tag as Deck;
            if (ended == null) return;

            Deck? nextToPromote = null;
            lock (_deckLock)
            {
                if (_stopping || !ReferenceEquals(_current, ended) || ended.IsDisposed) return;
                if (_next?.BusDeck != null)
                {
                    nextToPromote = _next;
                    _next = null;
                    _nextFilePath = null;
                    LiveMix = null;
                    _current = nextToPromote;
                }
            }

            if (nextToPromote != null)
            {
                nextToPromote.WaitForSeek();
                HoldTempoOf(nextToPromote, atItsOwnTempo: true);
                if (nextToPromote.VariSpeed != null) nextToPromote.VariSpeed.Speed = RestSpeed(nextToPromote);
                double speed = Math.Max(0.01, nextToPromote.VariSpeed?.Speed ?? 1.0);
                long offsetFrames = (long)Math.Round(((nextToPromote.AudioFile?.CurrentTime.TotalSeconds ?? 0) / speed) * _mixBus.WaveFormat.SampleRate);
                _mixBus.SetActiveDeck(nextToPromote.BusDeck, offsetFrames);
                nextToPromote.AnchorDisplayHere();
                System.Threading.Tasks.Task.Run(() =>
                {
                    LiveMixChanged?.Invoke(this, EventArgs.Empty);
                    LengthChanged?.Invoke(this, (long)(nextToPromote.AudioFile?.TotalTime.TotalMilliseconds ?? 0));
                    try { ended.Dispose(); }
                    catch (Exception ex) { Serilog.Log.Warning(ex, "[AudioPlayerService] Deferred disposal of ended deck failed"); }
                    TrackAdvanced?.Invoke(this, EventArgs.Empty);
                });
            }
            else
            {
                System.Threading.Tasks.Task.Run(() => EndReached?.Invoke(this, EventArgs.Empty));
            }
        }

        private void RefreshScheduledBusTransition()
        {
            Deck? current, next;
            lock (_deckLock)
            {
                current = _current;
                next = _next;
                if (_isCrossfading) return;
            }

            if (current?.AudioFile == null || next?.BusDeck == null)
            {
                _mixBus.CancelScheduledTransition();
                current?.Hold?.Set(null);
                ScheduledMixStartSeconds = ScheduledMixDurationSeconds = null;
                SetLiveMix(null);
                return;
            }

            var pendingTransition = next.PendingTransition;
            if (!CrossfadeEnabled && pendingTransition == null)
            {
                _mixBus.CancelScheduledTransition();
                current?.Hold?.Set(null);
                ScheduledMixStartSeconds = ScheduledMixDurationSeconds = null;
                SetLiveMix(null);
                return;
            }

            double effectiveSeconds = TransitionSeconds(current, next);
            double totalSeconds = current.AudioFile.TotalTime.TotalSeconds;
            double plannedStartSeconds = next.PendingSourceTriggerSeconds is double sourceTrigger
                ? LatestMixStart(sourceTrigger, totalSeconds, effectiveSeconds)
                : Math.Max(0, totalSeconds - effectiveSeconds);

            double speed = Math.Max(0.01, current.VariSpeed?.Speed ?? 1.0);
            string? presetName = next.PendingTransitionPresetName;
            var enhanced = next.PendingEnhancedPlan;
            SLSKDONET.Engine.Transitions.HoldLoopSpan? LoopAt(double mixOut) =>
                pendingTransition?.HoldLoop?.Resolve(mixOut, effectiveSeconds * speed, next.PendingSourceBpm ?? 0, totalSeconds);
            if (current.MixedInUntil is { } mixedIn && next.PendingSourceBpm is > 0)
            {
                double bpm = next.PendingSourceBpm.Value, planned = plannedStartSeconds;
                if (StartAfterPreviousMix(planned, mixedIn, bpm, LatestMixStart(double.MaxValue, totalSeconds, effectiveSeconds * speed),
                        at => LoopAt(at)?.Start ?? at) is { } start)
                    plannedStartSeconds = start;
                else if (pendingTransition != null)
                {
                    // The planned mix is longer than what is left of this track, which would run out halfway:
                    // echo out on the last phrase instead.
                    pendingTransition = SLSKDONET.Services.Timeline.TransitionPresetLibrary.BuildUnreadyFallback();
                    (presetName, enhanced) = ("EchoOut", null);
                    effectiveSeconds = pendingTransition.DurationBeats * 60.0 / Math.Max(1, bpm * speed);
                    plannedStartSeconds = LastPhraseStart(planned, mixedIn, bpm, LatestMixStart(double.MaxValue, totalSeconds, effectiveSeconds * speed));
                }
            }
            // Beats only: the bars are the plan's, or your own. A saved loop cue stays where it is, and so does its mix.
            if (pendingTransition?.HoldLoop?.CueStart is null && GridsToAlign(current, next) is { } grids)
            {
                double beat = BeatSync.BeatSeconds(grids.Outgoing, grids.Incoming);
                double aligned = BeatSync.Align(grids.Outgoing, plannedStartSeconds, grids.Incoming, MixInSeconds(next));
                if (aligned + (effectiveSeconds * speed) > totalSeconds) aligned -= beat;
                plannedStartSeconds = aligned < 0 ? aligned + beat : aligned;
            }
            next.MixNowArmed = false;
            // The incoming track ahead is the same as starting the mix that much sooner.
            double nudge = NudgeOf(next, plannedStartSeconds), ahead = Math.Min(nudge / 1000 * speed, plannedStartSeconds);
            // The loop is set first: what it really adds (nothing, once playback is past its start) moves the mix.
            current.Hold?.Set(LoopAt(plannedStartSeconds));
            var loop = current.Hold?.Active;
            double heldSeconds = loop is { } during && during.Start >= plannedStartSeconds - SLSKDONET.Engine.Transitions.HoldLoopSpan.Tolerance
                ? during.Extra / speed : 0;
            effectiveSeconds += heldSeconds;
            double playedStart = (current.Hold?.PlayedTimeOf(plannedStartSeconds) ?? plannedStartSeconds) - ahead;

            ScheduledMixStartSeconds = plannedStartSeconds - ahead;
            ScheduledMixDurationSeconds = effectiveSeconds;
            long startFrame = (long)Math.Round((playedStart / speed) * _mixBus.WaveFormat.SampleRate);
            long durationFrames = Math.Max(1, (long)Math.Round(effectiveSeconds * _mixBus.WaveFormat.SampleRate));

            var region = pendingTransition != null
                ? AutoMixBusSampleProvider.BuildRegion(pendingTransition, durationFrames)
                : null;
            double beatBpm = next.PendingSourceBpm is double outBpm && outBpm > 0
                ? outBpm * speed
                : next.PendingTransitionBpm;

            var scheduled = new ScheduledMixTransition
            {
                Incoming = next.BusDeck,
                StartFrame = startFrame,
                StartSourceSeconds = playedStart,
                HeldFrames = (long)Math.Round(heldSeconds * _mixBus.WaveFormat.SampleRate),
                // Bars of the outgoing track take longer or shorter as its speed changes; plain seconds don't.
                PlannedSpeed = pendingTransition != null && next.PendingSourceBpm is > 0 ? speed : null,
                DurationFrames = durationFrames,
                Region = region,
                PresetName = presetName,
                Enhanced = enhanced,
                DurationSeconds = effectiveSeconds,
                FilterStartHz = pendingTransition?.FilterStartFrequency ?? 20_000f,
                FilterEndHz = pendingTransition?.FilterEndFrequency ?? 300f,
                FilterSweepRising = pendingTransition?.FilterSweepRising ?? false,
                BeatDurationSeconds = 60.0 / Math.Max(1.0, beatBpm),
            };
            // Before the bus gets it: a mix that is already due starts on the very next audio block.
            SetLiveMix(DescribeMix(current, next, scheduled, plannedStartSeconds) with
            {
                Loop = loop, OutgoingStartSeconds = plannedStartSeconds - ahead, NudgeMilliseconds = nudge,
            });
            _mixBus.ScheduleTransition(scheduled);
        }

        private static double NudgeOf(Deck next, double plannedStartSeconds) =>
            next.Nudge is { } nudge && nudge.Fits(plannedStartSeconds, MixInSeconds(next), next.PendingSourceBpm ?? 0) ? nudge.Milliseconds : 0;

        public void SetMixNudge(string nextFilePath, MixNudge? nudge)
        {
            lock (_deckLock)
            {
                if (_next == null || _nextFilePath != nextFilePath || _isCrossfading || Equals(_next.Nudge, nudge)) return;
                _next.Nudge = nudge;
                if (_next.MixNowArmed) return;
            }
            RefreshScheduledBusTransition();
        }

        public bool NudgeMix(double milliseconds)
        {
            lock (_deckLock)
            {
                if (_next is not { VariSpeed: { } speed } next || LiveMix is not { } mix || next.MixNowArmed) return false;
                double to = Math.Clamp(mix.NudgeMilliseconds + milliseconds, -MixNudge.MaxMilliseconds, MixNudge.MaxMilliseconds);
                if (Math.Abs(to - mix.NudgeMilliseconds) < 0.01) return false;
                next.Nudge = new MixNudge(to, mix.Planned.Outgoing, mix.Planned.Incoming);
                if (_isCrossfading)
                {
                    speed.Nudge((to - mix.NudgeMilliseconds) / 1000);
                    LiveMix = mix with { NudgeMilliseconds = to };
                }
            }
            if (_isCrossfading) LiveMixChanged?.Invoke(this, EventArgs.Empty);
            else RefreshScheduledBusTransition();
            return true;
        }

        /// <summary>The armed or playing mix, for drawing it. See <see cref="LiveMixPlan"/>.</summary>
        public LiveMixPlan? LiveMix { get; private set; }

        public event EventHandler? LiveMixChanged;

        private void SetLiveMix(LiveMixPlan? plan)
        {
            lock (_deckLock)
            {
                // The mix began while this was being worked out: what is playing stays.
                if (plan != null && _isCrossfading) return;
                if (plan is null && LiveMix is null) return;
                LiveMix = plan;
            }
            LiveMixChanged?.Invoke(this, EventArgs.Empty);
        }

        private LiveMixPlan DescribeMix(Deck current, Deck next, ScheduledMixTransition scheduled, double startSeconds)
        {
            double speed = Math.Max(0.01, current.VariSpeed?.Speed ?? 1.0);
            double incomingSeconds = next.AudioFile?.TotalTime.TotalSeconds ?? 0;
            return new LiveMixPlan
            {
                IncomingFilePath = _nextFilePath ?? next.FilePath,
                PresetName = scheduled.PresetName,
                Technique = scheduled.Region?.Type,
                OutgoingStartSeconds = startSeconds,
                // Corrected to the real position when the mix starts (the seek may still be running).
                IncomingStartSeconds = MixInSeconds(next),
                DurationSeconds = scheduled.DurationSeconds,
                OutgoingSpeed = speed,
                IncomingSpeed = MixSpeed(current, next),
                Sync = MeasureSync(current, next, startSeconds, speed, MixInSeconds(next), MixSpeed(current, next)),
                OutgoingDuration = current.AudioFile?.TotalTime.TotalSeconds ?? 0,
                IncomingDuration = incomingSeconds,
                OutgoingBpm = next.PendingSourceBpm ?? 0,
                IncomingBpm = next.FileBpm ?? 0,
                BeatSeconds = scheduled.BeatDurationSeconds,
                Planned = (startSeconds, MixInSeconds(next)),
                Shape = AutoMixBusSampleProvider.SampleShape(scheduled),
            };
        }

        private void OnTimerElapsed(object? sender, ElapsedEventArgs e)
        {
            Deck? current;
            long shownMs = 0;
            float shownFraction = 0;
            float crossProgress = -1;
            bool unified = false;
            lock (_deckLock)
            {
                current = _current;
                if (current?.BusDeck != null && current.AudioFile != null)
                {
                    if (_sharedOutput?.PlaybackState != PlaybackState.Playing || _mixBus.IsPaused)
                        return;

                    // Read the reader while _deckLock still owns the deck lifetime. Stop() nulls
                    // _current under this same lock before it disposes the reader, so the progress
                    // timer can never dereference a disposed AudioFileReader.
                    double shown = DisplaySeconds(current, playing: true);
                    shownMs = (long)(shown * 1000);
                    shownFraction = FractionOf(current, shown);
                    if (_isCrossfading) crossProgress = (float)_mixBus.TransitionProgress;
                    unified = true;
                }
            }
            if (unified)
            {
                TimeChanged?.Invoke(this, shownMs);
                PositionChanged?.Invoke(this, shownFraction);
                if (crossProgress >= 0)
                {
                    _crossfadeProgress = crossProgress;
                    CrossfadeProgressChanged?.Invoke(this, crossProgress);
                }
                return;
            }
            if (current?.AudioFile == null) return;

            // Unified mix-bus mode (#600 MX1): _mixBus.Read() owns sample-exact transition
            // scheduling and per-block (<= 5.8 ms) gain/EQ automation. The timer only emits
            // UI progress ticks.
            // Legacy per-deck fallback (retained only for reflection-based unit tests that
            // construct a Deck directly with a mock IWavePlayer).
            if (_isCrossfading && current.Output?.PlaybackState == PlaybackState.Stopped)
            {
                CompleteCrossfade(current);
                return;
            }

            if (current.Output?.PlaybackState != PlaybackState.Playing)
                return;

            TimeChanged?.Invoke(this, (long)current.AudioFile.CurrentTime.TotalMilliseconds);
            PositionChanged?.Invoke(this, Position);
        }

        /// <summary>Ends the crossfade (legacy reflection-test path): incoming deck at full level with its EQ reset, then promoted.</summary>
        private void CompleteCrossfade(Deck current)
        {
            Deck? next;
            lock (_deckLock)
            {
                if (!ReferenceEquals(_current, current)) return;
                _isCrossfading = false;
                _crossfadeProgress = 0;
                next = _next;
            }
            if (current.Eq != null) current.Eq.Active = false;
            if (next != null)
            {
                if (next.Eq != null) { next.Eq.Active = false; next.Eq.LowGain = next.Eq.MidGain = next.Eq.HighGain = 1f; }
                if (next.Gain != null) next.Gain.Volume = _masterVolumeFraction * next.LoudnessGain;
            }
            PromoteNextDeck(current);
            CrossfadeEnded?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// When the crossfade out of a track must begin: at the mix-out point, but no later than
        /// "track end minus transition length" so the whole transition fits. Public for tests.
        /// </summary>
        public static double LatestMixStart(double mixOutSeconds, double trackSeconds, double transitionSeconds)
        {
            if (trackSeconds <= 0 || transitionSeconds <= 0) return mixOutSeconds;
            var latest = Math.Max(0, trackSeconds - transitionSeconds);
            return Math.Min(mixOutSeconds, latest);
        }

        /// <summary>
        /// The mix into this track ran on past the point where the mix out of it was planned (a loop made it
        /// longer): the next one waits for the same place in a later phrase, so it isn't started halfway or
        /// on top of the last one. Null when it no longer fits in the track.
        /// </summary>
        internal static double? StartAfterPreviousMix(double planned, double mixedInUntil, double bpm, double latest, Func<double, double> firstMoment)
        {
            if (firstMoment(planned) >= mixedInUntil - 0.05) return planned;
            double bar = 240.0 / bpm;
            foreach (int bars in new[] { 8, 4, 1 })
                for (double at = planned + bars * bar; at <= latest; at += bars * bar)
                    if (firstMoment(at) >= mixedInUntil) return at;
            return null;
        }

        /// <summary>The last start, whole phrases (else bars) after <paramref name="planned"/>, that still fits.</summary>
        internal static double LastPhraseStart(double planned, double mixedInUntil, double bpm, double latest)
        {
            double bar = 240.0 / bpm;
            foreach (int bars in new[] { 8, 1 })
                if (planned + Math.Floor((latest - planned) / (bars * bar)) * bars * bar is var at && at >= mixedInUntil && at <= latest) return at;
            return latest;
        }

        /// <summary>Largest tempo change applied to match an incoming track (6 % ≈ one semitone).</summary>
        public const double MaxTempoSyncRatio = 0.06;

        /// <summary>
        /// Real-time length of the pending transition. Its bars follow the OUTGOING track's beat as
        /// it is actually playing (file BPM × deck speed) when that is known — the incoming track is
        /// tempo-matched to it — otherwise the incoming BPM as before.
        /// </summary>
        private double TransitionSeconds(Deck current, Deck? next)
        {
            var transition = next?.PendingTransition;
            if (transition == null) return CrossfadeSeconds;
            double bpm = next!.PendingSourceBpm is double outBpm
                ? outBpm * (current.VariSpeed?.Speed ?? 1.0)
                : next.PendingTransitionBpm;
            return transition.DurationBeats * 60.0 / Math.Max(1, bpm);
        }

        /// <summary>
        /// Matches the incoming deck's tempo to the outgoing one (the DJ pitch fader) when both file
        /// BPMs are known and within <see cref="MaxTempoSyncRatio"/>; after the mix the incoming track
        /// glides back to its own tempo. Without this, two tracks 2 BPM apart drift a quarter-second out of
        /// time over 16 bars and the kicks flam. Returns incoming/outgoing file-time rate ratio.
        /// Public for tests.
        /// </summary>
        public static double TempoSyncRatio(double? outgoingBpm, double incomingBpm)
        {
            if (outgoingBpm is not > 0 || incomingBpm <= 0) return 1.0;
            // Half/double-time readings (87 vs 174) are the same tempo for mixing.
            double ratio = SLSKDONET.Engine.Transitions.TempoFold.Ratio(outgoingBpm.Value, incomingBpm);
            return Math.Abs(ratio - 1) <= MaxTempoSyncRatio ? ratio : 1.0;
        }

        private double ApplyTempoSync(Deck current, Deck next)
        {
            double currentSpeed = current.VariSpeed?.Speed ?? 1.0;
            double ratio = TempoSyncRatio(next.PendingSourceBpm, next.PendingTransitionBpm);
            if (next.VariSpeed != null && ratio != 1.0)
            {
                next.VariSpeed.Speed = currentSpeed * ratio;
                Serilog.Log.Information("[Mix] Tempo-matched incoming track: ×{Ratio:0.000} ({Out:0.0} → {In:0.0} BPM file tempo)",
                    ratio, next.PendingSourceBpm, next.PendingTransitionBpm);
            }
            else if (next.VariSpeed != null)
            {
                // Too far apart to match: the new track starts at its own tempo, not at one left from an earlier mix.
                next.VariSpeed.Speed = RestSpeed(next);
            }
            // Incoming file seconds per outgoing file second.
            return (next.VariSpeed?.Speed ?? 1.0) / Math.Max(0.01, currentSpeed);
        }

        public bool IsInitialized => _isInitialized;
        public bool IsPlaying =>
            (_current != null && _sharedOutput?.PlaybackState == PlaybackState.Playing && !_mixBus.IsPaused)
            || (_current?.Output?.PlaybackState == PlaybackState.Playing);
        public long Length => (long)(_current?.AudioFile?.TotalTime.TotalMilliseconds ?? 0);
        public double Duration => _current?.AudioFile?.TotalTime.TotalSeconds ?? 0;
        public long Time => (long)((_current?.TrackSeconds ?? 0) * 1000);

        public float Position
        {
            // Clamped: Media Foundation rounds FLAC lengths down to the second, so the raw ratio
            // can run a little past 1 at the very end of a track.
            get => _current is { AudioFile.Length: > 0 } deck ? FractionOf(deck, deck.TrackSeconds) : 0f;
            set
            {
                var deck = _current;
                if (deck?.AudioFile == null) return;
                deck.DisplayAnchorSeconds = Math.Clamp(value, 0f, 1f) * deck.AudioFile.TotalTime.TotalSeconds;

                if (!SLSKDONET.Services.Audio.ExactSeek.NeedsDecodeForward(deck.FilePath))
                {
                    deck.AudioFile.Position = (long)(value * deck.AudioFile.Length);
                    deck.Hold?.Reset();
                    deck.MixedInUntil = null;
                    deck.VariSpeed?.Reset(); // discard stale buffered samples from before the seek
                    deck.Metronome?.Seek(deck.AudioFile.CurrentTime.TotalSeconds);
                    SyncBusFramesToDeck(deck);
                    RefreshScheduledBusTransition();
                    return;
                }

                // FLAC/M4A: Media Foundation lands up to ~0.9 s off target, so seek exactly by
                // decoding forward — off the UI thread, with the bus paused meanwhile. Rapid
                // seeks (dragging a seek bar) collapse into the latest target.
                lock (deck.SeekLock)
                {
                    deck.RequestedSeekSeconds = Math.Clamp(value, 0f, 1f) * deck.AudioFile.TotalTime.TotalSeconds;
                    if (deck.SeekWorkerRunning) return; // the running worker picks up the new target
                    deck.SeekWorkerRunning = true;
                }
                bool wasPlaying = IsPlaying;
                deck.SeekTask = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        if (wasPlaying) _mixBus.IsPaused = true;
                        var seekFn = deck.SeekAction ?? SLSKDONET.Services.Audio.ExactSeek.Seek;
                        while (true)
                        {
                            double seconds;
                            AudioFileReader? file;
                            lock (deck.SeekLock)
                            {
                                file = deck.AudioFile;
                                if (deck.IsDisposed || deck.RequestedSeekSeconds is not double next || file == null)
                                {
                                    deck.SeekWorkerRunning = false;
                                    break;
                                }
                                seconds = next;
                                deck.RequestedSeekSeconds = null;
                            }
                            try
                            {
                                seekFn(file, deck.FilePath, seconds);
                                if (deck.IsDisposed) break;
                                deck.Hold?.Reset();
                                deck.MixedInUntil = null;
                                deck.VariSpeed?.Reset();
                                deck.Metronome?.Seek(seconds);
                                SyncBusFramesToDeck(deck);
                                RefreshScheduledBusTransition();
                            }
                            catch (Exception ex)
                            {
                                Serilog.Log.Warning(ex, "[AudioPlayerService] Exact seek failed for {File}", deck.FilePath);
                            }
                        }
                    }
                    finally
                    {
                        lock (deck.SeekLock) deck.SeekWorkerRunning = false;
                        if (wasPlaying && !deck.IsDisposed && ReferenceEquals(_current, deck)) _mixBus.IsPaused = false;
                    }
                });
            }
        }

        private void SyncBusFramesToDeck(Deck deck)
        {
            if (deck.AudioFile == null) return;
            double speed = Math.Max(0.01, deck.VariSpeed?.Speed ?? 1.0);
            long frames = (long)Math.Round(((deck.Hold?.PlayedSeconds ?? deck.TrackSeconds) / speed) * _mixBus.WaveFormat.SampleRate);
            _mixBus.SetRenderedFrames(frames);
        }

        public int Volume
        {
            get => (int)(_masterVolumeFraction * 100);
            set
            {
                _masterVolumeFraction = Math.Clamp(value / 100f, 0f, 1f);
                _mixBus.MasterVolume = _masterVolumeFraction;
                if (_current?.Gain != null && !_isCrossfading)
                {
                    _current.Gain.Volume = _masterVolumeFraction * _current.LoudnessGain;
                }
            }
        }

        /// <summary>
        /// Enables/disables the Cue Forge metronome click on the current deck, scheduled from the
        /// beat grid (issue #222). A pass-through when disabled.
        /// </summary>
        public void SetMetronome(IReadOnlyList<double>? beatTimes, double downbeatSeconds, bool enabled)
        {
            Deck? current;
            lock (_deckLock) { current = _current; }
            if (current?.Metronome == null) return;
            if (beatTimes is { Count: > 0 }) current.Metronome.SetGrid(beatTimes, downbeatSeconds);
            current.Metronome.Enabled = enabled;
        }

        public bool IsVisualizerActive { get; private set; }

        private int _visualizerAttachCount;

        /// <summary>
        /// Was never called from anywhere, which is why IsVisualizerActive stayed permanently
        /// false — the FFT/spectrum computation it gates ran unconditionally for every playing
        /// track regardless of whether a visualizer control was ever going to render it. Wired
        /// from VibeVisualizer/OrbitVisualizerCanvas's OnAttachedToVisualTree. Reference-counted
        /// so two simultaneously-visible visualizer instances don't have one's detach turn the
        /// flag off while the other is still showing.
        /// </summary>
        public void NotifyVisualizerAttached()
        {
            IsVisualizerActive = System.Threading.Interlocked.Increment(ref _visualizerAttachCount) > 0;
        }

        public void NotifyVisualizerDetached()
        {
            var count = System.Threading.Interlocked.Decrement(ref _visualizerAttachCount);
            if (count < 0)
            {
                // Defensive: an unmatched Detached call (shouldn't happen if every control pairs
                // Attached/Detached correctly) — clamp so a stray extra call can't push future
                // legitimate attach/detach pairs permanently out of sync.
                System.Threading.Interlocked.Exchange(ref _visualizerAttachCount, 0);
                count = 0;
            }
            IsVisualizerActive = count > 0;
        }

        public void Play(string filePath, double? trackLoudnessLufs = null, double? fileBpm = null) => OpenDevice(filePath, autoPlay: true, trackLoudnessLufs, fileBpm);

        /// <summary>
        /// Opens the file and initializes the output device without starting playback.
        /// Callers that just need a track "hot and ready" (e.g. Cue Forge loading a track
        /// before the user presses play) should use this instead of Play() — a
        /// Play()-then-immediately-Pause() sequence still lets a moment of real audio through
        /// the WASAPI buffer before the pause takes effect, which is audible as a brief blip.
        /// </summary>
        public void LoadWithoutPlaying(string filePath, double? trackLoudnessLufs = null, double? fileBpm = null) => OpenDevice(filePath, autoPlay: false, trackLoudnessLufs, fileBpm);

        /// <summary>
        /// Opens and initializes the output device for the track that will play next, without
        /// making any sound, so the transition when the current track ends can be a near-instant
        /// swap (gapless) or a timed overlap (crossfade) instead of a cold file-open that causes
        /// an audible gap. Call this as soon as the next track is known (e.g. right after the
        /// current one starts), well before playback is expected to reach it.
        /// </summary>
        public void PreloadNext(string filePath, double? trackLoudnessLufs = null, SLSKDONET.Models.Timeline.TransitionModel? transition = null, double? transitionBpm = null,
            double? sourceTriggerSeconds = null, double? targetTriggerSeconds = null, string? presetName = null)
        {
            lock (_deckLock)
            {
                if (_current == null) return;
                if (_nextFilePath == filePath && _next != null) return; // already preloaded
            }

            CancelPreload();

            try
            {
                var deck = CreateDeck(filePath, trackLoudnessLufs);
                deck.Gain!.Volume = 0f;
                deck.PendingTransition = transition;
                deck.PendingTransitionBpm = transitionBpm is > 0 ? transitionBpm.Value : 128.0;
                if (transitionBpm is > 0) deck.FileBpm = transitionBpm;
                deck.PendingTransitionPresetName = presetName;
                deck.PendingEnhancedPlan = null;
                deck.PendingSourceTriggerSeconds = sourceTriggerSeconds;
                deck.PendingTargetTriggerSeconds = targetTriggerSeconds;
                if (targetTriggerSeconds is > 0 && deck.AudioFile != null)
                {
                    // Not CurrentTime directly: on FLAC/M4A a seek on an unread file is dropped and
                    // the incoming track started at 0:00 instead of its mix-in point (ExactSeek).
                    deck.SeekInBackground(targetTriggerSeconds.Value);
                }
                lock (_deckLock)
                {
                    // A Stop()/Play() may have landed while the file was opening; never park a deck
                    // the service no longer has a current track for (it would play on promote).
                    if (_current == null || _next != null)
                    {
                        deck.Dispose();
                        return;
                    }
                    _next = deck;
                    _nextFilePath = filePath;
                }
                RefreshScheduledBusTransition();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[AudioPlayerService] Preload failed for {File}", filePath);
                lock (_deckLock)
                {
                    _next = null;
                    _nextFilePath = null;
                }
            }
        }

        /// <summary>
        /// Attaches (or clears) a Mix transition — including its analysis-suggested/saved
        /// trigger points — on the already-preloaded next deck, without reopening the file. Used
        /// when the file was already hot before the async saved-transition lookup
        /// (<see cref="ViewModels.PlayerViewModel.SchedulePreloadNext"/>) resolves — avoids a
        /// second PreloadNext call re-triggering CreateDeck's early-return guard for a filename
        /// that's already preloaded.
        /// </summary>
        public void SetPendingTransitionForNext(string filePath, SLSKDONET.Models.Timeline.TransitionModel? transition, double? transitionBpm,
            double? sourceTriggerSeconds = null, double? targetTriggerSeconds = null, string? presetName = null, double? outgoingBpm = null,
            EnhancedMixPlan? enhanced = null)
        {
            Deck? next;
            bool crossfading;
            lock (_deckLock)
            {
                if (_next == null || _nextFilePath != filePath) return;
                next = _next;
                crossfading = _isCrossfading;
            }

            next.PendingSourceBpm = outgoingBpm is > 0 ? outgoingBpm : null;
            if (transitionBpm is > 0) next.FileBpm = transitionBpm;
            if (outgoingBpm is > 0)
            {
                // Recorded only; changing speed mid-track would be an audible jump.
                lock (_deckLock) { if (_current is { FileBpm: null } cur) cur.FileBpm = outgoingBpm; }
            }
            next.PendingTransition = transition;
            next.PendingTransitionBpm = transitionBpm is > 0 ? transitionBpm.Value : 128.0;
            next.PendingTransitionPresetName = presetName;
            next.PendingEnhancedPlan = enhanced;
            next.PendingSourceTriggerSeconds = sourceTriggerSeconds;
            next.PendingTargetTriggerSeconds = targetTriggerSeconds;

            // Guarded against re-seeking a deck that's already actively playing: this method is
            // called once the async saved/suggested-transition lookup resolves (see
            // PlayerViewModel.SchedulePreloadNext), which can land well after the crossfade has
            // already started for this exact deck if that lookup takes long enough (a real risk
            // now that the Auto-suggestion path does its own DB round-trips — see
            // PlayerViewModel.AttachSavedTransitionAsync). Seeking AudioFile.CurrentTime on a
            // NAudio device that's mid-playback doesn't just jump the position cleanly — it can
            // corrupt/stall the live output entirely, which showed up as "the incoming track sits
            // there and stops" right around when the crossfade finished. Once _isCrossfading is
            // true for this deck, it's too late to safely reposition it — better to let it keep
            // playing from wherever it already is than risk killing it.
            if (!crossfading && targetTriggerSeconds is > 0 && next.AudioFile != null)
            {
                var total = next.AudioFile.TotalTime.TotalSeconds;
                if (targetTriggerSeconds.Value < total)
                {
                    next.SeekInBackground(targetTriggerSeconds.Value);
                }
            }
            else if (!crossfading && transition == null && targetTriggerSeconds == null
                && next.AudioFile != null && next.AudioFile.CurrentTime.TotalSeconds > 0.05)
            {
                next.SeekInBackground(0);
            }
            RefreshScheduledBusTransition();
        }

        /// <summary>Where the scheduled mix starts in the current track, in its own seconds; null when none.</summary>
        public double? ScheduledMixStartSeconds { get; private set; }

        /// <summary>How long the scheduled mix lasts, in seconds; null when none.</summary>
        public double? ScheduledMixDurationSeconds { get; private set; }

        /// <summary>
        /// Undoes a mix that is playing: the incoming track stops and goes back to its mix-in point,
        /// still preloaded, and the current track plays on from <paramref name="outgoingSeconds"/>.
        /// The mix is scheduled again from there, so it plays again when the current track reaches
        /// its mix-out point. False when no mix is playing.
        /// </summary>
        public bool AbortMix(double outgoingSeconds)
        {
            Deck? current, next;
            lock (_deckLock)
            {
                current = _current;
                next = _next;
                if (!_isCrossfading || current?.AudioFile == null || next?.AudioFile == null) return false;
                _isCrossfading = false;
                _crossfadeProgress = 0;
                if (LiveMix is { } undone) LiveMix = undone with { IsRunning = false }; // re-armed by the seek below
            }
            // Under the bus lock: after this the incoming deck isn't read, so it can be repositioned.
            _mixBus.CancelScheduledTransition();
            double mixIn = next.PendingTargetTriggerSeconds is double t && t < next.AudioFile.TotalTime.TotalSeconds ? t : 0;
            next.SeekInBackground(mixIn);

            double total = current.AudioFile.TotalTime.TotalSeconds;
            if (total > 0)
                Position = (float)(Math.Clamp(outgoingSeconds, 0, total) / total); // re-schedules the mix
            Serilog.Log.Information("[Mix] Mix undone: back to {Seconds:0.0}s in the outgoing track", outgoingSeconds);
            return true;
        }

        /// <summary>Discards any preloaded next track (e.g. the queue changed before it was needed).</summary>
        public void CancelPreload()
        {
            Deck? next;
            bool wasCrossfading;
            lock (_deckLock)
            {
                next = _next;
                wasCrossfading = _isCrossfading;
                _next = null;
                _nextFilePath = null;
                _isCrossfading = false;
                _crossfadeProgress = 0;
            }
            _mixBus.CancelScheduledTransition();
            SetLiveMix(null);
            next?.Dispose();
            if (wasCrossfading)
                CrossfadeEnded?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Time to get the incoming track to its mix-in point before "Mix now" starts on a bar.</summary>
        private const double SyncLeadSeconds = 0.3;

        /// <summary>Starts a smooth transition immediately into the already-preloaded next track.</summary>
        public bool TriggerMixNow(double? durationSeconds = null)
        {
            Deck? current, next;
            lock (_deckLock)
            {
                current = _current;
                next = _next;
                if (current?.AudioFile == null || next?.BusDeck == null || _isCrossfading || !IsPlaying)
                    return false;
            }

            double nowSeconds = current.TrackSeconds, startSeconds = nowSeconds, nudge = 0;
            // Sync waits for the next bar of the playing track, so the new one comes in on the beat.
            if (GridsToAlign(current, next) is { } grids)
            {
                startSeconds = BeatSync.NextBar(grids.Outgoing, nowSeconds + SyncLeadSeconds, grids.Incoming, MixInSeconds(next));
                nudge = NudgeOf(next, startSeconds);
            }
            double plannedSeconds = startSeconds;
            startSeconds = Math.Max(nowSeconds, startSeconds - (nudge / 1000 * Math.Max(0.01, current.VariSpeed?.Speed ?? 1.0)));
            double remainingSeconds = Math.Max(0, current.AudioFile.TotalTime.TotalSeconds - startSeconds);
            if (remainingSeconds < 0.5)
                return false;

            current.Hold?.Set(null); // the loop belongs to the planned mix point
            double desired = durationSeconds ?? Math.Clamp(TransitionSeconds(current, next), 2.0, 16.0);
            double effectiveSeconds = Math.Min(desired, remainingSeconds);
            if (effectiveSeconds < 0.5)
                return false;

            if (next.PendingTargetTriggerSeconds is > 0
                && next.AudioFile != null
                && next.PendingTargetTriggerSeconds.Value < next.AudioFile.TotalTime.TotalSeconds
                && Math.Abs(next.AudioFile.CurrentTime.TotalSeconds - next.PendingTargetTriggerSeconds.Value) > 0.05)
            {
                next.SeekInBackground(next.PendingTargetTriggerSeconds.Value);
            }

            long durationFrames = Math.Max(1, (long)Math.Round(effectiveSeconds * _mixBus.WaveFormat.SampleRate));
            var pendingTransition = next.PendingTransition;
            var region = pendingTransition != null
                ? AutoMixBusSampleProvider.BuildRegion(pendingTransition, durationFrames)
                : null;
            double speed = Math.Max(0.01, current.VariSpeed?.Speed ?? 1.0);
            double beatBpm = next.PendingSourceBpm is double outBpm && outBpm > 0
                ? outBpm * speed
                : next.PendingTransitionBpm;

            var scheduled = new ScheduledMixTransition
            {
                Incoming = next.BusDeck,
                StartFrame = _mixBus.ActiveRenderedFrames,
                StartSourceSeconds = startSeconds > nowSeconds ? current.PlayedSeconds + startSeconds - current.TrackSeconds : null,
                DurationFrames = durationFrames,
                Region = region,
                PresetName = next.PendingTransitionPresetName ?? "Quick Mix",
                Enhanced = next.PendingEnhancedPlan,
                DurationSeconds = effectiveSeconds,
                FilterStartHz = pendingTransition?.FilterStartFrequency ?? 20_000f,
                FilterEndHz = pendingTransition?.FilterEndFrequency ?? 300f,
                FilterSweepRising = pendingTransition?.FilterSweepRising ?? false,
                BeatDurationSeconds = 60.0 / Math.Max(1.0, beatBpm),
            };
            next.MixNowArmed = true;
            SetLiveMix(DescribeMix(current, next, scheduled, plannedSeconds) with { OutgoingStartSeconds = startSeconds, NudgeMilliseconds = nudge });
            _mixBus.ScheduleTransition(scheduled);

            return true;
        }

        private void OpenDevice(string filePath, bool autoPlay, double? trackLoudnessLufs = null, double? fileBpm = null)
        {
            Stop();

            try
            {
                // Match the mix bus to the output device's current sample rate once per session
                // (no-op once _sharedOutput is open, so tracks with different rates never restart the device).
                EnsureSessionBusRate();
                var deck = CreateDeck(filePath, trackLoudnessLufs);
                deck.FileBpm = fileBpm is > 0 ? fileBpm : null;
                HoldTempoOf(deck, atItsOwnTempo: true);
                if (deck.VariSpeed != null) deck.VariSpeed.Speed = RestSpeed(deck);
                deck.Gain!.Volume = _masterVolumeFraction * deck.LoudnessGain;
                _mixBus.MasterVolume = _masterVolumeFraction;
                _mixBus.SetActiveDeck(deck.BusDeck, 0);
                _mixBus.IsPaused = !autoPlay;
                lock (_deckLock)
                {
                    _current = deck;
                }
                var output = EnsureSharedOutput();
                deck.AnchorDisplayHere();
                if (autoPlay) output.Play();
                LengthChanged?.Invoke(this, (long)deck.AudioFile!.TotalTime.TotalMilliseconds);
                PausableChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[AudioPlayerService] Playback error");
                throw;
            }
        }

        /// <summary>
        /// Builds an output device honoring the user's configured audio-output mode/device
        /// (Settings → Advanced → Audio Output — WaveOut/WASAPI-Shared/WASAPI-Exclusive/ASIO),
        /// falling back to the previous hardcoded WASAPI-Shared behavior if the configured
        /// device/driver fails to open (e.g. an ASIO driver that's since been uninstalled).
        /// </summary>
        private IWavePlayer CreateConfiguredOutputDevice(ISampleProvider source)
        {
            var mode = Enum.TryParse<AudioOutputMode>(_config.AudioOutputMode, out var parsed)
                ? parsed
                : AudioOutputMode.WasapiShared;
            var attempts = BuildOutputAttempts(mode, _config.AudioOutputDeviceName, AudioOutputBackend.Current);
            var output = OpenFirstAvailable(attempts, source, out var fallback);
            if (fallback != null)
            {
                Serilog.Log.Warning(fallback.Reason, "[AudioPlayerService] Configured output {Configured} failed; playing on {Fallback}",
                    fallback.Configured, fallback.Actual);
                OutputFellBack?.Invoke(this, fallback);
            }
            return output;
        }

        /// <summary>
        /// The outputs to try, in order, for the configured mode and device: the configured one, then
        /// the same device in WASAPI shared mode, then the OS default. Construction rarely fails —
        /// Init is where a busy/unsupported device throws, so <see cref="OpenFirstAvailable"/> includes
        /// Init in each attempt.
        /// <para>The shared-mode retry only applies to WASAPI device names. In ASIO mode the stored
        /// name is an ASIO <em>driver</em> name, which never matches a WASAPI endpoint, so that retry
        /// used to land silently on the Windows default device under a misleading label. An ASIO
        /// driver allows one stream, so this is exactly what happens to a mix's incoming deck.</para>
        /// </summary>
        internal static List<(string Label, Func<IWavePlayer> Create)> BuildOutputAttempts(
            AudioOutputMode mode, string? deviceName, IAudioOutputBackend backend)
        {
            var attempts = new List<(string Label, Func<IWavePlayer> Create)>
            {
                ($"{mode}/{deviceName ?? "default"}", () => backend.CreateDevice(mode, deviceName)),
            };
            if (mode is not (AudioOutputMode.WasapiShared or AudioOutputMode.Asio) && deviceName != null)
                attempts.Add(($"WasapiShared/{deviceName}", () => backend.CreateSharedDevice(deviceName, 50)));
            attempts.Add(("System default output", () => backend.CreateDefaultFallbackDevice(100)));
            return attempts;
        }

        /// <summary>Opens the first attempt whose device constructs and initialises. <paramref name="fallback"/>
        /// is set when that wasn't the first (configured) attempt. Throws when none opens.</summary>
        internal static IWavePlayer OpenFirstAvailable(
            IReadOnlyList<(string Label, Func<IWavePlayer> Create)> attempts, ISampleProvider source,
            out OutputFallbackEventArgs? fallback)
        {
            fallback = null;
            Exception? last = null;
            for (int i = 0; i < attempts.Count; i++)
            {
                var (label, create) = attempts[i];
                IWavePlayer? output = null;
                try
                {
                    output = create();
                    output.Init(source);
                    if (i > 0)
                    {
                        fallback = new OutputFallbackEventArgs
                        {
                            Configured = attempts[0].Label,
                            Actual = label,
                            ConfiguredIsAsio = attempts[0].Label.StartsWith(nameof(AudioOutputMode.Asio) + "/", StringComparison.Ordinal),
                            Reason = last,
                        };
                    }
                    return output;
                }
                catch (Exception ex)
                {
                    output?.Dispose();
                    last = ex;
                }
            }
            throw new InvalidOperationException("No audio output device could be opened.", last);
        }

        /// <summary>Configures the 3-band master listening EQ (#694).</summary>
        public void SetListeningEq(bool enabled, float lowDb, float midDb, float highDb)
        {
            _listeningEqEnabled = enabled;
            _listeningEqLowDb = lowDb;
            _listeningEqMidDb = midDb;
            _listeningEqHighDb = highDb;
            _listeningEq?.Configure(enabled, lowDb, midDb, highDb);
        }

        private ListeningEqSampleProvider CreateListeningEq(ISampleProvider source)
        {
            var eq = new ListeningEqSampleProvider(source);
            eq.Configure(_listeningEqEnabled, _listeningEqLowDb, _listeningEqMidDb, _listeningEqHighDb);
            return eq;
        }

        /// <summary>Opens the single shared audio output device feeding <see cref="_listeningEq"/> (#600 MX1, #694).</summary>
        private IWavePlayer EnsureSharedOutput()
        {
            if (_sharedOutput != null) return _sharedOutput;
            // Never touch output.Volume. On NAudio's WasapiOut that property is the DEVICE's Windows
            // master volume (AudioEndpointVolume), not a per-stream level. All real gain — master
            // volume, crossfades, loudness — goes through deck.Gain / _mixBus.MasterVolume.
            _sharedOutput = OutputFactory?.Invoke(_listeningEq) ?? CreateConfiguredOutputDevice(_listeningEq);
            RefreshOutputDelay();
            return _sharedOutput;
        }

        /// <summary>
        /// Moves the single shared mix-bus output onto the output device now selected in Settings,
        /// updating the mixer sample rate if the new device runs at a different rate, and keeping
        /// position and play/pause state. This is the only path that restarts the audio device.
        /// </summary>
        public void ApplyOutputSettings()
        {
            var old = _sharedOutput;
            if (old == null) return;
            try
            {
                bool wasPlaying = old.PlaybackState == PlaybackState.Playing && !_mixBus.IsPaused;
                int newRate = ResolveSessionSampleRate();
                if (newRate != _mixBus.WaveFormat.SampleRate)
                {
                    var oldBus = _mixBus;
                    oldBus.IsPaused = true;
                    DetachMixBusEvents(oldBus);

                    var newBus = CreateMixBus(newRate);
                    Deck? current, next;
                    lock (_deckLock)
                    {
                        current = _current;
                        next = _next;
                    }
                    if (current?.Metering != null && current.Gain != null)
                    {
                        current.BusDeck = BuildBusDeck(current, newBus);
                        double speed = Math.Max(0.01, current.VariSpeed?.Speed ?? 1.0);
                        long frames = (long)Math.Round(((current.Hold?.PlayedSeconds ?? current.TrackSeconds) / speed) * newRate);
                        newBus.SetActiveDeck(current.BusDeck, frames);
                    }
                    if (next?.Metering != null && next.Gain != null)
                    {
                        next.BusDeck = BuildBusDeck(next, newBus);
                    }
                    newBus.IsPaused = !wasPlaying;
                    _mixBus = newBus;
                    _listeningEq = CreateListeningEq(_mixBus);
                    RefreshScheduledBusTransition();
                    Serilog.Log.Information("[AudioPlayerService] Mix bus updated to new output device rate: {Rate} Hz", newRate);
                }

                var fresh = OutputFactory?.Invoke(_listeningEq) ?? CreateConfiguredOutputDevice(_listeningEq);
                _sharedOutput = fresh;
                try { old.Stop(); }
                catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Stopping previous output device"); }
                old.Dispose();
                RefreshOutputDelay();
                Deck? playing;
                lock (_deckLock) { playing = _current; }
                playing?.AnchorDisplayHere();
                if (wasPlaying) fresh.Play();
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[AudioPlayerService] Switching output device failed");
            }
        }

        private MixBusDeck BuildBusDeck(Deck deck, AutoMixBusSampleProvider bus) => new()
        {
            Source = bus.AdaptToBusFormat(deck.Metering!),
            Gain = deck.Gain!,
            Eq = deck.Eq,
            Fx = deck.Fx,
            GetSpeed = deck.VariSpeed != null ? () => deck.VariSpeed.Speed : null,
            SetSpeed = deck.VariSpeed != null ? s => deck.VariSpeed.Speed = s : null,
            GetRestSpeed = () => RestSpeed(deck),
            TakeNudged = deck.VariSpeed != null ? deck.VariSpeed.TakeNudged : null,
            LoudnessGain = deck.LoudnessGain,
            PrepareBeforeStart = () =>
            {
                deck.WaitForSeek();
                Deck? cur;
                lock (_deckLock) cur = _current;
                if (cur != null && !ReferenceEquals(cur, deck))
                    ApplyTempoSync(cur, deck);
                double inSpeed = Math.Max(0.01, deck.VariSpeed?.Speed ?? 1.0);
                double inSec = deck.AudioFile?.CurrentTime.TotalSeconds ?? 0;
                deck.BusDeck!.InitialFrameOffset = (long)Math.Round((inSec / inSpeed) * bus.WaveFormat.SampleRate);
            },
            Tag = deck,
        };

        /// <summary>
        /// Loudness normalization à la ReplayGain, using each track's already-analyzed integrated
        /// loudness (or a quick non-blocking stream estimate when LUFS hasn't been analysed yet).
        /// Deliberately attenuation-only: never boosts a quiet track above unity gain.
        /// </summary>
        internal static float ComputeLoudnessGainForTarget(bool enabled, double targetLufs, double? trackLoudnessLufs)
        {
            // AsLufs rejects legacy values (Essentia's 0–1 average_loudness was stored as "LUFS"
            // before re-analysis; treating 0.8 as LUFS cut every such track by ~15 dB).
            if (!enabled
                || SLSKDONET.Services.AudioAnalysis.IntegratedLoudnessMeter.AsLufs(trackLoudnessLufs) is not double lufs)
                return 1f;

            var gainDb = Math.Min(0.0, targetLufs - lufs);
            return (float)Math.Pow(10.0, gainDb / 20.0);
        }

        /// <summary>
        /// Room every deck leaves on the mix bus so a second track fits on top. Without it a hot master fills the bus
        /// on its own: the moment the next track came in, the limiter turned the whole mix down, so the playing track
        /// dropped by 2.7 dB on average (4.6 at worst) and a double drop landed quieter than the track before it.
        /// With 5 dB the playing track moves by 0.3 dB (12 random library pairs, 2026-12-21). It is constant, never
        /// only during a mix, because a level that changes when a mix starts is exactly what must not be heard.
        /// </summary>
        internal const double MixHeadroomDb = -5.0;

        /// <summary>At or below this loudness two tracks already fit on the bus together.</summary>
        private const double RoomyLufs = -10.0;

        /// <summary>A deck's gain: loudness normalisation, plus the mix headroom as far as normalisation doesn't leave it already.</summary>
        internal static float ComputeDeckGain(bool normalise, double targetLufs, double? trackLoudnessLufs)
        {
            double headroomDb = normalise ? Math.Clamp(RoomyLufs - targetLufs, MixHeadroomDb, 0.0) : MixHeadroomDb;
            return ComputeLoudnessGainForTarget(normalise, targetLufs, trackLoudnessLufs) * (float)Math.Pow(10.0, headroomDb / 20.0);
        }

        private float ComputeLoudnessGain(double? trackLoudnessLufs) =>
            ComputeDeckGain(_config.LoudnessNormalizationEnabled, _config.LoudnessNormalizationTargetLufs, trackLoudnessLufs);

        private Deck CreateDeck(string filePath, double? trackLoudnessLufs = null)
        {
            // PlayableAudio: files Windows can't decode (some FLAC/Opus/Ogg) play from an
            // ffmpeg-decoded WAV instead of failing to load. FilePath is what is actually read,
            // so ExactSeek knows whether a decode-forward seek is needed.
            var reader = SLSKDONET.Services.Audio.PlayableAudio.Open(filePath, out var playablePath);
            double? effectiveLufs = trackLoudnessLufs;
            if (_config.LoudnessNormalizationEnabled
                && SLSKDONET.Services.AudioAnalysis.IntegratedLoudnessMeter.AsLufs(effectiveLufs) is null)
            {
                try
                {
                    effectiveLufs = SLSKDONET.Services.AudioAnalysis.IntegratedLoudnessMeter
                        .EstimateQuickLufsFromStream(reader);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "[AudioPlayerService] Quick loudness estimate failed for {File}; using unity gain.", filePath);
                }
            }

            var deck = new Deck
            {
                FilePath = playablePath,
                SourcePath = filePath,
                AudioFile = reader,
                LoudnessGain = ComputeLoudnessGain(effectiveLufs),
                SeekAction = SeekActionOverride,
            };

            // Set up channel and resampler for pitch (turntable style)
            var sampleChannel = new SampleChannel(deck.AudioFile, true);

            // 0. Vari-speed for pitch control: reads the channel at a variable rate via linear
            // interpolation, so speeding up/slowing down raises/lowers pitch just like a real
            // turntable/CDJ pitch fader (as opposed to tempo-only time-stretching).
            deck.Hold = new SLSKDONET.Services.Audio.HoldLoopSampleProvider(sampleChannel, () => deck.AudioFile?.CurrentTime.TotalSeconds ?? 0);
            deck.VariSpeed = new VariSpeedSampleProvider(deck.Hold) { Speed = _pitch };

            // 0.5. Live per-band gain stage — inert (Active=false) outside a Mix transition
            // window; AdvanceCrossfade turns it on and drives its gains for presets that need
            // more than a plain volume crossfade (Blend/Wave/Melt).
            deck.Eq = new ThreeBandGainProvider(deck.VariSpeed);
            deck.Fx = new TransitionFxSampleProvider(deck.Eq);

            // 0.6. Metronome click (Cue Forge audition) — always in the chain, pass-through until enabled.
            deck.Metronome = new SLSKDONET.Services.Audio.MetronomeSampleProvider(deck.Fx, Array.Empty<double>(), 0);

            // 0.75. In-process gain stage — see the Deck.Gain field doc for why this, and not
            // Output.Volume, is what master volume/crossfade/loudness-normalization drive.
            deck.Gain = new NAudio.Wave.SampleProviders.VolumeSampleProvider(deck.Metronome) { Volume = 1f };

            // 1. Intercept for FFT (Spectrum). Only forwarded upstream while this deck is the
            // active one, so a preloaded/promoted deck seamlessly takes over the visualizer.
            var fftProvider = new FftSampleProvider(deck.Gain, 2048, magnitudes =>
            {
                if (ReferenceEquals(_current, deck)) SpectrumChanged?.Invoke(this, magnitudes);
            }, isActive: () => IsVisualizerActive,
            onWaveform: samples =>
            {
                if (ReferenceEquals(_current, deck)) WaveformChanged?.Invoke(this, samples);
            });

            // 2. Wrap in Metering for VU
            deck.Metering = new MeteringSampleProvider(fftProvider);
            deck.Metering.StreamVolume += (s, e) =>
            {
                if (!ReferenceEquals(_current, deck)) return;

                // Throttle VU meter updates to reduce event marshalling overhead
                _vuMeterSkipCounter++;
                if (_vuMeterSkipCounter >= VU_METER_SKIP_FRAMES)
                {
                    _vuMeterSkipCounter = 0;
                    AudioLevelsChanged?.Invoke(this, new AudioLevelsEventArgs
                    {
                        Left = e.MaxSampleValues[0],
                        Right = e.MaxSampleValues.Length > 1 ? e.MaxSampleValues[1] : e.MaxSampleValues[0]
                    });
                }
            };

            deck.BusDeck = BuildBusDeck(deck, _mixBus);
            deck.OnDisposed = ForgetDeck;
            lock (_deckLock)
            {
                _liveDecks.Add(deck);
            }
            return deck;
        }

        /// <summary>Makes the preloaded deck the active one and disposes the deck that just finished.</summary>
        private void PromoteNextDeck(Deck finishedDeck)
        {
            Deck? promoted;
            lock (_deckLock)
            {
                // Only the deck that is actually current may hand over. A PlaybackStopped for an
                // already-replaced deck must never touch _next: it belongs to whatever plays now.
                if (!ReferenceEquals(_current, finishedDeck)) return;
                if (finishedDeck.IsDisposed) return;

                promoted = _next;
                _next = null;
                _nextFilePath = null;
                if (promoted?.Output == null) return;

                _current = promoted;
            }

            if (promoted.Gain != null) promoted.Gain.Volume = _masterVolumeFraction * promoted.LoudnessGain;
            if (promoted.Output.PlaybackState != PlaybackState.Playing)
            {
                promoted.WaitForSeek();
                promoted.Output.Play();
            }

            LengthChanged?.Invoke(this, (long)(promoted.AudioFile?.TotalTime.TotalMilliseconds ?? 0));

            // Disposing the finished deck's WasapiOut synchronously, here, on the timer thread —
            // in the same call stack that just started/confirmed the newly-promoted deck's own
            // WasapiOut is playing — has been observed to silently kill the PROMOTED deck's
            // playback moments later: its PlaybackState keeps reporting Playing and its volume
            // stays at 1, but AudioFile.CurrentTime simply stops advancing forever (confirmed via
            // live logging — position frozen at the exact promotion timestamp, five-plus minutes
            // later, with no further PlaybackStopped/EndReached ever firing). Deck.Dispose() calls
            // Output.Stop() first, which blocks waiting for that WasapiOut's dedicated event-sync
            // thread to exit — doing that immediately adjacent to another WasapiOut instance
            // starting up on the timer thread is exactly the kind of ordering NAudio/WASAPI is
            // fragile about. Deferring disposal to a background thread, decoupled from this call
            // stack, avoids whatever race that ordering was hitting.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    finishedDeck.Dispose();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "[AudioPlayerService] Deferred disposal of finished deck failed");
                }
            });

            TrackAdvanced?.Invoke(this, EventArgs.Empty);
        }

        // Custom FFT Provider (Inline for simplicity or could be moved)
        /// <summary>
        /// Taps the playing signal for the visualizers: a mono downmix, windowed and FFT'd off the
        /// audio thread. The downmix matters — this used to FFT the raw interleaved stereo stream
        /// (L,R,L,R…), which folds the two channels into one sequence and scrambles the frequency
        /// axis every visualizer reads. Also hands out the time-domain block (oscilloscope preset).
        /// </summary>
        private class FftSampleProvider : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly int _fftSize;
            private readonly int _channels;
            private readonly Action<float[]> _onFftCalculated;
            private readonly Action<float[]>? _onWaveform;
            private readonly float[] _buffer;
            private readonly float[] _processingBuffer;
            private readonly System.Numerics.Complex[] _complexBuffer;
            private readonly float[] _window;
            private int _pos;
            private int _fftBusy;
            private float _frameSum;
            private int _frameChannel;
            private readonly Func<bool> _isActive;

            public WaveFormat WaveFormat => _source.WaveFormat;

            public FftSampleProvider(ISampleProvider source, int fftSize, Action<float[]> onFftCalculated, Func<bool>? isActive = null, Action<float[]>? onWaveform = null)
            {
                _source = source;
                _fftSize = fftSize;
                _channels = Math.Max(1, source.WaveFormat.Channels);
                _onFftCalculated = onFftCalculated;
                _onWaveform = onWaveform;
                _buffer = new float[fftSize];
                _processingBuffer = new float[fftSize];
                _complexBuffer = new System.Numerics.Complex[fftSize];
                _window = new float[fftSize];
                for (int i = 0; i < fftSize; i++)
                    _window[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (fftSize - 1)))); // Hann
                _isActive = isActive ?? (() => true);
            }

            public int Read(float[] buffer, int offset, int count)
            {
                int read = _source.Read(buffer, offset, count);

                // No visualizer attached — skip the work, and restart from a clean window later.
                if (!_isActive())
                {
                    _pos = 0;
                    _frameSum = 0;
                    _frameChannel = 0;
                    return read;
                }

                for (int i = 0; i < read; i++)
                {
                    // Frames can straddle Read calls, so the channel position carries over.
                    _frameSum += buffer[offset + i];
                    if (++_frameChannel < _channels) continue;

                    _buffer[_pos++] = _frameSum / _channels;
                    _frameSum = 0;
                    _frameChannel = 0;

                    if (_pos >= _fftSize)
                    {
                        // Skip this block if the previous FFT is still running.
                        if (System.Threading.Interlocked.CompareExchange(ref _fftBusy, 1, 0) == 0)
                        {
                            Array.Copy(_buffer, _processingBuffer, _fftSize);
                            _ = System.Threading.Tasks.Task.Run(PerformFft);
                        }
                        // 50% overlap: keep the second half as the start of the next window, so a
                        // new spectrum arrives every ~23 ms instead of every ~46 ms.
                        int half = _fftSize / 2;
                        Array.Copy(_buffer, half, _buffer, 0, half);
                        _pos = half;
                    }
                }

                return read;
            }

            private void PerformFft()
            {
                try
                {
                    _onWaveform?.Invoke((float[])_processingBuffer.Clone());

                    for (int i = 0; i < _fftSize; i++)
                        _complexBuffer[i] = new System.Numerics.Complex(_processingBuffer[i] * _window[i], 0);

                    MathNet.Numerics.IntegralTransforms.Fourier.Forward(_complexBuffer, MathNet.Numerics.IntegralTransforms.FourierOptions.NoScaling);

                    var magnitude = new float[_fftSize / 2];
                    for (int i = 0; i < magnitude.Length; i++)
                        magnitude[i] = (float)_complexBuffer[i].Magnitude;

                    _onFftCalculated(magnitude);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Debug(ex, "Visualizer FFT block failed");
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _fftBusy, 0);
                }
            }
        }

        /// <summary>
        /// Reads its source at a variable rate using a 16-tap Kaiser-windowed sinc polyphase
        /// resampler (#601 MX2), producing a turntable/CDJ-style varispeed effect:
        /// <see cref="Speed"/> above 1.0 plays faster and higher-pitched, below 1.0 slower and
        /// lower-pitched — speed and pitch always move together, like a DJ pitch fader.
        /// Speed can be changed at any time with no audible discontinuity and zero group delay.
        /// </summary>
        internal class VariSpeedSampleProvider : ISampleProvider
        {
            private const int Taps = 16;
            private const int HalfTaps = Taps / 2; // 8: taps span [baseFrame - 7 .. baseFrame + 8]
            private const int Phases = 256;
            private static readonly float[][] PolyphaseTable = BuildPolyphaseTable();

            private readonly ISampleProvider _source;
            private readonly int _channels;
            private float[] _sourceBuffer = Array.Empty<float>();
            private int _sourceFrameCount; // valid frames currently held in _sourceBuffer
            private double _readPosition;  // fractional frame index into _sourceBuffer
            private bool _sourceExhausted;

            /// <summary>1.0 = normal speed/pitch. Typical DJ pitch-fader range is ~0.92–1.08.</summary>
            public double Speed { get; set; } = 1.0;

            /// <summary>How much faster or slower a nudge plays: about two thirds of a semitone, twice that for a big one.</summary>
            private const double NudgeRate = 0.04, BigNudgeRate = 0.08, BigNudgeSeconds = 0.06;
            private readonly object _nudgeGate = new();
            private double _toNudge, _nudged;

            /// <summary>Gets ahead of where it would be by this many heard seconds (below 0: falls behind), by playing a
            /// little faster or slower for a moment, like a hand on a turntable. Nothing is skipped, so nothing clicks.</summary>
            public void Nudge(double seconds) { lock (_nudgeGate) _toNudge += seconds; }

            /// <summary>File seconds gained or lost this way since the last call.</summary>
            public double TakeNudged()
            {
                lock (_nudgeGate) { double nudged = _nudged; _nudged = 0; return nudged; }
            }

            /// <summary>The speed for the next <paramref name="frames"/>, and what they do of the nudge that is left.</summary>
            private double NudgedSpeed(double speed, int frames)
            {
                lock (_nudgeGate)
                {
                    if (_toNudge == 0 || frames <= 0) return speed;
                    double seconds = frames / (double)WaveFormat.SampleRate;
                    double most = seconds * (Math.Abs(_toNudge) > BigNudgeSeconds ? BigNudgeRate : NudgeRate);
                    double now = Math.Clamp(_toNudge, -most, most);
                    _toNudge -= now;
                    _nudged += now * speed;
                    return speed * (1 + (now / seconds));
                }
            }

            public WaveFormat WaveFormat => _source.WaveFormat;

            public VariSpeedSampleProvider(ISampleProvider source)
            {
                _source = source;
                _channels = source.WaveFormat.Channels;
            }

            /// <summary>Discards buffered samples so the next Read() starts fresh from wherever
            /// the underlying source now is. Must be called after seeking the source directly
            /// (e.g. AudioFileReader.Position), otherwise stale buffered samples from the old
            /// position would play briefly before catching up.</summary>
            public void Reset()
            {
                _sourceFrameCount = 0;
                _readPosition = 0;
                _sourceExhausted = false;
                lock (_nudgeGate) _toNudge = _nudged = 0;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                var speed = Speed <= 0 ? 1.0 : Speed;
                int framesRequested = count / _channels;
                int framesWritten = 0;
                speed = NudgedSpeed(speed, framesRequested);

                while (framesWritten < framesRequested)
                {
                    int baseFrame = (int)_readPosition;
                    int neededEnd = baseFrame + HalfTaps;
                    if (neededEnd >= _sourceFrameCount && !RefillBuffer(speed, framesRequested - framesWritten))
                    {
                        // Once source is exhausted, stop when baseFrame + 1 is past the end (same EOF contract).
                        baseFrame = (int)_readPosition;
                        if (baseFrame + 1 >= _sourceFrameCount)
                            break;
                    }

                    baseFrame = (int)_readPosition;
                    double frac = _readPosition - baseFrame;

                    // Exact unity fast-path when speed == 1.0 and on an integer sample boundary.
                    if (frac < 1e-9 && Math.Abs(speed - 1.0) < 1e-9)
                    {
                        int srcBase = baseFrame * _channels;
                        int dstBase = offset + framesWritten * _channels;
                        for (int ch = 0; ch < _channels; ch++)
                            buffer[dstBase + ch] = _sourceBuffer[srcBase + ch];
                    }
                    else
                    {
                        double phasePos = frac * Phases;
                        int p0 = (int)phasePos;
                        if (p0 >= Phases) p0 = Phases - 1;
                        float pFrac = (float)(phasePos - p0);
                        float[] k0 = PolyphaseTable[p0];
                        float[] k1 = PolyphaseTable[p0 + 1];

                        int dstBase = offset + framesWritten * _channels;
                        int firstSrcFrame = baseFrame - (HalfTaps - 1);
                        for (int ch = 0; ch < _channels; ch++)
                        {
                            float acc = 0f;
                            for (int t = 0; t < Taps; t++)
                            {
                                int sf = firstSrcFrame + t;
                                if ((uint)sf >= (uint)_sourceFrameCount) continue;
                                float w = k0[t] + (k1[t] - k0[t]) * pFrac;
                                acc += _sourceBuffer[sf * _channels + ch] * w;
                            }
                            buffer[dstBase + ch] = acc;
                        }
                    }

                    framesWritten++;
                    _readPosition += speed;
                }

                return framesWritten * _channels;
            }

            /// <summary>Drops already-consumed frames (keeping HalfTaps - 1 history frames for the
            /// windowed-sinc kernel), then tops up the buffer from the source.</summary>
            private bool RefillBuffer(double speed, int framesStillNeeded)
            {
                int dropBefore = (int)_readPosition - (HalfTaps - 1);
                int consumedWholeFrames = Math.Clamp(dropBefore, 0, _sourceFrameCount);
                if (consumedWholeFrames > 0)
                {
                    int keepFrames = _sourceFrameCount - consumedWholeFrames;
                    if (keepFrames > 0)
                    {
                        Array.Copy(_sourceBuffer, consumedWholeFrames * _channels, _sourceBuffer, 0, keepFrames * _channels);
                    }
                    _sourceFrameCount = keepFrames;
                    _readPosition -= consumedWholeFrames;
                }

                if (_sourceExhausted)
                {
                    return (int)_readPosition + HalfTaps < _sourceFrameCount;
                }

                int framesToRead = Math.Max(256, (int)Math.Ceiling(framesStillNeeded * speed) + Taps + 8);
                int requiredCapacityFrames = _sourceFrameCount + framesToRead;
                if (_sourceBuffer.Length < requiredCapacityFrames * _channels)
                {
                    Array.Resize(ref _sourceBuffer, requiredCapacityFrames * _channels);
                }

                int samplesRead = _source.Read(_sourceBuffer, _sourceFrameCount * _channels, framesToRead * _channels);
                int framesRead = samplesRead / _channels;
                _sourceFrameCount += framesRead;
                if (framesRead == 0) _sourceExhausted = true;

                return (int)_readPosition + HalfTaps < _sourceFrameCount;
            }

            private static float[][] BuildPolyphaseTable()
            {
                // 16-tap Kaiser-windowed sinc (beta = 7.0, cutoff = 0.90 Nyquist).
                // At 44.1 kHz and speed = 1.04, keeps 10–16 kHz flat within ±0.05 dB and
                // pushes aliasing spurs below -70 dBc (vs -12 dBc / -3.5 dB roll-off for linear).
                const double beta = 7.0;
                const double cutoff = 0.90;
                double i0Beta = BesselI0(beta);
                var table = new float[Phases + 1][];

                for (int p = 0; p <= Phases; p++)
                {
                    double frac = (double)p / Phases;
                    var kernel = new float[Taps];
                    double sum = 0.0;
                    for (int t = 0; t < Taps; t++)
                    {
                        double x = (t - (HalfTaps - 1)) - frac; // distance from interpolation point
                        double u = x / HalfTaps;
                        double w = Math.Abs(u) <= 1.0 ? BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - u * u))) / i0Beta : 0.0;
                        double sinc = Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(Math.PI * cutoff * x) / (Math.PI * cutoff * x);
                        double val = cutoff * sinc * w;
                        kernel[t] = (float)val;
                        sum += val;
                    }
                    // Normalize DC gain to exactly 1.0 at every fractional phase.
                    if (Math.Abs(sum) > 1e-12)
                    {
                        float inv = (float)(1.0 / sum);
                        for (int t = 0; t < Taps; t++) kernel[t] *= inv;
                    }
                    table[p] = kernel;
                }
                return table;
            }

            private static double BesselI0(double x)
            {
                double sum = 1.0, term = 1.0;
                double halfX = 0.5 * x;
                for (int k = 1; k <= 25; k++)
                {
                    term *= (halfX / k) * (halfX / k);
                    sum += term;
                    if (term < 1e-15 * sum) break;
                }
                return sum;
            }
        }

        public void Pause()
        {
            Deck? current, next;
            lock (_deckLock)
            {
                current = _current;
                next = _next;
            }
            if (current == null) return;

            if (_sharedOutput != null && current.BusDeck != null)
            {
                bool wasPlaying = _sharedOutput.PlaybackState == PlaybackState.Playing && !_mixBus.IsPaused;
                if (wasPlaying)
                {
                    _mixBus.IsPaused = true;
                    _sharedOutput.Pause();
                    // Paused, the decoder position is where the sound stopped and where it resumes:
                    // let a playhead that trailed it (output delay) catch up.
                    if (_outputDelaySeconds > 0 && current.AudioFile != null)
                    {
                        TimeChanged?.Invoke(this, (long)current.AudioFile.CurrentTime.TotalMilliseconds);
                        PositionChanged?.Invoke(this, Position);
                    }
                }
                else
                {
                    current.WaitForSeek();
                    current.AnchorDisplayHere();
                    if (_isCrossfading) next?.AnchorDisplayHere();
                    _mixBus.IsPaused = false;
                    _sharedOutput.Play();
                }
                PausableChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (current.Output == null) return;

            bool legacyPlaying = current.Output.PlaybackState == PlaybackState.Playing;
            if (legacyPlaying)
            {
                current.Output.Pause();
            }
            else
            {
                current.WaitForSeek();
                current.Output.Play();
            }

            if (next?.Output != null)
            {
                if (legacyPlaying && next.Output.PlaybackState == PlaybackState.Playing) next.Output.Pause();
                else if (!legacyPlaying && next.Output.PlaybackState == PlaybackState.Paused) next.Output.Play();
            }

            PausableChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Stops playback and releases every deck. Detaches the active/scheduled decks from the
        /// unified mix bus first so no further samples are pulled while disposing readers.
        /// </summary>
        public void Stop()
        {
            Deck? current, next;
            List<Deck> strays;
            bool wasCrossfading;
            lock (_deckLock)
            {
                _stopping = true;
                current = _current;
                next = _next;
                wasCrossfading = _isCrossfading;
                _current = null;
                _next = null;
                _nextFilePath = null;
                _isCrossfading = false;
                _crossfadeProgress = 0;

                // Safety net for the whole bug class: anything this service created and hasn't
                // disposed yet is stopped too, even if some code path lost its reference.
                strays = _liveDecks.Where(d => !ReferenceEquals(d, current) && !ReferenceEquals(d, next)).ToList();
            }

            _mixBus.IsPaused = true;
            _mixBus.CancelScheduledTransition();
            _mixBus.SetActiveDeck(null, 0);
            SetLiveMix(null);
            try { _sharedOutput?.Stop(); }
            catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Shared output stop during Stop()"); }

            try
            {
                current?.Dispose();
                next?.Dispose();
                foreach (var stray in strays)
                {
                    stray.Dispose();
                }
            }
            finally
            {
                lock (_deckLock) { _stopping = false; }
            }

            if (wasCrossfading)
                CrossfadeEnded?.Invoke(this, EventArgs.Empty);
            PausableChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Drops a disposed deck from the live set (called from Deck.Dispose via the service).</summary>
        private void ForgetDeck(Deck deck)
        {
            lock (_deckLock)
            {
                _liveDecks.Remove(deck);
            }
        }

        public void Dispose()
        {
            Stop();
            try { _sharedOutput?.Dispose(); }
            catch (Exception ex) { Serilog.Log.Debug(ex, "[AudioPlayerService] Shared output dispose during Dispose()"); }
            _sharedOutput = null;
            _timer?.Stop();
            _timer?.Dispose();
        }
    }
}
