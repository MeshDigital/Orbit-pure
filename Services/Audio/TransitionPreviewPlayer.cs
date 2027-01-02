using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace SLSKDONET.Services.Audio
{
    public interface ITransitionPreviewPlayer : IDisposable
    {
        bool IsPreviewPlaying { get; }

        /// <summary>Raised when a preview stops, whether by user request or natural end-of-file.</summary>
        event EventHandler? PreviewStopped;

        Task StartTransitionPreviewAsync(
            string trackATitle, string trackAFilePath, double trackADurationSeconds,
            string trackBTitle, string trackBFilePath,
            double overlapSeconds, CancellationToken ct = default);

        /// <summary>
        /// Preset-aware, analysis-driven preview — routes through the real TransitionDsp chain
        /// (instead of a fixed triangular crossfade), starting each track at its own suggested or
        /// saved trigger point rather than "near the literal end of A / literal start of B". See
        /// <see cref="ISurgicalProcessingService"/>'s TransitionModel overload.
        /// <paramref name="startAtSeconds"/> is where in the rendered preview playback begins.
        /// </summary>
        Task StartTransitionPreviewAsync(
            string trackATitle, string trackAFilePath, double sourceTriggerSeconds,
            string trackBTitle, string trackBFilePath, double targetTriggerSeconds,
            SLSKDONET.Models.Timeline.TransitionModel model, double projectBpm,
            CancellationToken ct = default,
            double leadInSeconds = 0, double tailSeconds = 0, double incomingPlaybackRate = 1.0, double startAtSeconds = 0);

        void StopPreview();

        /// <summary>Playback position within the rendered preview, or null when nothing is playing.</summary>
        TimeSpan? PreviewPosition { get; }

        /// <summary>Length of the rendered preview, or null when nothing is loaded.</summary>
        TimeSpan? PreviewLength { get; }

        /// <summary>Scrubs within the rendered preview (a WAV, so the seek is exact).</summary>
        void SeekPreview(TimeSpan position);
    }

    /// <summary>
    /// Renders a crossfade between the tail of one track and the head of another (via
    /// <see cref="ISurgicalProcessingService.RenderTransitionPreviewAsync"/>) and plays it back
    /// through its own isolated NAudio output — mirroring <see cref="LibraryPreviewPlayer"/> so a
    /// transition preview never hijacks the main Workstation/player-bar <c>IAudioPlayerService</c>
    /// (which would otherwise stop the user's actual playback and confuse its queue-position
    /// tracking when the preview file's own EndReached/TrackAdvanced events fired on it).
    /// </summary>
    public sealed class TransitionPreviewPlayer : ITransitionPreviewPlayer
    {
        private readonly ILogger<TransitionPreviewPlayer> _logger;
        private readonly ISurgicalProcessingService _surgicalService;

        private IWavePlayer? _output;
        private AudioFileReader? _reader;
        private string? _renderedTempPath;
        private readonly SemaphoreSlim _gate = new(1, 1);

        public bool IsPreviewPlaying => _output?.PlaybackState == PlaybackState.Playing;

        public event EventHandler? PreviewStopped;

        private readonly SLSKDONET.Configuration.AppConfig? _config;
        private readonly IAudioPlayerService? _player;

        public TransitionPreviewPlayer(ILogger<TransitionPreviewPlayer> logger, ISurgicalProcessingService surgicalService, SLSKDONET.Configuration.AppConfig? config = null, IAudioPlayerService? player = null)
        {
            _logger = logger;
            _surgicalService = surgicalService;
            _config = config;
            _player = player;
        }

        public async Task StartTransitionPreviewAsync(
            string trackATitle, string trackAFilePath, double trackADurationSeconds,
            string trackBTitle, string trackBFilePath,
            double overlapSeconds, CancellationToken ct = default)
        {
            _logger.LogInformation("🎧 Starting Transition Preview: {TrackA} -> {TrackB} (Overlap: {Overlap}s)", trackATitle, trackBTitle, overlapSeconds);

            double tailStart = Math.Max(0, trackADurationSeconds - overlapSeconds);

            string previewPath = await _surgicalService.RenderTransitionPreviewAsync(
                trackAFilePath, tailStart,
                trackBFilePath, overlapSeconds,
                overlapSeconds, ct).ConfigureAwait(false);

            await PlayRenderedPreviewAsync(previewPath, ct).ConfigureAwait(false);
        }

        public async Task StartTransitionPreviewAsync(
            string trackATitle, string trackAFilePath, double sourceTriggerSeconds,
            string trackBTitle, string trackBFilePath, double targetTriggerSeconds,
            SLSKDONET.Models.Timeline.TransitionModel model, double projectBpm,
            CancellationToken ct = default,
            double leadInSeconds = 0, double tailSeconds = 0, double incomingPlaybackRate = 1.0, double startAtSeconds = 0)
        {
            _logger.LogInformation("🎧 Starting preset-aware Transition Preview: {TrackA} -> {TrackB} ({Preset}), A@{SourceT}s B@{TargetT}s, B rate {Rate:0.000}x",
                trackATitle, trackBTitle, model.Type, sourceTriggerSeconds, targetTriggerSeconds, incomingPlaybackRate);

            string previewPath = await _surgicalService.RenderTransitionPreviewAsync(
                trackAFilePath, sourceTriggerSeconds, trackBFilePath, targetTriggerSeconds, model, projectBpm, ct, leadInSeconds, tailSeconds, incomingPlaybackRate).ConfigureAwait(false);

            await PlayRenderedPreviewAsync(previewPath, ct, startAtSeconds).ConfigureAwait(false);
        }

        private async Task PlayRenderedPreviewAsync(string previewPath, CancellationToken ct, double startAtSeconds = 0)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                DisposePlaybackResources(deleteRenderedFile: true, stopOutput: true);

                _reader = PlayableAudio.Open(previewPath, out _);
                if (startAtSeconds > 0 && startAtSeconds < _reader.TotalTime.TotalSeconds)
                    _reader.CurrentTime = TimeSpan.FromSeconds(startAtSeconds); // a WAV: exact
                ISampleProvider source = _player is { } player
                    ? new PlayerVolumeSampleProvider(_reader, () => player.Volume)
                    : _reader;
                // The Settings output device (shared mode), not always the Windows default.
                try
                {
                    _output = AudioOutputProvider.CreatePreviewDevice(_config?.AudioOutputMode, _config?.AudioOutputDeviceName);
                    _output.Init(source);
                }
                catch (Exception ex)
                {
                    _output?.Dispose();
                    _logger.LogWarning(ex, "Transition preview: could not open output device {Device}; using the OS default", _config?.AudioOutputDeviceName ?? "(default)");
                    _output = AudioOutputProvider.CreateDefaultFallbackDevice(100);
                    _output.Init(source);
                }
                _output.PlaybackStopped += OnPlaybackStopped;
                _output.Play();
                _renderedTempPath = previewPath;
            }
            finally
            {
                _gate.Release();
            }
        }

        public TimeSpan? PreviewPosition
        {
            get
            {
                var reader = _reader;
                if (reader == null) return null;
                try { return reader.CurrentTime; }
                catch (ObjectDisposedException) { return null; }
            }
        }

        public TimeSpan? PreviewLength
        {
            get
            {
                var reader = _reader;
                if (reader == null) return null;
                try { return reader.TotalTime; }
                catch (ObjectDisposedException) { return null; }
            }
        }

        public void SeekPreview(TimeSpan position)
        {
            var reader = _reader;
            if (reader == null) return;
            try
            {
                var clamped = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05)));
                reader.CurrentTime = clamped; // rendered preview is a WAV: CurrentTime is exact
            }
            catch (ObjectDisposedException ex)
            {
                _logger.LogDebug(ex, "Transition preview: seek after the preview ended");
            }
        }

        public void StopPreview()
        {
            _logger.LogInformation("⏹️ Stopping Transition Preview");
            // Runs off the calling thread — StopPreview is invoked directly from
            // MixTransitionViewModel.PauseCommand on the UI thread, and WasapiOut.Stop() blocks
            // until its internal audio-render thread acknowledges the stop. If that thread was
            // *already* mid-shutdown (natural end-of-file racing the user's Pause click) and
            // OnPlaybackStopped below was holding _gate at that exact moment, the UI thread's
            // synchronous _gate.Wait() froze the whole app waiting for a gate release that could
            // itself be waiting on a NAudio thread transition. Task.Run keeps any blocking here
            // off the UI thread entirely, whichever side wins the race.
            _ = Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    DisposePlaybackResources(deleteRenderedFile: true, stopOutput: true);
                }
                finally
                {
                    _gate.Release();
                }
                PreviewStopped?.Invoke(this, EventArgs.Empty);
            });
        }

        private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
        {
            if (e.Exception != null)
                _logger.LogWarning(e.Exception, "Transition preview playback stopped with error");

            // #309: offload cleanup so we never block NAudio's audio-render thread with a synchronous _gate.Wait().
            _ = Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    // stopOutput: false — playback has already stopped (that's why this event fired).
                    DisposePlaybackResources(deleteRenderedFile: true, stopOutput: false);
                }
                finally
                {
                    _gate.Release();
                }
                PreviewStopped?.Invoke(this, EventArgs.Empty);
            });
        }

        private void DisposePlaybackResources(bool deleteRenderedFile, bool stopOutput)
        {
            if (stopOutput)
            {
                try
                {
                    _output?.Stop();
                }
                catch
                {
                    // intentional: the output may already be stopped/disposed.
                }
            }
            try
            {
                _output?.Dispose();
            }
            catch
            {
                // intentional: best-effort teardown.
            }
            try
            {
                _reader?.Dispose();
            }
            catch
            {
                // intentional: best-effort teardown.
            }
            _output = null;
            _reader = null;

            if (deleteRenderedFile && _renderedTempPath != null)
            {
                try { File.Delete(_renderedTempPath); }
                catch { /* intentional: best-effort cleanup of a one-shot preview render */ }
                _renderedTempPath = null;
            }
        }

        public void Dispose()
        {
            // Bounded wait so synchronous IDisposable teardown can never deadlock indefinitely (#309).
            var acquired = _gate.Wait(TimeSpan.FromSeconds(2));
            try
            {
                DisposePlaybackResources(deleteRenderedFile: true, stopOutput: true);
            }
            finally
            {
                if (acquired) _gate.Release();
            }
            _gate.Dispose();
        }
    }
}
