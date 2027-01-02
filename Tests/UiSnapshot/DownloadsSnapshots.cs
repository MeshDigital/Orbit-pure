using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels.Downloads;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// The Download Center on a throwaway profile. The real page and view model are fed the same
/// events the engine publishes; the engine itself is never started and nothing goes online.
/// Opt-in: SNAP_ONLY=downloads
/// </summary>
static class DownloadsSnapshots
{
    private static readonly Color[] Covers =
    {
        Colors.SteelBlue, Colors.IndianRed, Colors.DarkSeaGreen, Colors.SlateBlue, Colors.Peru, Colors.CadetBlue, Colors.DarkOrchid,
    };

    public static void Run(string output, string temp, int width, int height, Action<Window, string> save, Action pump)
    {
        var profile = Path.Combine(temp, "downloads-profile");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        services.AddSingleton(sp => new ArtworkCacheService(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArtworkCacheService>.Instance, new System.Net.Http.HttpClient(), Path.Combine(profile, "art")));
        using var provider = services.BuildServiceProvider();

        var summer = Guid.NewGuid();
        var dnb = Guid.NewGuid();
        var wishlist = Guid.NewGuid();
        var covers = Covers.Select((c, i) => Cover(Path.Combine(profile, $"cover-{i}.png"), c)).ToArray();
        using (var db = new AppDbContext())
        {
            db.Database.EnsureCreated();
            foreach (var (id, title, have, missing) in new[] { (summer, "Summer Set 2026", 23, 9), (dnb, "Friday DnB warm-up", 11, 6), (wishlist, "Wishlist", 4, 41) })
            {
                db.Projects.Add(new PlaylistJobEntity { Id = id, SourceTitle = title, SourceType = "Manual", TotalTracks = have + missing, CreatedAt = DateTime.UtcNow });
                for (int i = 0; i < have + missing; i++)
                    db.PlaylistTracks.Add(new PlaylistTrackEntity
                    {
                        Id = Guid.NewGuid(), PlaylistId = id, TrackUniqueHash = $"{title}-{i}", Artist = "Artist", Title = $"Track {i}",
                        Status = i < have ? TrackStatus.Downloaded : TrackStatus.Missing,
                    });
            }
            db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = wishlist, TrackUniqueHash = "hold-1", Artist = "Aphex Twin", Title = "Unreleased Dub 4", Status = TrackStatus.OnHold, SearchRetryCount = 3 });
            db.SaveChanges();
        }

        var vm = provider.GetRequiredService<DownloadCenterViewModel>();
        var bus = provider.GetRequiredService<IEventBus>();
        var window = new Window { Width = width, Height = height, Content = new DownloadsPage(vm) };
        window.Show();
        pump();
        save(window, Path.Combine(output, "downloads-0-missing-only.png"));

        var done = Path.Combine(profile, "done.flac");
        File.WriteAllBytes(done, new byte[31_400_000]);
        PlaylistTrack T(string hash, string artist, string title, string album, Guid playlist, string playlistName, int cover, Action<PlaylistTrack>? with = null)
        {
            var t = new PlaylistTrack
            {
                Id = Guid.NewGuid(), PlaylistId = playlist, SourcePlaylistId = playlist, SourcePlaylistName = playlistName, TrackUniqueHash = hash, Artist = artist,
                Title = title, Album = album, AlbumArtUrl = cover < 0 ? null : covers[cover], AddedAt = DateTime.UtcNow.AddMinutes(-30), CanonicalDuration = 254_000,
            };
            with?.Invoke(t);
            return t;
        }
        void Done(PlaylistTrack t, string format, int bitrate, double bpm, string key, int minutesAgo, IntegrityLevel integrity, string? quality)
        {
            t.Status = TrackStatus.Downloaded; t.Format = format; t.Bitrate = bitrate; t.BPM = bpm; t.MusicalKey = key; t.ResolvedFilePath = done;
            t.CompletedAt = DateTime.UtcNow.AddMinutes(-minutesAgo); t.SearchStartedAt = t.CompletedAt.Value.AddSeconds(-48); t.Integrity = integrity; t.QualityDetails = quality;
            t.IsTranscoded = integrity == IntegrityLevel.Suspicious;
        }
        const string Summer = "Summer Set 2026", Dnb = "Friday DnB warm-up";
        var rows = new List<(PlaylistTrack, PlaylistTrackState?)>
        {
            (T("d1", "Sub Focus", "Solar System", "Evolve", dnb, Dnb, 0), PlaylistTrackState.Pending),
            (T("d2", "Fred again.. & Swedish House Mafia", "Turn On The Lights again.. (feat. Future) [Extended Mix]", "USB", summer, Summer, 1), PlaylistTrackState.Pending),
            (T("d3", "Netsky", "Rio", "Second Nature", dnb, Dnb, -1), PlaylistTrackState.Pending),
            (T("s1", "Bicep", "Glue", "Bicep", summer, Summer, 2), PlaylistTrackState.Pending),
            (T("s2", "Overmono", "So U Kno", "Good Lies", summer, Summer, 3), PlaylistTrackState.Pending),
            (T("q1", "Four Tet", "Baby", "Sixteen Oceans", summer, Summer, 4), PlaylistTrackState.Pending),
            (T("q2", "Camo & Krooked", "Ember", "Mosaik", dnb, Dnb, 5), PlaylistTrackState.Pending),
            (T("q3", "Peggy Gou", "Nanana", "", summer, Summer, 6), PlaylistTrackState.Paused),
            (T("f1", "Jamie xx", "Baddy On The Floor", "In Waves", summer, Summer, 0), PlaylistTrackState.Pending),
            (T("f2", "Wilkinson", "Afterglow", "Lazers Not Included", dnb, Dnb, 1), PlaylistTrackState.Pending),
            (T("f3", "DJ Seinfeld", "U", "Time Spent Away From U", summer, Summer, 2), PlaylistTrackState.Pending),
            (T("c1", "Disclosure", "You & Me (Flume Remix)", "Settle", summer, Summer, 3, t => Done(t, "flac", 1011, 70, "8A", 4, IntegrityLevel.Gold, "Genuine lossless | cutoff: 21.8 kHz | confidence: 96%")), PlaylistTrackState.Completed),
            (T("c2", "Chase & Status", "Baddadan", "2 Ruff", dnb, Dnb, 4, t => Done(t, "flac", 934, 174, "5A", 22, IntegrityLevel.Suspicious, "Likely transcode | cutoff: 16.0 kHz | confidence: 91%")), PlaylistTrackState.Completed),
            (T("c3", "Barry Can't Swim", "Sunsleeper", "When Will We Land?", summer, Summer, 5, t => Done(t, "mp3", 320, 124, "11B", 60 * 26, IntegrityLevel.None, null)), PlaylistTrackState.Completed),
        };
        var more = new[] { ("Sub Focus", "Tidal Wave"), ("Camelphat", "Cola"), ("Pendulum", "Watercolour"), ("Fisher", "Losing It"), ("High Contrast", "If We Ever"), ("Bonobo", "Kerala") };
        for (int i = 0; i < 12; i++)
            rows.Add((T($"more{i}", more[i % 6].Item1, more[i % 6].Item2 + (i < 6 ? "" : " (Extended Mix)"), "Single", i % 2 == 0 ? summer : dnb, i % 2 == 0 ? Summer : Dnb, i % 7), PlaylistTrackState.Pending));
        bus.Publish(new BatchTracksAddedEvent(rows));
        pump();

        void State(string hash, PlaylistTrackState state, string? peer = null, string? error = null, DownloadFailureReason reason = DownloadFailureReason.None, SearchAttemptLog? log = null) =>
            bus.Publish(new TrackStateChangedEvent(hash, Guid.Empty, state, reason, error, log, peer));
        void Say(string hash, string message, bool error = false) => bus.Publish(new TrackDetailedStatusEvent(hash, message, error));

        foreach (var h in new[] { "d1", "d2", "d3", "s1", "s2", "q1", "f1", "f2" }) State(h, PlaylistTrackState.Searching);
        pump();
        foreach (var (h, user) in new[] { ("d1", "vinyl_vault"), ("d2", "nordic_crates"), ("d3", "vinyl_vault") })
        {
            Say(h, "Rejected lofi_larry: Bitrate Too Low (Lossy Fallback)", true);
            Say(h, "Rejected beat_digger: High-Risk Duration Mismatch", true);
            Say(h, $"🧠 Selected {user}'s file");
        }
        bus.Publish(new TrackSearchSentEvent("s1")); // s2 still waits its turn
        Say("s1", "Rejected lofi_larry: Bitrate Too Low (Lossy Fallback)", true);
        Say("s1", "Rejected crate_cat: High-Risk Duration Mismatch", true);
        Say("s1", "Rejected old_files: Bitrate Too Low (Lossy Fallback)", true);
        pump();
        foreach (var (h, t) in new[] { ("d1", rows[0].Item1), ("d2", rows[1].Item1), ("d3", rows[2].Item1) }) { t.Format = h == "d3" ? "mp3" : "flac"; t.Bitrate = h == "d3" ? 320 : 987; if (h == "d1") t.QualityDetails = "987kbps|16bit|44100Hz"; }
        State("d1", PlaylistTrackState.Downloading, "vinyl_vault");
        State("d2", PlaylistTrackState.Downloading, "nordic_crates");
        State("d3", PlaylistTrackState.Downloading, "vinyl_vault");
        State("q1", PlaylistTrackState.Queued, "busy_peer");
        var rejected = new SearchAttemptLog { ResultsCount = 9, Top3RejectedResults = new List<RejectedResult>
        {
            new() { Rank = 1, Username = "lofi_larry", Bitrate = 192, Format = "mp3", Filename = @"music\Jamie xx - Baddy On The Floor.mp3", ShortReason = "Bitrate too low", RejectionReason = "Bitrate too low" },
            new() { Rank = 2, Username = "crate_cat", Bitrate = 128, Format = "mp3", Filename = @"mp3\baddy on the floor.mp3", ShortReason = "Bitrate too low", RejectionReason = "Bitrate too low" },
            new() { Rank = 3, Username = "old_files", Bitrate = 320, Format = "mp3", Filename = @"Baddy On The Floor (Live).mp3", ShortReason = "Duration mismatch", RejectionReason = "Duration mismatch" },
        } };
        State("f1", PlaylistTrackState.Failed, error: "All results rejected", reason: DownloadFailureReason.AllResultsRejectedQuality, log: rejected);
        State("f2", PlaylistTrackState.Failed, error: "Remote peer closed the connection", reason: DownloadFailureReason.TransferFailed);
        State("f3", PlaylistTrackState.Cancelled);
        pump();

        var sizes = new Dictionary<string, (long Total, double Rate, double From)> { ["d1"] = (34_200_000, 1_900_000, 0.35), ["d2"] = (58_900_000, 820_000, 0.1), ["d3"] = (9_300_000, 260_000, 0.5) };
        var rnd = new Random(4);
        for (int tick = 0; tick < 12; tick++)
        {
            foreach (var (h, s) in sizes)
            {
                var got = (long)Math.Min(s.Total * 0.97, s.Total * s.From + s.Rate * tick * 0.55 * (0.8 + rnd.NextDouble() * 0.4));
                bus.Publish(new TrackProgressChangedEvent(h, 100.0 * got / s.Total, got, s.Total));
            }
            Thread.Sleep(250);
            pump();
        }
        // A few that finished this session, for the session figures and the estimate.
        foreach (var h in new[] { "c1", "c2", "c3" })
        {
            State(h, PlaylistTrackState.Completed);
            vm.Overview.Session.Completed(h, 31_400_000, DateTime.UtcNow.AddMinutes(h == "c1" ? -9 : -2));
        }
        Thread.Sleep(1200);
        pump();
        save(window, Path.Combine(output, "downloads-1-tracks.png"));

        foreach (var status in new[] { ThrottleStatus.Suspected, ThrottleStatus.Confirmed })
        {
            bus.Publish(new SearchLimitChangedEvent(status, DateTime.UtcNow.AddMinutes(5)));
            Thread.Sleep(1200);
            pump();
            save(window, Path.Combine(output, $"downloads-8-soulseek-{status}.png"));
        }
        bus.Publish(new SearchLimitChangedEvent(ThrottleStatus.None, null));
        pump();

        vm.ShowPeerLanes = true;
        pump();
        save(window, Path.Combine(output, "downloads-2-peers.png"));
        vm.ShowPeerLanes = false;

        foreach (var (hash, name) in new[] { ("d1", "downloading"), ("s1", "searching"), ("f1", "failed"), ("c2", "completed") })
        {
            var row = vm.HubActiveRows.Concat(vm.HubAttentionRows).Concat(vm.HubCompletedRows).First(r => r.Track.GlobalId == hash);
            row.SelectCommand.Execute(null);
            pump();
            save(window, Path.Combine(output, $"downloads-3-details-{name}.png"));
        }
        vm.ClearHubSelectionCommand.Execute(null);

        vm.GroupActiveByPlaylist = true;
        pump();
        if (vm.ActiveGroups.Count > 0) vm.ActiveGroups[0].IsExpanded = true;
        pump();
        save(window, Path.Combine(output, "downloads-4-playlists.png"));
        vm.GroupActiveByPlaylist = false;

        vm.FilterCompleted = true;
        pump();
        save(window, Path.Combine(output, "downloads-5-completed.png"));
        vm.FilterFailed = true;
        pump();
        save(window, Path.Combine(output, "downloads-6-failed.png"));
        vm.FilterAll = true;

        window.Width = 1024;
        vm.HubActiveRows.First().SelectCommand.Execute(null);
        pump();
        save(window, Path.Combine(output, "downloads-7-narrow.png"));
        window.Close();
    }

    internal static string Cover(string path, Color color)
    {
        using var bmp = new RenderTargetBitmap(new PixelSize(300, 300));
        using (var ctx = bmp.CreateDrawingContext())
        {
            ctx.FillRectangle(new SolidColorBrush(color), new Rect(0, 0, 300, 300));
            ctx.DrawEllipse(new SolidColorBrush(Colors.White, 0.35), null, new Point(190, 120), 90, 90);
        }
        bmp.Save(path);
        return path;
    }
}
