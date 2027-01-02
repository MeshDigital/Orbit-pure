using System.Linq;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// #861: artist, title and album read from a search result's path. Filenames that say
/// "Artist - Title" are trusted over folders, and version names stay in the title.
/// </summary>
public class SearchResultPathParsingTests
{
    [Theory]
    // Found live: a "dump" folder two levels up became the artist, and the remix name was lost.
    [InlineData(@"@@qtrkt\Shared Tunes\19:08:25 copy\Basstripper - In the City (Old Sport UKG Dub Hooked).wav",
        "Basstripper", "In the City (Old Sport UKG Dub Hooked)")]
    // Shares sorted by genre.
    [InlineData(@"@@u\Music\Electronic\House\Fisher - Losing It (Extended Mix).flac", "Fisher", "Losing It (Extended Mix)")]
    [InlineData(@"@@u\dnb\Liquid\Camo & Krooked - Ember (VIP).flac", "Camo & Krooked", "Ember (VIP)")]
    [InlineData(@"@@u\Sets\Fred again.. - Turn On The Lights again.. (feat. Future).mp3", "Fred again..", "Turn On The Lights again.. (feat. Future)")]
    // Track number in front of "Artist - Title".
    [InlineData(@"@@u\Daft Punk\Discovery\01 Daft Punk - One More Time.flac", "Daft Punk", "One More Time")]
    // Underscores instead of spaces.
    [InlineData(@"@@u\Music Share\Basstripper\01_basstripper_-_in_the_city.flac", "basstripper", "in the city")]
    public void FilenameWithArtistAndTitle_IsTrusted_AndKeepsTheVersion(string path, string artist, string title)
    {
        var parsed = SoulseekAdapter.ParsePathMetadata(path);

        Assert.Equal(artist, parsed.Artist);
        Assert.Equal(title, parsed.Title);
    }

    [Theory]
    [InlineData(@"@@u\dnb\Netsky - Rio [FLAC] (www.groovytunes.org).flac", "Rio")]
    [InlineData(@"@@u\dnb\Netsky - Rio (320).mp3", "Rio")]
    [InlineData(@"@@u\dnb\Netsky - Rio (24bit 44.1kHz) [2009].flac", "Rio")]
    [InlineData(@"@@u\dnb\Netsky - Rio (VIP) [24bit].flac", "Rio (VIP)")]
    // Seen live (#861): a Windows copy suffix and a release-source tag.
    [InlineData(@"@@u\dnb\Basstripper - In the City (Old Sport UKG Dub Hooked)(1).wav", "In the City (Old Sport UKG Dub Hooked)")]
    [InlineData(@"@@u\dnb\Basstripper - In the City [Digital Media].flac", "In the City")]
    public void FormatAndSiteNoise_IsDropped_VersionIsKept(string path, string title)
        => Assert.Equal(title, SoulseekAdapter.ParsePathMetadata(path).Title);

    [Theory]
    // Seen live (#869): "Artist_Album_NN_Title" with spaces inside the fields. The old reading made
    // the whole name the title, and the fallback search then looked for "Netsky_Rio (remix)_01_...".
    [InlineData(@"@@u\Shared\Sub Focus_Solar System + Siren_02_Siren.flac", "Sub Focus", "Siren", "Solar System + Siren")]
    [InlineData(@"@@u\Shared\Netsky_Rio (remix)_01_Rio (remix).flac", "Netsky", "Rio (remix)", "Rio (remix)")]
    public void UnderscoreFields_ArtistAlbumNumberTitle_AreSplit(string path, string artist, string title, string album)
    {
        var parsed = SoulseekAdapter.ParsePathMetadata(path);

        Assert.Equal((artist, title, album), (parsed.Artist, parsed.Title, parsed.Album));
    }

    [Theory]
    // Seen live (#869): scene release names, "NNN-artist-title-group" with underscores for spaces.
    // The old reading took the artist from a folder ("VA - Various artist") and the whole name as
    // the title ("sub focus-solar system (original mix)-tt"), and ranked it as the best match.
    [InlineData(@"@@u\toate\VA - Various artist\VA - Beatport_Culture Shock & Grafix - Top_100\085-sub_focus-solar_system_(original_mix)-tt.flac",
        "sub focus", "solar system (original mix)")]
    [InlineData(@"@@u\scene\Netsky-Rio-WEB-2010\01-netsky-rio_(vip)-sour.mp3", "netsky", "rio (vip)")]
    [InlineData(@"@@u\scene\VA\103-camo_and_krooked-ember-DNBC.flac", "camo and krooked", "ember")]
    public void SceneReleaseNames_AreSplitIntoArtistAndTitle(string path, string artist, string title)
    {
        var parsed = SoulseekAdapter.ParsePathMetadata(path);

        Assert.Equal((artist, title), (parsed.Artist, parsed.Title));
    }

    [Theory]
    // Shapes the scene rule must leave alone: a hyphen inside a field makes the fields ambiguous,
    // and without a track number or group it is not a scene name.
    [InlineData(@"@@u\scene\VA\01-jay-z-99_problems-grp.mp3")]
    [InlineData(@"@@u\scene\VA\sub_focus-solar_system-tt.flac")]
    [InlineData(@"@@u\scene\VA\085-sub_focus-solar_system.flac")]
    [InlineData(@"@@u\Downloads\RAMM142D-001-Wilkinson-Afterglow.wav")]
    public void SceneLookAlikes_AreNotSplit(string path)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(path.Split('\\')[^1]);

        var parsed = SoulseekAdapter.ParsePathMetadata(path);

        Assert.Contains(parsed.Title.Replace(' ', '_'), stem.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArtistAlbumTitle_DropsTheAlbum_WhenTheFolderNamesIt()
    {
        // Seen live (#869): "Mosaik" was read as part of the title.
        var parsed = SoulseekAdapter.ParsePathMetadata(@"@@u\music\Camo and Krooked\Album\(2017) Mosaik\02 - Camo & Krooked - Mosaik - Ember.flac");

        Assert.Equal(("Camo & Krooked", "Ember"), (parsed.Artist, parsed.Title));
    }

    [Theory]
    // Without the folder saying so, a third part is the title's own (a version or a subtitle).
    [InlineData(@"@@u\dnb\Sub Focus - Solar System - Original Mix.flac", "Solar System - Original Mix")]
    // Names that only look like the new patterns stay as they were.
    [InlineData(@"@@u\dnb\Sub Focus\Evolve\03 - Solar System.flac", "Solar System")]
    [InlineData(@"@@u\Music Share\Basstripper\01_basstripper_-_in_the_city.flac", "in the city")]
    public void LookAlikes_AreNotSplit(string path, string title)
        => Assert.Equal(title, SoulseekAdapter.ParsePathMetadata(path).Title);

    [Fact]
    public void ArtistAlbumFolders_WithTrackNumberOnlyFilename_StillReadTheFolders()
    {
        var parsed = SoulseekAdapter.ParsePathMetadata(@"@@u\Sub Focus\Evolve\03 - Solar System.flac");

        Assert.Equal("Sub Focus", parsed.Artist);
        Assert.Equal("Solar System", parsed.Title);
        Assert.Equal("Evolve", parsed.Album);
    }

    [Fact]
    public void DiscAndTrackNumber_IsNotAnArtist()
    {
        // Seen live (#861): "0101 - In the City" put "0101" in the artist column.
        var parsed = SoulseekAdapter.ParsePathMetadata(@"@@u\Basstripper\In The City EP\0101 - In the City.flac");

        Assert.Equal("Basstripper", parsed.Artist);
        Assert.Equal("In the City", parsed.Title);
    }

    [Fact]
    public void GenericFolder_IsNotAnArtist()
    {
        var parsed = SoulseekAdapter.ParsePathMetadata(@"@@u\Downloads\new\in the city.flac");

        Assert.Equal("Unknown Artist", parsed.Artist);
        Assert.Equal("in the city", parsed.Title);
    }

    [Theory]
    // Seen live (#869): a share root ("@@jjfqp") is the peer's share name, never an artist or album.
    [InlineData(@"@@jjfqp\Downloads\in the city.flac")]
    [InlineData(@"@@jjfqp\in the city.flac")]
    [InlineData(@"@@jjfqp\Basstripper\in the city.flac")]
    public void ShareRoot_IsNeitherArtistNorAlbum(string path)
    {
        var parsed = SoulseekAdapter.ParsePathMetadata(path);

        Assert.DoesNotContain("@@", parsed.Artist);
        Assert.DoesNotContain("@@", parsed.Album);
        Assert.Equal("in the city", parsed.Title);
    }

    // Stands in for a busy computer: names this long take longer than the 100 ms match timeout the
    // patterns used to have. The throw lost every file of that peer's reply, and a whole browse.
    [Fact]
    public void SlowMatching_InTheFilename_NeverThrows()
    {
        var longText = string.Concat(Enumerable.Repeat("a (b ", 1_000_000));

        var parsed = SoulseekAdapter.ParsePathMetadata(@"@@u\dnb\Netsky - Rio " + longText + "[FLAC].flac");

        Assert.Equal("Netsky", parsed.Artist);
        Assert.Equal("Rio " + longText.Trim(), parsed.Title);
    }

    [Fact]
    public void SlowMatching_InAFolder_NeverThrows()
    {
        var folder = "Rio " + new string('[', 1_000_000);

        var parsed = SoulseekAdapter.ParsePathMetadata(@"@@u\Netsky\" + folder + @"\01 Rio.flac");

        Assert.Equal(("Netsky", "Rio", folder), (parsed.Artist, parsed.Title, parsed.Album));
    }
}
