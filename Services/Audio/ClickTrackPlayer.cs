using System;
using System.Threading;
using NAudio.Wave;

namespace SLSKDONET.Services.Audio;

/// <summary>A click track for measuring the output delay (Settings → Playback → Output delay).</summary>
public interface IClickTrackPlayer : IDisposable
{
    /// <summary>Seconds between clicks. The first click is at clock 0.</summary>
    double PeriodSeconds { get; }

    /// <summary>Seconds of clicks handed to the output so far — the same clock the player's decoder
    /// position runs on, so a delay measured against it is the delay the playhead needs.</summary>
    double ClockSeconds { get; }

    /// <summary>Starts the clicks on the configured output device. Throws when it cannot be opened.</summary>
    void Start();

    void Stop();
}

/// <summary>Stereo click every <see cref="PeriodSeconds"/>, accented on every fourth.</summary>
public sealed class ClickTrackSampleProvider : ISampleProvider
{
    private const double ClickSeconds = 0.03;
    private const float Amplitude = 0.5f;
    private readonly long _periodFrames;
    private readonly int _clickFrames;
    private long _framesRead;

    public ClickTrackSampleProvider(int sampleRate, double periodSeconds)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (periodSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(periodSeconds));
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);
        PeriodSeconds = periodSeconds;
        _periodFrames = Math.Max(1, (long)Math.Round(periodSeconds * sampleRate));
        _clickFrames = (int)Math.Min(_periodFrames, (long)(ClickSeconds * sampleRate));
    }

    public WaveFormat WaveFormat { get; }
    public double PeriodSeconds { get; }

    /// <summary>Frames handed out so far (thread-safe).</summary>
    public long FramesRead => Interlocked.Read(ref _framesRead);

    public double ClockSeconds => FramesRead / (double)WaveFormat.SampleRate;

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        long start = Interlocked.Read(ref _framesRead);
        int rate = WaveFormat.SampleRate;
        for (int i = 0; i < frames; i++)
        {
            long frame = start + i;
            long inPeriod = frame % _periodFrames;
            float sample = 0f;
            if (inPeriod < _clickFrames)
            {
                bool accent = frame / _periodFrames % 4 == 0;
                double freq = accent ? 2000 : 1200;
                double t = inPeriod / (double)rate;
                sample = (float)(Amplitude * Math.Sin(2 * Math.PI * freq * t) * Math.Exp(-t / 0.006));
            }
            buffer[offset + 2 * i] = sample;
            buffer[offset + 2 * i + 1] = sample;
        }
        Interlocked.Add(ref _framesRead, frames);
        return frames * 2;
    }
}

/// <summary>Plays <see cref="ClickTrackSampleProvider"/> on the output the player uses (same mode and
/// device), opened on its own so the measurement never disturbs the player's decks.</summary>
public sealed class ClickTrackPlayer : IClickTrackPlayer
{
    private readonly string? _mode;
    private readonly string? _deviceName;
    private readonly IAudioOutputBackend _backend;
    private ClickTrackSampleProvider? _clicks;
    private IWavePlayer? _output;

    public ClickTrackPlayer(string? mode, string? deviceName, double periodSeconds, IAudioOutputBackend? backend = null)
    {
        _mode = mode;
        _deviceName = deviceName;
        PeriodSeconds = periodSeconds;
        _backend = backend ?? AudioOutputBackend.Current;
    }

    public double PeriodSeconds { get; }
    public double ClockSeconds => _clicks?.ClockSeconds ?? 0;

    public void Start()
    {
        Stop();
        var mode = Enum.TryParse<AudioOutputMode>(_mode, out var parsed) ? parsed : AudioOutputMode.WasapiShared;
        int rate = _backend.GetPreferredSampleRate(mode, _deviceName);
        var clicks = new ClickTrackSampleProvider(rate > 0 ? rate : 44100, PeriodSeconds);
        var output = _backend.CreateDevice(mode, _deviceName);
        try
        {
            output.Init(clicks);
            output.Play();
        }
        catch
        {
            output.Dispose();
            throw;
        }
        _clicks = clicks;
        _output = output;
    }

    public void Stop()
    {
        var output = Interlocked.Exchange(ref _output, null);
        if (output == null) return;
        try
        {
            output.Stop();
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "[ClickTrackPlayer] Stopping the click output failed");
        }
        output.Dispose();
    }

    public void Dispose() => Stop();
}
