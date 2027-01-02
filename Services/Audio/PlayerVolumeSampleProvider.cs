using System;
using NAudio.Wave;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Plays a preview at the player's own volume, including mute, and follows the volume slider while it
/// plays. The preview players have their own output, so without this they ignored both.
/// </summary>
public sealed class PlayerVolumeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly Func<int> _volume;
    private float _gain;

    /// <param name="volume">The player's volume, 0 (muted) to 100.</param>
    public PlayerVolumeSampleProvider(ISampleProvider source, Func<int> volume)
    {
        _source = source;
        _volume = volume;
        _gain = Target();
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    private float Target() => Math.Clamp(_volume(), 0, 100) / 100f;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        float target = Target();
        if (read <= 0) return read;
        // Glide to a new level across the buffer: a jump would click.
        float step = (target - _gain) / read;
        for (int i = 0; i < read; i++)
        {
            _gain += step;
            buffer[offset + i] *= _gain;
        }
        _gain = target;
        return read;
    }
}
