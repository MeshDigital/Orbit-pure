using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels.Workstation;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// Test-drives the Workstation in a sandbox: ORBIT's real services on a throwaway profile
/// (ORBIT_PROFILE_DIR, so the user's config, library and logins are never touched), a library of
/// three generated tracks with kick/bass patterns at DJ tempos, driven through the page's own
/// commands. Nothing is played: decks are loaded, never started.
/// </summary>
static class WorkstationSnapshots
{
    public static void Run(string output, string temp, int width, int height, Action<Window, string> save, Action pump)
    {
        var profile = Path.Combine(temp, "profile");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        var music = Path.Combine(temp, "ws-music");
        Directory.CreateDirectory(music);
        var tracks = new[]
        {
            ("Sub Focus", "Ember", 174.0, "8A"),
            ("Netsky", "Rio", 174.0, "9A"),
            ("Fisher", "Losing It", 125.0, "7A"),
        };
        var files = tracks.Select((t, i) => MakeTrack(Path.Combine(music, $"{i + 1:00} {t.Item1} - {t.Item2}.wav"), t.Item3, 55 + i * 7)).ToList();

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();

        using (var db = new AppDbContext())
        {
            db.Database.EnsureCreated();
            var playlist = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Friday DnB warm-up", SourceType = "Manual", TotalTracks = 3, CreatedAt = DateTime.UtcNow };
            db.Projects.Add(playlist);
            for (int i = 0; i < tracks.Length; i++)
            {
                var (artist, title, bpm, key) = tracks[i];
                var hash = $"ws-{i}";
                db.LibraryEntries.Add(new LibraryEntryEntity
                {
                    UniqueHash = hash, Artist = artist, Title = title, FilePath = files[i], Format = "wav", Bitrate = 1411,
                    DurationSeconds = 96, BPM = bpm, MusicalKey = key, AvailabilityState = TrackAvailabilityState.Ready,
                });
                db.PlaylistTracks.Add(new PlaylistTrackEntity
                {
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackUniqueHash = hash, Artist = artist, Title = title,
                    ResolvedFilePath = files[i], Status = TrackStatus.Downloaded, SortOrder = i, BPM = bpm, MusicalKey = key,
                });
            }
            db.SaveChanges();
        }

        var vm = provider.GetRequiredService<WorkstationViewModel>();
        var page = provider.GetRequiredService<WorkstationPage>();
        page.DataContext ??= vm;
        var window = new Window { Width = width, Height = height, Content = page };
        window.Show();
        Settle(pump, 600);
        save(window, Path.Combine(output, "workstation-1-empty.png"));

        var library = provider.GetRequiredService<ILibraryService>();
        var job = library.LoadAllPlaylistJobsAsync().GetAwaiter().GetResult().First(p => p.SourceTitle == "Friday DnB warm-up");
        vm.LoadPlaylistCommand.Execute(job).Subscribe();
        Settle(pump, 1500);
        save(window, Path.Combine(output, "workstation-2-playlist.png"));

        var list = library.GetPagedPlaylistTracksAsync(job.Id, 0, 50).GetAwaiter().GetResult().OrderBy(t => t.SortOrder).ToList(); // the loader the page uses (it fills in cue counts)
        // The Workstation only loads analysed tracks: run the page's own Analyze action first.
        foreach (var t in list.Take(2))
        {
            vm.RepairTrackCommand.Execute(t).Subscribe();
            Settle(pump, 45000);
        }
        save(window, Path.Combine(output, "workstation-2b-after-analyze.png"));
        // Synthetic tracks have no song structure, so analysis can't place cues; give them the few
        // cues analysis would put on real music so the decks accept them.
        using (var db = new AppDbContext())
        {
            foreach (var hash in new[] { "ws-0", "ws-1" })
                foreach (var (sec, label) in new[] { (0.0, "Intro"), (22.07, "Build"), (44.14, "Drop"), (77.24, "Outro") })
                    db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = hash, TimestampInSeconds = sec, Label = label });
            db.SaveChanges();
        }
        list = library.GetPagedPlaylistTracksAsync(job.Id, 0, 50).GetAwaiter().GetResult().OrderBy(t => t.SortOrder).ToList(); // the loader the page uses (it fills in cue counts)
        vm.LoadPlaylistCommand.Execute(job).Subscribe();
        Settle(pump, 1500);
        vm.LoadToDeckACommand.Execute(list[0]).Subscribe();
        Settle(pump, 4000);
        vm.LoadToDeckBCommand.Execute(list[1]).Subscribe();
        Settle(pump, 4000);
        save(window, Path.Combine(output, "workstation-3-two-decks.png"));

        vm.SetModeCommand.Execute(WorkstationMode.Flow).Subscribe();
        Settle(pump, 1500);
        save(window, Path.Combine(output, "workstation-4-set-plan.png"));

        vm.FocusDeckCommand.Execute("A").Subscribe();
        vm.ZoomOutCommand.Execute().Subscribe();
        Settle(pump, 800);
        save(window, Path.Combine(output, "workstation-5-focused-zoomed.png"));

        window.Close();
        try { provider.Dispose(); }
        catch (ObjectDisposedException ex) { Console.Error.WriteLine("Service container dispose: " + ex.Message); }
    }

    internal static void Settle(Action pump, int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            pump();
            Thread.Sleep(50);
        }
        pump();
    }

    /// <summary>96 s of a kick on every beat, an off-beat sub bass and a hat, stereo 44.1 kHz.</summary>
    internal static string MakeTrack(string path, double bpm, double bassHz)
    {
        const int rate = 44100;
        int frames = rate * 96;
        double beat = 60.0 / bpm;
        var rng = new Random(path.Length);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2));
        var buffer = new float[2 * 4096];
        for (int start = 0; start < frames; start += 4096)
        {
            int n = Math.Min(4096, frames - start);
            for (int i = 0; i < n; i++)
            {
                double t = (start + i) / (double)rate;
                double inBeat = t % beat;
                double kick = Math.Sin(2 * Math.PI * (50 + 120 * Math.Exp(-inBeat * 30)) * inBeat) * Math.Exp(-inBeat * 9);
                double offBeat = (t + beat / 2) % beat;
                double bass = 0.35 * Math.Sin(2 * Math.PI * bassHz * t) * Math.Exp(-offBeat * 5) * (t > 16 * beat ? 1 : 0);
                double hat = (t % (beat / 2)) < 0.02 ? (rng.NextDouble() * 2 - 1) * 0.08 : 0;
                float s = (float)(0.55 * kick + bass + hat);
                buffer[2 * i] = buffer[2 * i + 1] = s;
            }
            writer.WriteSamples(buffer, 0, 2 * n);
        }
        return path;
    }
}
