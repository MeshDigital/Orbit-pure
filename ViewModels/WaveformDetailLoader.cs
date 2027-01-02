using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.ViewModels;

/// <summary>Reads the sound detail of the track that is open now: a newer track cancels the one before it, and
/// stepping quickly through a list reads nothing until you stay on one.</summary>
public sealed class WaveformDetailLoader(ILogger? logger, Action changed) : IDisposable
{
    private const int SettleMilliseconds = 300;
    private CancellationTokenSource? _cts;
    private string? _path;

    public WaveformDetail? Detail { get; private set; }
    /// <summary>Why there is nothing to see (yet); empty when there is.</summary>
    public string Note { get; private set; } = "";

    /// <summary>Call on the UI thread. <see cref="Detail"/> follows, with a notification each time it changes.</summary>
    public async Task ShowAsync(string? path)
    {
        if (string.Equals(path, _path, StringComparison.OrdinalIgnoreCase)) return;
        _cts?.Cancel();
        _path = path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Set(null, string.IsNullOrEmpty(path) ? "" : "The audio file is missing");
            return;
        }
        var cts = _cts = new CancellationTokenSource();
        Set(null, "Reading the sound…");
        try
        {
            await Task.Delay(SettleMilliseconds, cts.Token);
            var detail = await WaveformDetail.LoadAsync(path, cts.Token);
            if (!cts.IsCancellationRequested) Set(detail, "");
        }
        catch (OperationCanceledException) { logger?.LogDebug("Stopped reading {Path}: another track is open now", path); }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Couldn't read the sound detail of {Path}", path);
            if (!cts.IsCancellationRequested) Set(null, "Couldn't read the sound of this file");
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
        }
    }

    private void Set(WaveformDetail? detail, string note)
    {
        Detail = detail;
        Note = note;
        changed();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts = null;
    }
}
