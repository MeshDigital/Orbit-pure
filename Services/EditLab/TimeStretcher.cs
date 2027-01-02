using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace SLSKDONET.Services.EditLab;

/// <summary>
/// Changes how long stereo audio lasts without changing its pitch, and keeps the drums on time. It copies the source
/// as it is and now and then crossfades to a spot a few milliseconds away where the wave looks alike. Just before every
/// hit it makes sure the audio is within <see cref="HitToleranceSeconds"/> of its exact place, so hits are neither
/// blurred nor moved. (NAudio's SMB phase vocoder moved hits by 25 ms at 2 %.) No latency: output frame 0 is source frame 0.
/// </summary>
internal sealed class TimeStretcher : ISampleProvider
{
    /// <summary>How far a hit may sit from its exact place. Also the room for finding a matching wave.</summary>
    public const double HitToleranceSeconds = 0.003;
    /// <summary>How far audio without hits may wander. Twice this spans one period of a 42 Hz bass.</summary>
    private const double WanderSeconds = 0.012;
    private const double FadeSeconds = 0.008, GuardSeconds = 0.002, AheadSeconds = 0.08;
    private const int HistoryHops = 10;

    private readonly ISampleProvider _source;
    private readonly double _ratio;
    private readonly int _fade, _guard, _ahead, _hop, _tolerance, _wander, _window;

    // Source frames from _inStart on, interleaved stereo.
    private float[] _in = new float[32768];
    private long _inStart;
    private int _inFrames;
    private bool _eof;

    private long _out;      // next output frame
    private long _shift;    // source frame = output frame + _shift
    private long _newShift; // while crossfading
    private int _fadeAt = -1;
    private float _likeness;

    private readonly Queue<long> _hits = new();
    private readonly List<double> _energy = new(); // per hop from _energyStart
    private long _energyStart, _nextHitHop;
    private double _loudest;

    /// <param name="ratio">Output length ÷ source length.</param>
    public TimeStretcher(ISampleProvider source, double ratio)
    {
        if (source.WaveFormat.Channels != 2) throw new ArgumentException("Stereo only", nameof(source));
        if (!(ratio > 0)) throw new ArgumentOutOfRangeException(nameof(ratio));
        (_source, _ratio) = (source, ratio);
        int Frames(double seconds) => (int)Math.Round(seconds * source.WaveFormat.SampleRate);
        (_fade, _guard, _ahead, _hop) = (Frames(FadeSeconds), Frames(GuardSeconds), Frames(AheadSeconds), Frames(0.001));
        (_tolerance, _wander, _window) = (Frames(HitToleranceSeconds), Frames(WanderSeconds), Frames(0.012));
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2, done = 0;
        while (done < frames)
        {
            if (_fadeAt < 0) Steer();
            if (_eof && _out / _ratio >= _inStart + _inFrames) break;

            int n = Math.Min(frames - done, _fadeAt < 0 ? _hop : _fade - _fadeAt);
            Ensure(_out + Math.Max(_shift, _fadeAt < 0 ? _shift : _newShift) + n);
            for (int i = 0; i < n; i++, _out++)
            {
                int o = offset + (done + i) * 2;
                float left = Sample(_out + _shift, 0), right = Sample(_out + _shift, 1);
                if (_fadeAt >= 0)
                {
                    // Keeps the level whether the two waves are alike (they add up) or not (their powers do).
                    float b = 0.5f - 0.5f * MathF.Cos(MathF.PI * (_fadeAt + 0.5f) / _fade), a = 1 - b;
                    float level = 1 / MathF.Sqrt(a * a + b * b + 2 * a * b * _likeness);
                    left = (left * a + Sample(_out + _newShift, 0) * b) * level;
                    right = (right * a + Sample(_out + _newShift, 1) * b) * level;
                    _fadeAt++;
                }
                buffer[o] = left;
                buffer[o + 1] = right;
            }
            done += n;
            if (_fadeAt == _fade) (_shift, _fadeAt) = (_newShift, -1);
        }
        return done * 2;
    }

    /// <summary>Starts a crossfade when the next hit would come too early or too late, or the audio wandered too far.</summary>
    private void Steer()
    {
        long at = _out + _shift;
        Ensure(at + _ahead + 2 * _wander + _window);
        FindHits(at + _ahead);
        while (_hits.Count > 0 && _hits.Peek() <= at) _hits.Dequeue();

        double wandered = at - _out / _ratio;
        bool tooFar = Math.Abs(wandered) >= _wander;
        if (_hits.Count > 0)
        {
            long hit = _hits.Peek();
            double due = hit * _ratio, comes = hit - _shift, first = Math.Min(due, comes);
            long exact = (long)Math.Round(hit - due);
            // With a hit ahead, every move goes straight to where that hit is on time. Too late for that: leave it whole.
            if ((tooFar || (Math.Abs(comes - due) > _tolerance && _out >= first - _guard - _fade)) && _out + _fade <= first)
                CrossfadeTo(exact - _tolerance, exact + _tolerance);
            return;
        }

        if (!tooFar) return;
        long centre = (long)Math.Round(_out / _ratio - _out);
        if (wandered > 0) CrossfadeTo(centre - _wander, centre);
        else CrossfadeTo(centre, centre + _wander);
    }

    /// <summary>Crossfades to the shift in the range whose audio looks most like what would have come.</summary>
    private void CrossfadeTo(long from, long to)
    {
        from = Math.Max(from, _inStart - _out);
        to = Math.Max(from, to);
        Ensure(_out + to + _window);
        long best = from;
        double bestScore = double.MinValue;
        for (long s = from; s <= to; s += 4)
            if (Likeness(s, 4) is var score && score > bestScore) (best, bestScore) = (s, score);
        long coarse = best;
        bestScore = double.MinValue;
        for (long s = Math.Max(from, coarse - 3); s <= Math.Min(to, coarse + 3); s++)
            if (Likeness(s, 1) is var score && score > bestScore) (best, bestScore) = (s, score);
        (_newShift, _fadeAt, _likeness) = (best, 0, (float)Math.Clamp(bestScore, 0, 1));
    }

    private double Likeness(long shift, int step)
    {
        double product = 0, one = 1e-9, two = 1e-9;
        for (int i = 0; i < _window; i += step)
        {
            double a = Sample(_out + _shift + i, 0) + Sample(_out + _shift + i, 1), b = Sample(_out + shift + i, 0) + Sample(_out + shift + i, 1);
            product += a * b;
            one += a * a;
            two += b * b;
        }
        return product / Math.Sqrt(one * two);
    }

    /// <summary>Finds sudden rises in the treble-weighted energy, up to source frame <paramref name="until"/>.</summary>
    private void FindHits(long until)
    {
        for (long hop = _energyStart + _energy.Count; (hop + 1) * _hop <= until; hop++)
        {
            double sum = 0;
            for (long f = hop * _hop; f < (hop + 1) * _hop; f++)
            {
                double left = Sample(f, 0) - Sample(f - 1, 0), right = Sample(f, 1) - Sample(f - 1, 1);
                sum += left * left + right * right;
            }
            _energy.Add(sum / _hop);
            if (_energy.Count < HistoryHops + 3) continue;

            double before = 0, after = 0;
            for (int i = 0; i < HistoryHops; i++) before += _energy[i] / HistoryHops;
            for (int i = HistoryHops; i < HistoryHops + 3; i++) after = Math.Max(after, _energy[i]);
            _loudest = Math.Max(_loudest * 0.9995, after);
            long candidate = _energyStart + HistoryHops;
            if (candidate >= _nextHitHop && after > 6 * before + 1e-8 && after > _loudest * 0.01 && _energy[HistoryHops] > after / 4)
            {
                _hits.Enqueue(candidate * _hop);
                _nextHitHop = candidate + 30;
            }
            _energy.RemoveAt(0);
            _energyStart++;
        }
    }

    private float Sample(long frame, int channel)
    {
        long i = frame - _inStart;
        return i < 0 || i >= _inFrames ? 0f : _in[i * 2 + channel];
    }

    /// <summary>Reads the source up to <paramref name="end"/> and forgets what can't be needed any more.</summary>
    private void Ensure(long end)
    {
        while (!_eof && _inStart + _inFrames < end)
        {
            int spare = (int)Math.Clamp(Math.Min(_out + _shift, (_energyStart + _energy.Count) * _hop) - 3 * _wander - _fade - _inStart, 0, _inFrames);
            if (spare > 8192)
            {
                Array.Copy(_in, spare * 2, _in, 0, (_inFrames - spare) * 2);
                _inStart += spare;
                _inFrames -= spare;
            }
            if (_inFrames * 2 == _in.Length) Array.Resize(ref _in, _in.Length * 2);
            int got = _source.Read(_in, _inFrames * 2, _in.Length - _inFrames * 2) / 2;
            if (got <= 0) _eof = true;
            _inFrames += got;
        }
    }
}
