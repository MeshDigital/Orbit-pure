using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SLSKDONET.Configuration;
using Xunit;

namespace SLSKDONET.Tests.Configuration;

// ─────────────────────────────────────────────────────────────────────────
// ConfigManager uses a hand-written INI reader/writer — every AppConfig field
// must be explicitly listed in both Load() and Save(), or it works for the
// rest of the session but silently reverts to its compiled default on the
// next app restart. These settings were confirmed missing from that
// round-trip (Settings audit, 2026-09): EnableLibrarySharing,
// EnableNetworkActivityMonitor, the three SearchPolicy Safety Gates, and
// RankingProfile (which was being written under a "[MusicalIntelligence]"
// section that Load() never reads).
// ─────────────────────────────────────────────────────────────────────────

public class ConfigManagerPersistenceGapTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveLoad_RoundTripsTheCueForgeV2Switch(bool on)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-v2-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            manager.Save(new AppConfig { CueForgeV2 = on, CueForgeOneTrack = on, CueForgeTracksOpen = on, CueForgeBoardHeight = on ? 410 : 0 });
            var loaded = manager.Load();
            Assert.Equal((on, on, on, on ? 410 : 0), (loaded.CueForgeTracksOpen, loaded.CueForgeV2, loaded.CueForgeOneTrack, loaded.CueForgeBoardHeight));
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void SaveLoad_RoundTripsHowTheLibraryOpens()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-startview-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            var playlist = Guid.NewGuid();
            manager.Save(new AppConfig { LibraryStartView = LibraryStartView.LastOpened, LibraryLastOpenedPlaylistId = playlist, MixStartOrder = MixStartOrder.BestFlow });
            var loaded = manager.Load();
            Assert.Equal(LibraryStartView.LastOpened, loaded.LibraryStartView);
            Assert.Equal(playlist, loaded.LibraryLastOpenedPlaylistId);
            Assert.Equal(MixStartOrder.BestFlow, loaded.MixStartOrder);

            manager.Save(new AppConfig { LibraryStartView = LibraryStartView.NewestPlaylist, LibraryLastOpenedPlaylistId = Guid.Empty });
            loaded = manager.Load();
            Assert.Equal(LibraryStartView.NewestPlaylist, loaded.LibraryStartView);
            Assert.Equal(Guid.Empty, loaded.LibraryLastOpenedPlaylistId); // All tracks was open

            var fresh = new ConfigManager(Path.Combine(Path.GetTempPath(), $"orbit-config-none-{Guid.NewGuid():N}.ini")).Load();
            Assert.Equal(LibraryStartView.AllTracks, fresh.LibraryStartView);
            Assert.Null(fresh.LibraryLastOpenedPlaylistId);
            Assert.Equal(MixStartOrder.Ask, fresh.MixStartOrder);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsTheMiniPlayersPlace_AndHasNoneByDefault()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-mini-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            manager.Save(new AppConfig());
            Assert.True(double.IsNaN(manager.Load().MiniPlayerX));
            manager.Save(new AppConfig { MiniPlayerX = -900, MiniPlayerY = 300, MiniPlayerShade = true });
            var loaded = manager.Load();
            Assert.Equal((-900d, 300d, true), (loaded.MiniPlayerX, loaded.MiniPlayerY, loaded.MiniPlayerShade));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsTheMixViewAndMenuWidth()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-deck-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            manager.Save(new AppConfig { PlayerDeckLanes = true, NavMenuWidth = 210 });
            var loaded = manager.Load();
            Assert.Equal(210, loaded.NavMenuWidth);
            Assert.True(loaded.PlayerDeckLanes);
            manager.Save(new AppConfig());
            Assert.False(manager.Load().PlayerDeckLanes);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsTheme_AndIsDarkByDefault()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-theme-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            Assert.Equal(AppThemeChoice.Dark, manager.Load().Theme);
            foreach (var theme in new[] { AppThemeChoice.Light, AppThemeChoice.System, AppThemeChoice.Dark })
            {
                manager.Save(new AppConfig { Theme = theme });
                Assert.Equal(theme, manager.Load().Theme);
            }
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsGlass_AndIsOnByDefault()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-glass-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            manager.Save(new AppConfig { GlassEnabled = false, ReduceMotion = true });
            Assert.False(manager.Load().GlassEnabled);
            Assert.True(manager.Load().ReduceMotion);
            manager.Save(new AppConfig());
            Assert.True(manager.Load().GlassEnabled);
            Assert.False(manager.Load().ReduceMotion);
            Assert.True(new ConfigManager(tempPath + ".none").Load().GlassEnabled);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsSharingLimitsAndTheBlockList()
    {
        // The block list was never saved or loaded, so it was always empty.
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-sharing-{Guid.NewGuid():N}.ini");

        try
        {
            var manager = new ConfigManager(tempPath);
            manager.Save(new AppConfig
            {
                UploadSlots = 4,
                UploadFilesPerPerson = 25,
                UploadSpeedLimitKiBps = 750,
                BlacklistedUsers = new List<string> { "spam bot", "Mallory" },
                DownloadGateEnabled = true,
                TrustedUsers = new List<string> { "Friend One", "dj pal" },
                DownloadGateMessage = "Hoi = stuur {word} terug;\n voor {days} dagen",
            });
            var loaded = manager.Load();

            Assert.Equal(4, loaded.UploadSlots);
            Assert.Equal(25, loaded.UploadFilesPerPerson);
            Assert.Equal(750, loaded.UploadSpeedLimitKiBps);
            Assert.Equal(new[] { "spam bot", "Mallory" }, loaded.BlacklistedUsers);
            Assert.True(loaded.IsUserBlocked("mallory"));
            Assert.True(loaded.DownloadGateEnabled);
            Assert.Equal(new[] { "Friend One", "dj pal" }, loaded.TrustedUsers);
            Assert.True(loaded.IsUserTrusted("DJ PAL"));
            Assert.Equal("Hoi = stuur {word} terug; voor {days} dagen", loaded.DownloadGateMessage);

            var fresh = new ConfigManager(Path.Combine(Path.GetTempPath(), $"orbit-config-none-{Guid.NewGuid():N}.ini")).Load();
            Assert.Equal(10, fresh.UploadSlots);
            Assert.Equal(100, fresh.UploadFilesPerPerson);
            Assert.Equal(0, fresh.UploadSpeedLimitKiBps);
            Assert.Empty(fresh.BlacklistedUsers);
            Assert.False(fresh.DownloadGateEnabled);
            Assert.Empty(fresh.TrustedUsers);
            Assert.Equal("", fresh.DownloadGateMessage);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsPreviouslyStaleSettings()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-persistence-gap-{Guid.NewGuid():N}.ini");

        try
        {
            var manager = new ConfigManager(tempPath);
            var config = new AppConfig
            {
                EnableLibrarySharing = false,
                EnableNetworkActivityMonitor = false,
                RankingProfile = "DJ Mode",
            };
            config.SearchPolicy.EnforceFileIntegrity = false;
            config.SearchPolicy.EnforceStrictTitleMatch = false;
            config.SearchPolicy.EnforceDurationMatch = false;

            manager.Save(config);
            var loaded = manager.Load();

            Assert.False(loaded.EnableLibrarySharing);
            Assert.False(loaded.EnableNetworkActivityMonitor);
            Assert.Equal("DJ Mode", loaded.RankingProfile);
            Assert.False(loaded.SearchPolicy.EnforceFileIntegrity);
            Assert.False(loaded.SearchPolicy.EnforceStrictTitleMatch);
            Assert.False(loaded.SearchPolicy.EnforceDurationMatch);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void SaveLoad_RoundTripsTheCueForgeDockHeight()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-dock-height-{Guid.NewGuid():N}.ini");
        try
        {
            var manager = new ConfigManager(tempPath);
            manager.Save(new AppConfig { CueForgeDockHeight = 340 });
            Assert.Equal(340, manager.Load().CueForgeDockHeight);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void Load_MissingFile_UsesCompiledDefaults()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-persistence-gap-defaults-{Guid.NewGuid():N}.ini");

        try
        {
            var manager = new ConfigManager(tempPath);
            var loaded = manager.Load();

            Assert.True(loaded.EnableLibrarySharing);
            Assert.True(loaded.EnableNetworkActivityMonitor);
            Assert.True(loaded.SearchPolicy.EnforceFileIntegrity);
            Assert.True(loaded.SearchPolicy.EnforceStrictTitleMatch);
            Assert.True(loaded.SearchPolicy.EnforceDurationMatch);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void Load_IgnoresRemovedTimelineAndOverlaysPanelKeys()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-config-removed-panels-{Guid.NewGuid():N}.ini");

        try
        {
            File.WriteAllText(tempPath, """
                [UI]
                IsTimelinePanelOpen=True
                TimelinePanelWidth=300
                IsOverlaysPanelOpen=True
                OverlaysPanelWidth=250
                """);

            var manager = new ConfigManager(tempPath);
            var loaded = manager.Load();

            Assert.NotNull(loaded);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void SoulseekMinorVersion_IsConstantOutsideReservedRange_AndIgnoresLegacySaved2026()
    {
        Assert.Equal(7702026, AppConfig.SoulseekMinorVersion);
        Assert.NotInRange(AppConfig.SoulseekMinorVersion, 0, 100);
        Assert.NotInRange(AppConfig.SoulseekMinorVersion, 760, 7_699_999);

        var tempPath = Path.Combine(Path.GetTempPath(), $"orbit-soulseek-minor-{Guid.NewGuid():N}.ini");
        try
        {
            File.WriteAllText(tempPath, """
                [Soulseek]
                Port=2242
                MinorVersion=2026
                SoulseekMinorVersion=2026
                """);

            var manager = new ConfigManager(tempPath);
            var loaded = manager.Load();
            Assert.NotNull(loaded);
            Assert.Equal(7702026, AppConfig.SoulseekMinorVersion);

            var deserialized = JsonSerializer.Deserialize<AppConfig>("{\"SoulseekMinorVersion\":2026,\"SoulseekPort\":2243}");
            Assert.NotNull(deserialized);
            Assert.Equal(2243, deserialized!.SoulseekPort);
            Assert.Equal(7702026, AppConfig.SoulseekMinorVersion);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }
}
