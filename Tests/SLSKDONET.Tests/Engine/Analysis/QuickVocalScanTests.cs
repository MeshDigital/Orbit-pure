using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.Tests.Engine.Analysis;

public class QuickVocalScanTests
{
    private static (double StartSeconds, IReadOnlyList<double> VocalDb, IReadOnlyList<double> MixDb) MakeChunk(
        double startSec, int frames, int voicedCount)
    {
        var vocal = new double[frames];
        var mix = new double[frames];
        for (int i = 0; i < frames; i++)
        {
            mix[i] = -12.0;
            vocal[i] = i < voicedCount ? -14.0 : -65.0; // -14 vs -12 is -2 dB (>= -10 dB share and >= -45 dB floor)
        }
        return (startSec, vocal, mix);
    }

    [Fact]
    public void FromStridedChunks_ClassifiesInstrumental_SomeVocals_AndVocal()
    {
        // Instrumental: 0 voiced frames across 3 chunks
        var inst = VocalActivity.FromStridedChunks(
            new[] { MakeChunk(0, 78, 0), MakeChunk(23.4, 78, 0), MakeChunk(46.8, 78, 0) },
            trackDurationSeconds: 180, totalChunks: 9);
        Assert.Equal(VocalType.Instrumental, inst.Class);
        Assert.Equal(0f, inst.VocalShare, 3);
        Assert.False(inst.VocalsOnlyInIntro);

        // Some vocals (chops): 25 of 234 frames (~10.7%), occurring mid-track (80 s > 35% of 180 s)
        var chops = VocalActivity.FromStridedChunks(
            new[] { MakeChunk(0, 78, 0), MakeChunk(80, 78, 25), MakeChunk(120, 78, 0) },
            trackDurationSeconds: 180, totalChunks: 9);
        Assert.Equal(VocalType.VocalChops, chops.Class);
        Assert.InRange(chops.VocalShare, 0.08f, 0.14f);
        Assert.False(chops.VocalsOnlyInIntro);

        // Vocal: 140 of 234 frames (~59.8%)
        var vocal = VocalActivity.FromStridedChunks(
            new[] { MakeChunk(0, 78, 40), MakeChunk(60, 78, 50), MakeChunk(120, 78, 50) },
            trackDurationSeconds: 180, totalChunks: 9);
        Assert.Equal(VocalType.LeadVocal, vocal.Class);
        Assert.InRange(vocal.VocalShare, 0.55f, 0.65f);
        Assert.False(vocal.VocalsOnlyInIntro);
    }

    [Fact]
    public void FromStridedChunks_FlagsVocalsOnlyInIntro_WhenAllSingingEndsWithinFirst35Percent()
    {
        // 200 s track -> first 35% is 70 s. Singing only in chunk at 0..3 s (30 frames = 3.0 s).
        var introOnly = VocalActivity.FromStridedChunks(
            new[] { MakeChunk(0, 78, 30), MakeChunk(75, 78, 0), MakeChunk(150, 78, 0) },
            trackDurationSeconds: 200, totalChunks: 9);

        Assert.Equal(VocalType.VocalChops, introOnly.Class);
        Assert.True(introOnly.VocalsOnlyInIntro);
    }

    [Fact]
    public void ApplyQuickScan_SetsQuickScanFieldsWithoutOverwritingFullSections()
    {
        var features = new AudioFeaturesEntity { TrackUniqueHash = "abc", VocalSectionsJson = null };
        var result = new VocalActivity.QuickVocalScanResult(0.42f, VocalType.LeadVocal, false, 8, 24);

        VocalActivity.ApplyQuickScan(result, features);

        Assert.True(features.VocalQuickScanned);
        Assert.Equal(0.42f, features.VocalDensity, 3);
        Assert.Equal(VocalType.LeadVocal, features.DetectedVocalType);
        Assert.False(features.VocalsOnlyInIntro);
        // Full-pass sections remain null so VocalActivity.IsMeasured knows full timing hasn't run yet.
        Assert.Null(features.VocalSectionsJson);
        Assert.False(VocalActivity.IsMeasured(features));
    }

    [Fact]
    public void MatchesVocalFilter_FiltersCorrectlyAndExcludesUnscanned()
    {
        var unscanned = new PlaylistTrackViewModel(new PlaylistTrack { VocalQuickScanned = false });
        var vocal = new PlaylistTrackViewModel(new PlaylistTrack
        {
            VocalQuickScanned = true,
            VocalDensity = 0.65,
            DetectedVocalType = VocalType.LeadVocal,
            VocalsOnlyInIntro = false,
        });
        var introChops = new PlaylistTrackViewModel(new PlaylistTrack
        {
            VocalQuickScanned = true,
            VocalDensity = 0.12,
            DetectedVocalType = VocalType.VocalChops,
            VocalsOnlyInIntro = true,
        });
        var inst = new PlaylistTrackViewModel(new PlaylistTrack
        {
            VocalQuickScanned = true,
            VocalDensity = 0.01,
            DetectedVocalType = VocalType.Instrumental,
            VocalsOnlyInIntro = false,
        });

        Assert.False(TrackListViewModel.MatchesVocalFilter(unscanned, "Vocal"));
        Assert.False(TrackListViewModel.MatchesVocalFilter(unscanned, "Instrumental"));
        Assert.True(TrackListViewModel.MatchesVocalFilter(vocal, "Vocal"));
        Assert.False(TrackListViewModel.MatchesVocalFilter(vocal, "SomeVocals"));
        Assert.True(TrackListViewModel.MatchesVocalFilter(introChops, "SomeVocals"));
        Assert.True(TrackListViewModel.MatchesVocalFilter(introChops, "IntroOnly"));
        Assert.True(TrackListViewModel.MatchesVocalFilter(inst, "Instrumental"));
        Assert.Equal("Some vocals · 12% (intro only)", introChops.VocalScanTip);
    }
}
