using System;
using System.Linq;
using System.Threading.Tasks;
using SLSKDONET.Data;
using SLSKDONET.Services.Library;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Home's shelf: which tracks it picks, and cards that fill the row.</summary>
[Collection(NonParallelCollection.Name)]
public class DiscoverPicksTests
{
    [Fact]
    public async Task Liked_AreNewestFirst_AndOnlyTracksOnDisk_AndSurpriseSkipsMissingFilesToo()
    {
        using var scope = new FreshDatabaseScope();
        using (var db = new AppDbContext())
        {
            db.Database.EnsureCreated();
            void Add(string hash, bool liked, int daysAgo, string path = "x.mp3") => db.LibraryEntries.Add(new LibraryEntryEntity
            { UniqueHash = hash, Artist = "A", Title = hash, FilePath = path, IsLiked = liked, AddedAt = new DateTime(2026, 12, 20).AddDays(-daysAgo) });
            Add("old", true, 9);
            Add("new", true, 1);
            Add("gone", true, 0, "");
            Add("plain", false, 0);
            db.SaveChanges();
        }
        Assert.Equal(new[] { "new", "old" }, await DiscoverPicks.LikedAsync(10));
        Assert.Equal(new[] { "new" }, await DiscoverPicks.LikedAsync(1));
        Assert.Equal(new[] { "new", "old", "plain" }, (await DiscoverPicks.SurpriseAsync(10)).Order());
        Assert.Equal(2, (await DiscoverPicks.SurpriseAsync(2)).Count);
    }

    [Theory]
    [InlineData(800, 16)]
    [InlineData(800, 3)]
    [InlineData(300, 1)]
    [InlineData(100, 5)]
    public void ShelfCards_FillTheRowExactly(double viewport, int items)
    {
        var width = ShelfPanel.ItemWidth(viewport, items, 160, 12);
        var visible = (viewport + 12) / (width + 12);
        Assert.Equal(Math.Round(visible), visible, 6);
        Assert.True(visible >= 1 && visible <= items);
    }
}
