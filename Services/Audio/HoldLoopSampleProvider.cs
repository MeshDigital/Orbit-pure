using System;
using NAudio.Wave;
using SLSKDONET.Engine.Transitions;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Repeats a part of a track while it plays (<see cref="HoldLoopSpan"/>). Sits right above the file reader, so
/// speed, EQ and fades work on the loop as on the rest. The part is kept in memory on its first pass and
/// repeated from there: every pass is the same to the sample, and the file is never seeked during a mix.
/// </summary>
internal sealed class HoldLoopSampleProvider : ISampleProvider
{
    /// <summary>Length of the blend that hides the jump back (about 3 ms). It sits before the jump and fades into
    /// what comes before the loop, so every pass starts on a clean downbeat and nothing after the loop is heard early.</summary>
    internal const int SeamFrames = 128;

    private readonly ISampleProvider _source;
    private readonly Func<double> _sourceSeconds;
    private readonly int _channels;
    private readonly object _gate = new();

    private HoldLoopSpan? _span;
    private bool _armed;        // the loop is still to come, or running
    private float[] _loop = [];
    private readonly float[] _before; // the frames right before the loop
    private long _start, _length;
    private long _position;     // next frame of the file
    private int _pass = -1;     // -1: not repeating
    private int _repeats;
    private long _loopFrame;    // next frame within the pass
    private int _beforeCount;
    private double _offset;     // seconds added by loops that are over
    private HoldLoopSpan _done; // the last of those

    public HoldLoopSampleProvider(ISampleProvider source, Func<double> sourceSeconds)
    {
        _source = source;
        _sourceSeconds = sourceSeconds;
        _channels = source.WaveFormat.Channels;
        _before = new float[SeamFrames * _channels];
        _position = FrameAt(sourceSeconds());
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    /// <summary>True while the loop is still to come or running; false once it is over, or when playback
    /// is already past its start (it can't be repeated without its beginning).</summary>
    public bool IsArmed
    {
        get { lock (_gate) return _armed; }
    }

    /// <summary>The loop still to come or running, with the passes it will really make; null when there is none.</summary>
    public HoldLoopSpan? Active
    {
        get { lock (_gate) return _armed ? SpanLocked(_repeats) : null; }
    }

    private HoldLoopSpan SpanLocked(int repeats) =>
        new(_start / (double)WaveFormat.SampleRate, (_start + _length) / (double)WaveFormat.SampleRate, repeats);

    /// <summary>Which moment of the track sounded at <paramref name="played"/>, now or a little earlier
    /// (what a delayed output is still playing).</summary>
    public double TrackTimeAt(double played)
    {
        lock (_gate)
        {
            if (_pass >= 0) return SpanLocked(_repeats).TrackTime(played - _offset);
            double before = _offset - _done.Extra;
            return _done.Repeats > 0 && played - _offset < _done.End ? _done.TrackTime(played - before) : played - _offset;
        }
    }

    /// <summary>Sets the loop. The same loop again changes nothing; null lets a running loop finish its pass.</summary>
    public void Set(HoldLoopSpan? span)
    {
        // Outside the lock, so the audio thread never waits for it: 32 bars are some 15 MB.
        float[]? loop = null;
        if (span is { } wanted)
        {
            lock (_gate) if (_span == span) return;
            loop = new float[Math.Max(1, FrameAt(wanted.End) - FrameAt(wanted.Start)) * _channels];
        }
        lock (_gate)
        {
            if (_span == span) return;
            if (_pass >= 0)
            {
                // Running: this pass is the last one.
                _repeats = _pass + 1;
                if (span is null) { _span = null; return; }
                return; // a new loop can't start inside a running one
            }
            _span = span;
            _armed = false;
            if (span is not { } s) return;
            _loop = loop!;
            _start = FrameAt(s.Start);
            _length = _loop.Length / _channels;
            _repeats = s.Repeats;
            _beforeCount = 0;
            _armed = _repeats > 0 && _position <= _start;
        }
    }

    /// <summary>Call after the file was seeked: a loop that lies ahead again will play again.</summary>
    public void Reset()
    {
        double at = _sourceSeconds();
        lock (_gate)
        {
            _position = FrameAt(at);
            _pass = -1;
            _beforeCount = 0;
            _offset = 0;
            _done = default;
            _repeats = _span?.Repeats ?? 0;
            _armed = _span != null && _position <= _start;
        }
    }

    /// <summary>The moment of the track that is being read, going round with the loop.</summary>
    public double TrackSeconds
    {
        get
        {
            double file = _sourceSeconds();
            lock (_gate) return _pass >= 0 ? (_start + _loopFrame) / (double)WaveFormat.SampleRate : file;
        }
    }

    /// <summary>The same as played time: it keeps counting while the loop goes round.</summary>
    public double PlayedSeconds
    {
        get
        {
            double file = _sourceSeconds();
            lock (_gate)
                return _pass >= 0
                    ? _offset + (_start + _length + _pass * _length + _loopFrame) / (double)WaveFormat.SampleRate
                    : _offset + file;
        }
    }

    /// <summary>Played time at which <paramref name="trackSeconds"/> sounds, with the loop still to come counted in.</summary>
    public double PlayedTimeOf(double trackSeconds)
    {
        lock (_gate)
        {
            bool after = _armed && trackSeconds >= (_start + _length) / (double)WaveFormat.SampleRate - HoldLoopSpan.Tolerance;
            return trackSeconds + _offset + (after ? _repeats * _length / (double)WaveFormat.SampleRate : 0);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            int wanted = count / _channels, done = 0;
            while (done < wanted)
            {
                int at = offset + done * _channels, left = wanted - done;
                if (_pass >= 0)
                {
                    done += ReplayLocked(buffer, at, left);
                    continue;
                }
                long end = _start + _length;
                if (_armed)
                {
                    if (_position < _start) left = (int)Math.Min(left, _start - _position);
                    else if (_position < end) left = (int)Math.Min(left, end - _position);
                }
                int read = _source.Read(buffer, at, left * _channels) / _channels;
                if (read <= 0)
                {
                    _armed = false; // the file ends inside the loop
                    break;
                }
                if (_armed) CaptureLocked(buffer, at, read);
                _position += read;
                done += read;
                if (_armed && _position >= end) (_pass, _loopFrame) = (0, 0);
            }
            return done * _channels;
        }
    }

    private void CaptureLocked(float[] buffer, int at, int frames)
    {
        if (_position >= _start)
        {
            long into = _position - _start;
            buffer.AsSpan(at, frames * _channels).CopyTo(_loop.AsSpan((int)into * _channels));
            BlendIntoStartLocked(buffer, at, into, frames);
            return;
        }
        long lead = _start - SeamFrames;
        for (int i = (int)Math.Clamp(lead - _position, 0, frames); i < frames; i++, _beforeCount++)
            buffer.AsSpan(at + i * _channels, _channels).CopyTo(_before.AsSpan((int)(_position + i - lead) * _channels));
    }

    /// <summary>The last frames of a pass that is followed by another one.</summary>
    private void BlendIntoStartLocked(float[] buffer, int at, long loopFrame, int frames)
    {
        if (_beforeCount < SeamFrames || _length < SeamFrames) return; // the loop starts the file, or playback started on it
        long seam = _length - SeamFrames;
        for (int i = (int)Math.Clamp(seam - loopFrame, 0, frames); i < frames; i++)
        {
            int frame = (int)(loopFrame + i - seam);
            float share = (frame + 1f) / SeamFrames;
            for (int c = 0; c < _channels; c++)
                buffer[at + i * _channels + c] = buffer[at + i * _channels + c] * (1 - share) + _before[frame * _channels + c] * share;
        }
    }

    private int ReplayLocked(float[] buffer, int at, int wanted)
    {
        int n = (int)Math.Min(wanted, _length - _loopFrame);
        _loop.AsSpan((int)_loopFrame * _channels, n * _channels).CopyTo(buffer.AsSpan(at));
        if (_pass + 1 < _repeats) BlendIntoStartLocked(buffer, at, _loopFrame, n);
        _loopFrame += n;
        if (_loopFrame >= _length)
        {
            _loopFrame = 0;
            if (++_pass >= _repeats)
            {
                _done = SpanLocked(_pass);
                _offset += _done.Extra;
                _pass = -1;
                _armed = false;
            }
        }
        return n;
    }

    private long FrameAt(double seconds) => (long)Math.Round(Math.Max(0, seconds) * WaveFormat.SampleRate);
}
