using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;

/// <summary>
/// Test-drives vocal measuring (#673) end to end in a sandbox: ORBIT's real services on a throwaway profile,
/// the real stem model (copied into the sandbox's Components folder), and one real track read from
/// SNAP_VOCAL_FILE (never modified). Prep for Mix runs on a one-track playlist; the stored sections are printed.
/// Opt-in: SNAP_ONLY=vocals SNAP_VOCAL_FILE=... SNAP_STEM_MODEL=...\htdemucs.onnx
/// </summary>
static class VocalsSnapshots
{
    public static void Run(string temp)
    {
        var file = Environment.GetEnvironmentVariable("SNAP_VOCAL_FILE");
        var model = Environment.GetEnvironmentVariable("SNAP_STEM_MODEL");
        if (file is null || !File.Exists(file) || model is null || !(File.Exists(model) || Directory.Exists(model)))
        {
            Console.WriteLine("vocals: set SNAP_VOCAL_FILE and SNAP_STEM_MODEL");
            return;
        }

        var profile = Path.Combine(temp, "profile-vocals");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));
        // The model goes where Settings → Advanced → Components puts it.
        Directory.CreateDirectory(SLSKDONET.Services.Components.ComponentCatalog.ModelsDirectory);
        // A folder means the high-quality set (htdemucs_ft_*.onnx).
        foreach (var source in Directory.Exists(model) ? SLSKDONET.Services.Audio.Separation.DemucsModelManager.HtDemucsFtFiles.Select(f => Path.Combine(model, f.FileName)) : new[] { model })
            File.Copy(source, Path.Combine(SLSKDONET.Services.Components.ComponentCatalog.ModelsDirectory, Path.GetFileName(source)), overwrite: true);

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        using var provider = services.BuildServiceProvider();

        Guid playlistId;
        using (var db = new AppDbContext())
        {
            db.Database.EnsureCreated();
            var playlist = new PlaylistJobEntity { Id = Guid.NewGuid(), SourceTitle = "Vocal test", SourceType = "Manual", TotalTracks = 1, CreatedAt = DateTime.UtcNow };
            playlistId = playlist.Id;
            db.Projects.Add(playlist);
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "vocal-1", Artist = "Test", Title = Path.GetFileNameWithoutExtension(file), FilePath = file, Format = Path.GetExtension(file).TrimStart('.'), AvailabilityState = TrackAvailabilityState.Ready });
            db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackUniqueHash = "vocal-1", Artist = "Test", Title = "Vocal test", ResolvedFilePath = file, Status = TrackStatus.Downloaded, SortOrder = 0 });
            db.SaveChanges();
        }

        var prep = provider.GetRequiredService<SLSKDONET.Services.AudioAnalysis.IPlaylistPrepService>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = Task.Run(() => prep.PrepareAsync(playlistId, new Progress<SLSKDONET.Services.AudioAnalysis.PlaylistPrepProgress>(p => Console.WriteLine("  " + p.StatusText)))).GetAwaiter().GetResult();
        Console.WriteLine($"vocals: prep {result.Prepared} prepared, {result.Failed} failed, {sw.Elapsed.TotalSeconds:0}s; errors: {string.Join(" | ", result.Errors)}");

        using (var db = new AppDbContext())
        {
            var f = db.AudioFeatures.FirstOrDefault(x => x.TrackUniqueHash == "vocal-1");
            Console.WriteLine($"vocals: duration {f?.TrackDuration:0}s, type {f?.DetectedVocalType}, density {f?.VocalDensity:0.00}, sections {f?.VocalSectionsJson ?? "(none)"}");
        }
    }
}
