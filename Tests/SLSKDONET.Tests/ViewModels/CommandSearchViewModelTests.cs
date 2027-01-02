using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels.Shell;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class CommandSearchViewModelTests
{
    private readonly List<string> _ran = new();
    private readonly Mock<ILibraryService> _library = new();
    private bool _labs;

    private CommandSearchViewModel Build() => new(new AppCommand[]
        {
            new("Settings", "preferences", new RelayCommand(() => _ran.Add("settings"))),
            new("Sets", "labs", new RelayCommand(() => _ran.Add("sets")), () => _labs),
            new("Theater mode", "zen settle", new RelayCommand(() => _ran.Add("theater"))),
        }, _library.Object, t => _ran.Add("library:" + t), t => _ran.Add("soulseek:" + t), NullLogger.Instance);

    private void LibraryReturns(Func<Task<List<PlaylistTrack>>> result) => _library.Setup(l => l.GetPagedPlaylistTracksAsync(
            Guid.Empty, 0, It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<string?>(),
            It.IsAny<TrackSortColumn>(), It.IsAny<bool>(), It.IsAny<string?>()))
        .Returns(result);

    [Fact]
    public void Commands_BestMatchFirst_ThenLibrary_ThenSoulseek_AndHiddenOnesStayOut()
    {
        LibraryReturns(() => Task.FromResult(new List<PlaylistTrack>()));
        using var search = Build();
        search.Open();
        Assert.Equal(new[] { "Settings", "Theater mode" }, search.Items.Select(i => i.Title));

        search.Query = "set";
        Assert.Equal(new[] { "Settings", "Theater mode", "Search the library for “set”", "Search Soulseek for “set”" }, search.Items.Select(i => i.Title));
        _labs = true;
        search.Query = "sets";
        Assert.Equal("Sets", search.Items[0].Title);

        search.Query = "set";
        search.Move(-1); // round the top to the last line
        search.RunSelected();
        Assert.Equal(new[] { "soulseek:set" }, _ran);
        Assert.False(search.IsOpen);
    }

    [Fact]
    public async Task Tracks_AreAddedAtTheEnd_SoTheChosenLineStays()
    {
        LibraryReturns(() => Task.FromResult(new List<PlaylistTrack> { new() { Artist = "Calibre", Title = "Even If" } }));
        using var search = Build();
        search.Open();
        search.Query = "even";
        search.Move(1);
        var chosen = search.Items[search.SelectedIndex];
        await search.TracksTask;

        Assert.Same(chosen, search.Items[search.SelectedIndex]);
        Assert.Equal("Even If", search.Items[^1].Title);
        search.RunCommand.Execute(search.Items[^1]);
        Assert.Equal(new[] { "library:Calibre Even If" }, _ran);
    }

    [Fact]
    public async Task AFailedLookup_IsShown_AndAnOldOneNeverAddsToTheNewList()
    {
        LibraryReturns(() => throw new InvalidOperationException("db"));
        using var search = Build();
        search.Open();
        search.Query = "even";
        var old = search.TracksTask;
        search.Query = "evens";
        await old;
        await search.TracksTask;
        Assert.Single(search.Items, i => i.Title == "The library could not be searched");
    }
}
