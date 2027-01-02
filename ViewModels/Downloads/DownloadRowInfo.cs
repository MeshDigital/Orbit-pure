using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels.Downloads;

/// <summary>One "label: value" line in the details panel. The value updates in place while a transfer runs.</summary>
public sealed class DownloadFactViewModel : ReactiveUI.ReactiveObject
{
    private string _value;
    public DownloadFactViewModel(string label, string value) { Label = label; _value = value; }
    public string Label { get; }
    public string Value { get => _value; set => ReactiveUI.IReactiveObjectExtensions.RaiseAndSetIfChanged(this, ref _value, value); }
}

/// <summary>Why offered files were turned down, as one bar: "Bitrate too low", 3 of 5.</summary>
public sealed record RejectionReason(string Label, int Count, double Share)
{
    public string CountText => CountFormat.N(Count);
}

/// <summary>
/// The words and numbers on a Download Center row, built from what ORBIT knows about the track.
/// Pure functions, so they are unit-tested directly.
/// </summary>
public static class DownloadRowInfo
{
    /// <summary>Second line under the title: "Artist · Album".</summary>
    public static string Subtitle(PlaylistTrack track)
    {
        var artist = track.Artist?.Trim() ?? string.Empty;
        var album = track.Album?.Trim() ?? string.Empty;
        if (album.Length == 0 || string.Equals(album, track.Title?.Trim(), StringComparison.OrdinalIgnoreCase)) return artist;
        return artist.Length == 0 ? album : $"{artist} · {album}";
    }

    /// <summary>"FLAC 16/44.1", "FLAC 987", "MP3 320". Empty while no file has been chosen.</summary>
    public static string Quality(UnifiedTrackViewModel track, DownloadRowStatus status)
    {
        if (status is not (DownloadRowStatus.Downloading or DownloadRowStatus.Verifying or DownloadRowStatus.Completed)) return string.Empty;
        var format = track.FileFormat;
        if (track.BitDepth > 0 && track.SampleRateHz > 0 && Services.Audio.AudioFormats.LosslessTokenSet.Contains(format.ToLowerInvariant()))
            return $"{format} {track.BitDepth}/{(track.SampleRateHz / 1000.0).ToString("0.#", CultureInfo.InvariantCulture)}".Trim();
        return track.Model.Bitrate is > 0 ? $"{format} {track.Model.Bitrate}".Trim() : format;
    }

    /// <summary>The line under the status: what is happening, or what came of it.</summary>
    public static string Activity(UnifiedTrackViewModel track, DownloadRowStatus status, DateTime nowLocal, bool underItsPlaylist = false)
    {
        var playlist = underItsPlaylist ? null : Playlist(track.Model);
        switch (status)
        {
            case DownloadRowStatus.Downloading:
                if (track.BytesReceived <= 0)
                {
                    var peerDisplay = PeerDisplayName(track);
                    return peerDisplay != null ? $"Waiting for {peerDisplay}" : "Starting the transfer";
                }
                return Join(Transferred(track),
                    track.TransferTimeLeft is { } left ? $"{TimeLeft(left)} left" : track.CurrentSpeedBytes <= 0 ? "no data" : null);

            case DownloadRowStatus.Verifying:
                return "Checking the file";

            case DownloadRowStatus.Searching:
                var offers = Offers(track);
                var refused = track.SearchFilteredCount;
                if (offers == 0 && !string.IsNullOrWhiteSpace(track.Model.ChosenPeerFallbackMessage))
                    return track.Model.ChosenPeerFallbackMessage!;
                if (!track.SearchSent && offers == 0)
                    return Join("Waiting its turn to search", track.WasSearched ? track.SearchDurationDisplay : null);
                return Join(
                    offers == 0 ? "No offers yet" : CountFormat.Of(offers, "offer"),
                    refused > 0 ? $"{CountFormat.N(refused)} rejected" : null,
                    track.UsedMp3Fallback ? "MP3 too" : null,
                    track.WasSearched ? track.SearchDurationDisplay : null);

            case DownloadRowStatus.Completed:
                return Join(
                    track.Model.Integrity switch
                    {
                        IntegrityLevel.Gold => "Lossless confirmed",
                        IntegrityLevel.Suspicious => "Probably not real lossless",
                        _ => null,
                    },
                    Finished(track.Model, nowLocal)) is { Length: > 0 } done ? done : "In your library";

            case DownloadRowStatus.Cancelled:
                return playlist ?? "Retry to search again";

            case DownloadRowStatus.Failed:
                if (track.State == PlaylistTrackState.Stalled)
                    return string.IsNullOrWhiteSpace(track.LastPeerName) ? "The peer went silent" : $"{track.LastPeerName} went silent";
                var reasons = Rejections(track);
                if (reasons.Count > 0)
                    return $"{CountFormat.N(reasons.Sum(r => r.Count))} rejected: {string.Join(", ", reasons.Take(2).Select(r => char.ToLowerInvariant(r.Label[0]) + r.Label[1..]))}";
                return !string.IsNullOrWhiteSpace(track.FailureActionSuggestion) ? track.FailureActionSuggestion
                    : track.LastPeerName is { Length: > 0 } peer ? $"From {peer}"
                    : playlist ?? string.Empty;

            default:
                if (track.State == PlaylistTrackState.Paused)
                    return "Skipped until you resume it";

                var chosenPeer = PeerDisplayName(track);
                if (track.State == PlaylistTrackState.Queued)
                {
                    if (chosenPeer != null)
                        return $"In the queue of {chosenPeer}";
                }
                else if (chosenPeer != null &&
                         (track.State == PlaylistTrackState.WaitingForConnection ||
                          !string.IsNullOrWhiteSpace(track.Model.ChosenSource?.Username)))
                {
                    return $"Waiting for {chosenPeer}";
                }

                return playlist ?? "Waiting for a free slot";
        }
    }

    private static string? PeerDisplayName(UnifiedTrackViewModel track)
    {
        var peer = !string.IsNullOrWhiteSpace(track.PeerName)
            ? track.PeerName
            : track.Model.ChosenSource?.Username;
        return string.IsNullOrWhiteSpace(peer) ? null : peer;
    }

    /// <summary>
    /// What the raw error adds to the failure shown above it. The engine builds that error from the
    /// same message and suggestion, so without this the panel said everything twice.
    /// </summary>
    public static string FailureExtra(UnifiedTrackViewModel track)
    {
        var text = track.FailureReason ?? string.Empty;
        foreach (var known in new[] { track.FailureDisplayMessage, track.FailureActionSuggestion })
            if (!string.IsNullOrWhiteSpace(known)) text = text.Replace(known, string.Empty, StringComparison.OrdinalIgnoreCase);
        text = text.Trim(' ', '.', '-', ':');
        return track.FailureDisplayMessage?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ? string.Empty : text;
    }

    /// <summary>"5.1 of 8.2 MB", or just "5.1 MB" when the peer didn't give a size.</summary>
    public static string Transferred(UnifiedTrackViewModel track)
    {
        if (track.TotalBytes <= 0) return track.BytesReceived > 0 ? NumFormat.Size(track.BytesReceived) : string.Empty;
        var total = NumFormat.Size(track.TotalBytes);
        var got = NumFormat.Size(track.BytesReceived);
        var unit = total[total.LastIndexOf(' ')..];
        return got.EndsWith(unit, StringComparison.Ordinal) ? $"{got[..^unit.Length]} of {total}" : $"{got} of {total}";
    }

    /// <summary>"0:12", "4:30", "1:02:45"; a transfer that would take longer than a day has no useful number.</summary>
    public static string TimeLeft(TimeSpan left) => left > TimeSpan.FromDays(1) ? "over a day" : NumFormat.Duration(left);

    /// <summary>Files peers offered for this track: accepted, queued or rejected ones, not engine messages.</summary>
    public static int Offers(UnifiedTrackViewModel track) =>
        track.IncomingResults.Count(r => r.Username != "(system)" && r.State is TrackPeerResultState.Filtered or TrackPeerResultState.Matched);

    /// <summary>Rejected offers by reason, most common first.</summary>
    public static IReadOnlyList<RejectionReason> Rejections(UnifiedTrackViewModel track)
    {
        var rejected = track.IncomingResults.Where(r => r.State == TrackPeerResultState.Filtered).Select(r => ReasonLabel(r.Detail)).ToList();
        return rejected.GroupBy(r => r, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RejectionReason(g.First(), g.Count(), (double)g.Count() / rejected.Count))
            .OrderByDescending(r => r.Count).ToList();
    }

    /// <summary>"Bitrate Too Low (Lossy Fallback)" and "Bitrate 192 below 320" style texts, without the part that differs per file.</summary>
    public static string ReasonLabel(string? detail)
    {
        var text = Regex.Replace(detail ?? string.Empty, @"\s*[\(\[:].*$", string.Empty).Trim().TrimEnd('.');
        if (text.Length == 0) return "Not a match";
        return char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant();
    }

    /// <summary>"14:32", "yesterday 14:32", "12 Dec", "12 Dec 2025".</summary>
    public static string When(DateTime local, DateTime nowLocal)
    {
        var c = CultureInfo.InvariantCulture;
        if (local.Date == nowLocal.Date) return local.ToString("HH:mm", c);
        if (local.Date == nowLocal.Date.AddDays(-1)) return $"yesterday {local.ToString("HH:mm", c)}";
        return local.ToString(local.Year == nowLocal.Year ? "d MMM" : "d MMM yyyy", c);
    }

    private static string? Finished(PlaylistTrack track, DateTime nowLocal) =>
        track.CompletedAt is { } at ? When(DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime(), nowLocal) : null;

    private static string? Playlist(PlaylistTrack track) =>
        string.IsNullOrWhiteSpace(track.SourcePlaylistName) ? null : $"For {track.SourcePlaylistName}";

    private static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>The details panel's lines for this track right now, in reading order.</summary>
    public static IReadOnlyList<(string Label, string Value)> Facts(UnifiedTrackViewModel track, DownloadRowStatus status, string size, DateTime nowLocal)
    {
        var facts = new List<(string, string)>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && value != "—") facts.Add((label, value));
        }

        if (status == DownloadRowStatus.Downloading)
        {
            Add("Speed", track.SpeedDisplay);
        }
        Add("Size", size);
        Add("From", track.PeerName ?? track.LastPeerName);
        // A file picked from one user: their upload slot and queue as shown when it was picked (#848).
        if (status != DownloadRowStatus.Completed && track.Model.ChosenSource is { Username.Length: > 0 } chosen)
            Add("Their slots when picked", chosen.HasFreeUploadSlot ? "Free slot" : $"No free slot, queue {chosen.QueueLength}");
        if (track.RemoteQueuePosition > 0) Add("Place in peer's queue", $"#{track.RemoteQueuePosition}");
        Add("Playlist", track.Model.SourcePlaylistName);
        if (status == DownloadRowStatus.Completed)
        {
            Add("Finished", Finished(track.Model, nowLocal));
            Add("Search and download", track.DownloadDurationDisplay);
            if (track.Model.FrequencyCutoff is > 0) Add("Sound up to", NumFormat.Khz(track.Model.FrequencyCutoff.Value));
        }
        if (track.WasSearched)
        {
            Add("Searched for", track.SearchDurationDisplay);
            Add("Looked for", track.UsedMp3Fallback ? "Lossless, then MP3" : null);
        }
        if (track.Model.SearchRetryCount > 0 && status != DownloadRowStatus.Completed) Add("Retries", CountFormat.N(track.Model.SearchRetryCount));
        // "Why is this missing?" (plan S13): what the last search heard, and when ORBIT looks again.
        if (status is DownloadRowStatus.Failed or DownloadRowStatus.Queued)
        {
            Add("Last search", track.Model.LastSearchSummary);
            if (track.Model.NextSearchAt is { } next && next > DateTime.UtcNow)
                Add("Next search", SLSKDONET.Services.SearchRetrySchedule.Describe(DateTime.SpecifyKind(next, DateTimeKind.Utc), DateTime.UtcNow));
        }
        return facts;
    }
}
