using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Dsp;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// A track's sound in steps of 5 ms, in the same three bands as the stored waveform. The stored one has a point
/// every 125 ms: fine for a whole track, but fewer than three per beat, so a kick can't be seen in it.
/// It is read with the player's own decoder, so what you see at a moment is what you hear there.
/// Point i covers the time from i / <see cref="PointsPerSecond"/> on.
/// </summary>
public sealed record WaveformDetail(byte[] Low, byte[] Mid, byte[] High)
{
    public const int PointsPerSecond = 200;
    private const int Remembered = 4;

    private static readonly object Gate = new();
    private static readonly LinkedList<(string Key, WaveformDetail Detail)> Recent = new();

    /// <summary>Reads the file off the calling thread; the last few tracks are remembered. Throws when the file
    /// can't be read, or when cancelled.</summary>
    public static async Task<WaveformDetail> LoadAsync(string path, CancellationToken ct)
    {
        var file = new FileInfo(path);
        string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        lock (Gate)
        {
            for (var node = Recent.First; node != null; node = node.Next)
            {
                if (node.Value.Key != key) continue;
                Recent.Remove(node);
                Recent.AddFirst(node);
                return node.Value.Detail;
            }
        }
        var detail = await Task.Run(() => Read(path, ct), ct).ConfigureAwait(false);
        lock (Gate)
        {
            Recent.AddFirst((key, detail));
            while (Recent.Count > Remembered) Recent.RemoveLast();
        }
        return detail;
    }

    private static WaveformDetail Read(string path, CancellationToken ct)
    {
        using var reader = PlayableAudio.Open(path, out _);
        int rate = reader.WaveFormat.SampleRate, channels = reader.WaveFormat.Channels;
        var low = new Band(0.012, rate, BiQuadFilter.LowPassFilter(rate, 200, 0.7f));
        var mid = new Band(0.004, rate, BiQuadFilter.HighPassFilter(rate, 200, 0.7f), BiQuadFilter.LowPassFilter(rate, 4000, 0.7f));
        var high = new Band(0.004, rate, BiQuadFilter.HighPassFilter(rate, 4000, 0.7f));

        var buffer = new float[channels * 16384];
        long frame = 0, point = 0, pointEnd = rate / PointsPerSecond;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i + channels <= read; i += channels)
            {
                float mono = 0;
                for (int c = 0; c < channels; c++) mono += buffer[i + c];
                mono /= channels;
                low.Add(mono);
                mid.Add(mono);
                high.Add(mono);
                if (++frame < pointEnd) continue;
                low.EndPoint();
                mid.EndPoint();
                high.EndPoint();
                // From the start each time, so rounding never adds up over the track.
                pointEnd = (++point + 1) * rate / PointsPerSecond;
            }
        }
        if (point == 0) throw new InvalidDataException("The file has no sound in it.");

        // One loudness reference for all three, as the stored waveform has: the balance between them is the point.
        var all = new float[low.Points.Count * 3];
        low.Points.CopyTo(all, 0);
        mid.Points.CopyTo(all, low.Points.Count);
        high.Points.CopyTo(all, low.Points.Count * 2);
        Array.Sort(all);
        // Mostly silent: the few loud moments still set the scale.
        float reference = Math.Max(1e-6f, Math.Max(all[(int)((all.Length - 1) * 0.98)], all[^1] * 0.25f));
        return new WaveformDetail(low.ToBytes(reference), mid.ToBytes(reference), high.ToBytes(reference));
    }

    /// <summary>One band's loudness: up at once, so the start of a hit is where it is, and down gently, so a bass
    /// note is one shape instead of its separate waves.</summary>
    private sealed class Band(double fallSeconds, int rate, params BiQuadFilter[] filters)
    {
        private readonly float _fall = (float)Math.Exp(-1 / (fallSeconds * rate));
        private float _level, _peak;
        public List<float> Points { get; } = new();

        public void Add(float sample)
        {
            foreach (var filter in filters) sample = filter.Transform(sample);
            _level = Math.Max(Math.Abs(sample), _level * _fall);
            if (_level > _peak) _peak = _level;
        }

        public void EndPoint()
        {
            Points.Add(_peak);
            _peak = 0;
        }

        public byte[] ToBytes(float reference)
        {
            var bytes = new byte[Points.Count];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)Math.Clamp(MathF.Pow(Points[i] / reference, 0.75f) * 255f, 0, 255);
            return bytes;
        }
    }
}
