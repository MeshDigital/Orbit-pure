using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services.Lyrics;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// Now Playing with the lyrics panel (#676): ORBIT's real player on a throwaway profile with made-up lyrics.
/// Nothing is played and nothing goes online. Opt-in: SNAP_ONLY=lyrics
/// </summary>
static class LyricsSnapshots
{
    public static void Run(string output, string temp, int width, int height, Action<Window, string> save, Action pump)
    {
        var profile = Path.Combine(temp, "lyrics-profile");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        services.AddSingleton<ILyricsService, MadeUpLyrics>();
        using var provider = services.BuildServiceProvider();
        using (var db = new AppDbContext()) db.Database.EnsureCreated();

        var player = provider.GetRequiredService<PlayerViewModel>();
        var page = new NowPlayingPage(player);
        var window = new Window { Width = width, Height = height, Content = page };
        window.Show();
        pump();
        save(window, Path.Combine(output, "lyrics-1-closed.png"));

        player.ToggleLyricsCommand!.Execute(null);
        pump();
        save(window, Path.Combine(output, "lyrics-2-off.png"));

        var lyrics = player.Lyrics!;
        lyrics.TurnOnCommand.Execute().Subscribe();
        pump();
        save(window, Path.Combine(output, "lyrics-3-no-track.png"));

        lyrics.SetTrack(new PlaylistTrack { TrackUniqueHash = "timed", Artist = "Orbit", Title = "Night Drive" });
        pump();
        lyrics.SetPosition(121); // further down than fits: the panel has to scroll
        pump();
        save(window, Path.Combine(output, "lyrics-4-timed.png"));

        foreach (var state in new[] { "words", "none", "instrumental", "offline" })
        {
            lyrics.SetTrack(new PlaylistTrack { TrackUniqueHash = state, Artist = "Orbit", Title = state });
            pump();
            save(window, Path.Combine(output, $"lyrics-5-{state}.png"));
        }

        player.IsQueueOpen = true;
        pump();
        save(window, Path.Combine(output, "lyrics-6-queue.png"));
        window.Close();
    }

    private sealed class MadeUpLyrics : ILyricsService
    {
        public Task<TrackLyrics?> GetAsync(string trackHash, string artist, string title, string? filePath, CancellationToken ct = default)
        {
            var lines = Enumerable.Range(0, 40).Select(i => new LyricLine(trackHash == "timed" ? i * 4 : 0,
                (i % 4) switch { 0 => "City lights are rolling by", 1 => "Every window holds a spark", 2 => "A longer line that has to wrap onto a second row of the panel", _ => "" })).ToList();
            return trackHash switch
            {
                "none" => Task.FromResult<TrackLyrics?>(null),
                "instrumental" => Task.FromResult<TrackLyrics?>(new TrackLyrics(Array.Empty<LyricLine>(), false, IsInstrumental: true)),
                "offline" => throw new System.Net.Http.HttpRequestException("offline"),
                _ => Task.FromResult<TrackLyrics?>(new TrackLyrics(lines, trackHash == "timed")),
            };
        }
    }
}
