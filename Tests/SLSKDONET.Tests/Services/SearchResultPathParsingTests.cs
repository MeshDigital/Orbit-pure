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
}
