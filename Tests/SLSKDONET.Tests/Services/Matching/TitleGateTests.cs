using System.Collections.Generic;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Matching;
using Xunit;

namespace SLSKDONET.Tests.Services.Matching;

/// <summary>File names as people share them: the same song written differently must pass, another
/// song by the same artist must not.</summary>
public class TitleGateTests
{
    [Theory]
    [InlineData("Point Em Up", "0101 Point 'Em Up.flac")]
    [InlineData("Hot Right Now - Camo & Krooked Remix", "DJ Fresh - Nextlevelism - 17 - Hot Right Now Camo and Krooked remix.flac")]
    [InlineData("Mr. Happy (Subsonic Edit)", "06 - Dj Hazard, D Minds - Mr Happy.flac")]
    [InlineData("Going Up (feat. Ayah Marar)", "01 - Going Up.flac")]
    [InlineData("Bring Me To Life (Audio Remix)", "01-tiesto_and_fors-bring_me_to_life__original_mix-l4l.flac")]
    [InlineData("Adventure Through Space VIP", "0115 Adventure Through Space.flac")]
    [InlineData("Bang That", "01Bang That.flac")]
    [InlineData("Phase - Bassrush 4.0", "08 Madface - Phase.flac")]
    [InlineData("Crack House EP - 01 - Blunt Edge", "DJ Zinc - Crack House EP - 01 - Blunt Edge.flac")]
    [InlineData("Overload", "Zardonic - Over Load.flac")]
    [InlineData("Yes & No", "Artist - Yes and No.flac")]
    public void SameSong_WrittenDifferently_Passes(string title, string file) =>
        Assert.True(TitleGate.NamesTheSong(title, "music\\Some Folder\\" + file));

    [Theory]
    [InlineData("Let the Light In - 2020", "Ekko & Sidetrack - Let the Light In + Melt - 02 - Melt.flac")]
    [InlineData("U WANT IT - Original Mix", "03 - Akov - Blind (Moon Mix) (Original Mix).flac")]
    [InlineData("L+E", "05 Voicians - Riddle.flac")]
    [InlineData("Untitled Pattern 47", "Bop - 04 - Untitled Pattern 48.flac")]
    [InlineData("Strike One - Part I", "Bluescreens - Strike One, Part II.flac")]
    [InlineData("Strike One (Part 1)", "Bluescreens - Strike One (Part 2).flac")]
    [InlineData("Headroom - Audio VIP", "01. Cause4Concern - Peepshow (Audio Remix).flac")]
    [InlineData("Good Time", "17 - Ripple - You Were Right On Time.flac")]
    public void AnotherSong_IsRejected(string title, string file) =>
        Assert.False(TitleGate.NamesTheSong(title, "music\\Some Folder\\" + file));

    /// <summary>Artist (30) + length (40) reached the 70 that lets a file download by itself, and the
    /// EP's folder name even counted as a title match.</summary>
    [Theory]
    [InlineData("Artist - Strafe.flac", "Other EP")]
    [InlineData("02 - Artist - Strafe.flac", "Artist - Shinigami EP")]
    public void Matcher_NeverAcceptsAnotherSongByTheSameArtist(string file, string folder)
    {
        var matcher = new SearchResultMatcher(NullLogger<SearchResultMatcher>.Instance, new AppConfig { SearchLengthToleranceSeconds = 3 });
        var model = new PlaylistTrack { Artist = "Artist", Title = "Shinigami", CanonicalDuration = 200000 };
        Track File(string name) => new() { Artist = "Artist", Title = "", Length = 200, Bitrate = 1000, Format = "flac", Filename = name, PathSegments = new List<string> { folder } };

        Assert.True(matcher.CalculateMatchResult(model, File(file)).Score < 70);
        Assert.Null(matcher.FindBestMatch(model, new[] { File(file) }));
        Assert.True(matcher.CalculateMatchResult(model, File("01 - Artist - Shinigami.flac")).Score >= 70);
    }
}
