using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.Library;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// The Analysis page read a track's cues from the legacy CuePointsJson only, which the cue pipeline
/// no longer fills. Every analysed track then read "cues missing", the whole library (4,622 tracks)
/// landed in the incomplete-analysis list, and opening the page froze the app for ~20 s.
/// Runs against the isolated test database (TestDatabaseSetup).
/// </summary>
public class AnalysisPageCueCountTests
{
    private static LibraryEntry AnalysedEntry(string hash) => new()
    {
        UniqueHash = hash,
        Artist = "Artist",
        Title = "Title",
        BPM = 174,
        MusicalKey = "A minor",
        IsEnriched = true,
        LowData = new byte[] { 1, 2, 3 },
        CuePointsJson = null,
    };

    [Fact]
    public void ATrackWithCuesInTheCueTable_IsComplete()
    {
        var track = AnalysisPageViewModel.MapLibraryEntryToTrack(AnalysedEntry("a"), storedCueCount: 6);

        Assert.False(track.HasIncompleteAnalysis, track.IncompleteAnalysisSummary);
        Assert.Equal(6, track.CueCount);
    }

    [Fact]
    public void ATrackWithNoCuesAnywhere_StillReadsCuesMissing()
    {
        var track = AnalysisPageViewModel.MapLibraryEntryToTrack(AnalysedEntry("b"), storedCueCount: 0);

        Assert.True(track.HasIncompleteAnalysis);
        Assert.Contains("cues missing", track.IncompleteAnalysisSummary);
    }

    [Fact]
    public async Task StoredCueCounts_CountsTheCueTablePerTrack()
    {
        var withThree = Guid.NewGuid().ToString("N");
        var withOne = Guid.NewGuid().ToString("N");
        await using (var db = new AppDbContext())
        {
            for (int i = 0; i < 3; i++)
                db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = withThree, TimestampInSeconds = 10 + i, Type = CuePointType.Drop, Label = $"c{i}" });
            db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = withOne, TimestampInSeconds = 5, Type = CuePointType.Intro, Label = "intro" });
            await db.SaveChangesAsync();
        }

        try
        {
            var all = await StoredCueCounts.ForAllTracksAsync();
            Assert.Equal(3, all[withThree]);
            Assert.Equal(1, all[withOne.ToUpperInvariant()]); // keyed case-insensitively, like track hashes elsewhere
            Assert.False(all.ContainsKey(Guid.NewGuid().ToString("N")));

            Assert.Equal(3, await StoredCueCounts.ForTrackAsync(withThree));
            Assert.Equal(0, await StoredCueCounts.ForTrackAsync(Guid.NewGuid().ToString("N")));
        }
        finally
        {
            await using var db = new AppDbContext();
            db.CuePoints.RemoveRange(db.CuePoints.Where(c => c.TrackUniqueHash == withThree || c.TrackUniqueHash == withOne));
            await db.SaveChangesAsync();
        }
    }
}
