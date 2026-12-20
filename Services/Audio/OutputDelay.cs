using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Per-output-device playback delay (Bluetooth headphones and speakers play sound 150–300 ms after
/// ORBIT hands it over). Audio cannot be made to arrive earlier, so ORBIT shows the playhead later
/// instead: every waveform, time label and beat pulse follows what you hear, not what the decoder
/// has read. Stored in config.ini as <c>OutputDelays = device=ms|device=ms</c>, so plugging the
/// wired headphones back in drops the delay again.
/// </summary>
public static class OutputDelaySettings
{
    public const int MaxDelayMs = 1000;

    /// <summary>Parses <c>device=ms|device=ms</c>. Unreadable entries are skipped; a device name may
    /// itself contain '=' (the last one splits).</summary>
    public static IReadOnlyDictionary<string, int> Parse(string? raw)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw)) return result;
        foreach (var entry in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            int split = entry.LastIndexOf('=');
            if (split <= 0) continue;
            var name = entry[..split].Trim();
            if (name.Length == 0) continue;
            if (!int.TryParse(entry[(split + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)) continue;
            result[name] = Math.Clamp(ms, 0, MaxDelayMs);
        }
        return result;
    }

    public static string Format(IReadOnlyDictionary<string, int> delays)
    {
        var sb = new StringBuilder();
        foreach (var (name, ms) in delays.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (ms <= 0) continue;
            if (sb.Length > 0) sb.Append('|');
            sb.Append(Sanitize(name)).Append('=').Append(ms.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>The delay saved for <paramref name="device"/>, or 0.</summary>
    public static int Get(string? raw, string? device) =>
        device != null && Parse(raw).TryGetValue(Sanitize(device), out var ms) ? ms : 0;

    /// <summary>Returns <paramref name="raw"/> with <paramref name="device"/>'s delay set (0 removes it).</summary>
    public static string Set(string? raw, string device, int ms)
    {
        var delays = new Dictionary<string, int>(Parse(raw), StringComparer.OrdinalIgnoreCase);
        var key = Sanitize(device);
        if (ms <= 0) delays.Remove(key);
        else delays[key] = Math.Clamp(ms, 0, MaxDelayMs);
        return Format(delays);
    }

    /// <summary>The name the delay is stored under for the configured output: the chosen device, or
    /// — when the user follows the system default — whatever device that is right now.</summary>
    public static string ResolveDeviceKey(string? configuredMode, string? configuredDevice, IAudioOutputBackend backend)
    {
        var mode = Enum.TryParse<AudioOutputMode>(configuredMode, out var parsed) ? parsed : AudioOutputMode.WasapiShared;
        try
        {
            return Sanitize(backend.ResolveOutputDeviceName(mode, configuredDevice));
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "[OutputDelay] Could not resolve the output device name; using the configured one");
            return Sanitize(configuredDevice ?? "System default");
        }
    }

    // '|' separates entries and line breaks would end the ini value.
    private static string Sanitize(string name) =>
        name.Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ').Trim();
}

/// <summary>Maps the decoder's position to the position you hear (see <see cref="OutputDelaySettings"/>).</summary>
public static class OutputDelayClock
{
    /// <summary>
    /// The playhead to show, in file seconds. While playing it trails the decoder by the output
    /// delay (scaled by the playback speed, since the delay is wall-clock time), but never runs
    /// behind <paramref name="anchorSeconds"/> — the position playback last started, resumed or was
    /// seeked from — so a seek or resume holds the playhead still until its sound arrives instead
    /// of jumping back. Paused, the decoder position is the truth: playback resumes from there.
    /// </summary>
    public static double DisplaySeconds(double decoderSeconds, double anchorSeconds, double delaySeconds, double speed, bool playing)
    {
        if (!playing || delaySeconds <= 0) return decoderSeconds;
        double behind = decoderSeconds - delaySeconds * Math.Max(0.01, speed);
        return Math.Min(decoderSeconds, Math.Max(anchorSeconds, behind));
    }
}

/// <summary>
/// Measures the output delay from taps: a click plays every <see cref="PeriodSeconds"/> from file
/// time 0, the user taps on each click they hear, and the delay is how far after each click (on the
/// clock of samples handed to the device) the taps land. The median ignores the odd early or
/// missed tap; the spread says whether the taps were steady enough to trust.
/// </summary>
public sealed class TapLatencyEstimator
{
    /// <summary>Taps before this many are the user finding the beat, not tapping on it.</summary>
    public const int WarmupTaps = 2;
    public const int RequiredTaps = 8;
    /// <summary>A spread above this means the taps were too uneven to trust.</summary>
    public const double MaxTrustedSpreadMs = 60;

    private readonly List<double> _offsets = new();
    private int _taps;

    public TapLatencyEstimator(double periodSeconds)
    {
        if (periodSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(periodSeconds));
        PeriodSeconds = periodSeconds;
    }

    public double PeriodSeconds { get; }

    /// <summary>Taps counted towards the measurement (warm-up taps excluded).</summary>
    public int CountedTaps => _offsets.Count;

    public bool HasResult => _offsets.Count >= RequiredTaps;

    /// <summary>Records a tap at <paramref name="clockSeconds"/> on the click track's clock. A tap
    /// up to a quarter period before a click counts as early for that click (negative offset);
    /// anything later counts as a delay of up to three quarters of a period.</summary>
    public void AddTap(double clockSeconds)
    {
        _taps++;
        if (_taps <= WarmupTaps) return;
        double phase = clockSeconds % PeriodSeconds;
        if (phase < 0) phase += PeriodSeconds;
        if (phase >= PeriodSeconds * 0.75) phase -= PeriodSeconds;
        _offsets.Add(phase);
    }

    /// <summary>The measured delay in whole milliseconds (never negative), or null before
    /// <see cref="RequiredTaps"/> counted taps.</summary>
    public int? DelayMs => HasResult
        ? (int)Math.Round(Math.Clamp(Median(_offsets), 0, OutputDelaySettings.MaxDelayMs / 1000.0) * 1000)
        : null;

    /// <summary>Median distance of the taps from the measured delay, in milliseconds.</summary>
    public double? SpreadMs
    {
        get
        {
            if (!HasResult) return null;
            double median = Median(_offsets);
            return Math.Round(Median(_offsets.Select(o => Math.Abs(o - median)).ToList()) * 1000);
        }
    }

    public bool IsTrusted => SpreadMs is double spread && spread <= MaxTrustedSpreadMs;

    public void Reset()
    {
        _offsets.Clear();
        _taps = 0;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
