using System;
using System.IO;
using NAudio.Wave;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Sample-accurate seeking for NAudio's <see cref="AudioFileReader"/>.
///
/// AudioFileReader decodes WAV/AIFF itself and seeks those exactly, but hands every other
/// format (FLAC, MP3, M4A/AAC, OGG, WMA…) to Windows Media Foundation, whose seeking was measured on
/// this library (2026-09-28) to be broken:
/// <list type="bullet">
/// <item>a seek set before the first Read is silently dropped — playback starts at 0:00 while
/// CurrentTime still reports the requested time (every FLAC waveform click in the Mix editor
/// played from the top, and Mix transitions started the incoming FLAC track at 0:00 instead of
/// its mix-in point);</item>
/// <item>a seek after reading lands only near the target — up to ~0.9 s off, useless for
/// auditioning a cue nudged in 10 ms steps;</item>
/// <item>an MP3 seek lands on the start of an MP3 frame, so the music comes up to 26 ms late while
/// CurrentTime reports the requested time (30 of 30 files, 2027-01-02; two 48 kHz files 168 and 384 ms).</item>
/// </list>
/// The one thing Media Foundation does get exactly right is going back to the start, so an exact
/// seek is: prime, rewind to 0, decode forward to the target sample. That costs about 1.2 ms per
/// second of audio for FLAC (~70 ms at one minute, ~300 ms at four) and 2.2 ms for MP3, so callers run it off the UI thread.
/// </summary>
public static class ExactSeek
{
    /// <summary>True when the file is decoded by Media Foundation and needs <see cref="Seek"/> to land exactly.</summary>
    public static bool NeedsDecodeForward(string path) =>
        !AudioFormats.CanDecodeNatively(path); // WAV/plain AIFF, see AudioFormats.NativeDecode

    /// <summary>Positions <paramref name="reader"/> exactly at <paramref name="seconds"/>. Blocking — call off the UI thread for Media Foundation formats.</summary>
    public static void Seek(AudioFileReader reader, string path, double seconds)
    {
        var target = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05)));
        if (!NeedsDecodeForward(path))
        {
            reader.CurrentTime = target;
            return;
        }

        // Prime (a seek before the first read is ignored), rewind exactly, decode forward.
        reader.Read(new float[64], 0, 64);
        reader.CurrentTime = TimeSpan.Zero;
        if (target <= TimeSpan.Zero) return;

        long remaining = (long)Math.Round(target.TotalSeconds * reader.WaveFormat.SampleRate) * reader.WaveFormat.Channels;
        var buffer = new float[65536];
        while (remaining > 0)
        {
            int read = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) break;
            remaining -= read;
        }
    }
}
