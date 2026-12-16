using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Regression tests for #789 (SW04):
/// "Add to playlist" must keep the user on the current page, show a toast with an Open action,
/// defer Search's "Added" badge until saved, and surface save errors without marking added.
/// </summary>
public sealed class AddToPlaylistStayOnPageTests
{
    [Fact]
    public async Task AddToProject_StaysOnCurrentPage_AndShowsOpenPlaylistToast()
    {
        using var bus = new EventBusService();
        var nav = new Mock<INavigationService>();
        var dialog = new Mock<IDialogService>();
        var library = new Mock<ILibraryService>();

        var playlistId = Guid.NewGuid();
        var playlist = new PlaylistJob { Id = playlistId, SourceTitle = "Friday DnB" };
        library.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(new List<PlaylistJob> { playlist });
        dialog.Setup(d => d.ShowProjectPickerAsync(It.IsAny<IEnumerable<PlaylistJob>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
              .ReturnsAsync(playlist);
        library.Setup(l => l.AddTracksToProjectAsync(It.IsAny<IEnumerable<PlaylistTrack>>(), playlistId))
              .Returns(Task.CompletedTask);

        var openPlaylistEvents = new List<OpenPlaylistInLibraryEvent>();
        using var openSub = bus.GetEvent<OpenPlaylistInLibraryEvent>().Subscribe(openPlaylistEvents.Add);

        var mainVm = CreateUninitializedMainVm(bus, nav.Object, dialog.Object, library.Object);
        bool onSavedCalled = false;
        var tracks = new[]
        {
            new PlaylistTrack { Title = "Track 1", Artist = "Artist 1" },
            new PlaylistTrack { Title = "Track 2", Artist = "Artist 2" },
            new PlaylistTrack { Title = "Track 3", Artist = "Artist 3" },
        };

        await mainVm.OnAddToProjectRequested(tracks, () => onSavedCalled = true);

        Assert.True(onSavedCalled);
        nav.Verify(n => n.NavigateTo(It.IsAny<string>()), Times.Never);
        nav.Verify(n => n.NavigateTo(It.IsAny<PageType>()), Times.Never);
        Assert.DoesNotContain("Flow", mainVm.StatusText, StringComparison.OrdinalIgnoreCase);

        var toast = Assert.Single(mainVm.Toasts);
        Assert.Equal(NotificationType.Success, toast.Type);
        Assert.Equal("Added 3 tracks to Friday DnB", toast.Message);
        Assert.Equal(playlistId, toast.OpenPlaylistId);
        Assert.True(toast.IsClickable);
        Assert.Equal("Open →", toast.ClickHint);

        mainVm.OpenToast(toast);
        var openEvt = Assert.Single(openPlaylistEvents);
        Assert.Equal(playlistId, openEvt.PlaylistId);
    }

    [Fact]
    public async Task AddToProject_WhenPickerCancelled_DoesNotSaveOrMarkAdded()
    {
        using var bus = new EventBusService();
        var nav = new Mock<INavigationService>();
        var dialog = new Mock<IDialogService>();
        var library = new Mock<ILibraryService>();

        var playlist = new PlaylistJob { Id = Guid.NewGuid(), SourceTitle = "Friday DnB" };
        library.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(new List<PlaylistJob> { playlist });
        dialog.Setup(d => d.ShowProjectPickerAsync(It.IsAny<IEnumerable<PlaylistJob>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
              .ReturnsAsync((PlaylistJob?)null);

        var mainVm = CreateUninitializedMainVm(bus, nav.Object, dialog.Object, library.Object);
        bool onSavedCalled = false;
        var tracks = new[] { new PlaylistTrack { Title = "Track 1", Artist = "Artist 1" } };

        await mainVm.OnAddToProjectRequested(tracks, () => onSavedCalled = true);

        Assert.False(onSavedCalled);
        library.Verify(l => l.AddTracksToProjectAsync(It.IsAny<IEnumerable<PlaylistTrack>>(), It.IsAny<Guid>()), Times.Never);
        nav.Verify(n => n.NavigateTo(It.IsAny<string>()), Times.Never);
        Assert.Empty(mainVm.Toasts);
    }

    [Fact]
    public async Task AddToProject_WhenSaveFails_ShowsErrorToast_AndDoesNotMarkAdded()
    {
        using var bus = new EventBusService();
        var nav = new Mock<INavigationService>();
        var dialog = new Mock<IDialogService>();
        var library = new Mock<ILibraryService>();

        var playlistId = Guid.NewGuid();
        var playlist = new PlaylistJob { Id = playlistId, SourceTitle = "Friday DnB" };
        library.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(new List<PlaylistJob> { playlist });
        dialog.Setup(d => d.ShowProjectPickerAsync(It.IsAny<IEnumerable<PlaylistJob>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
              .ReturnsAsync(playlist);
        library.Setup(l => l.AddTracksToProjectAsync(It.IsAny<IEnumerable<PlaylistTrack>>(), playlistId))
              .ThrowsAsync(new IOException("db locked"));

        var mainVm = CreateUninitializedMainVm(bus, nav.Object, dialog.Object, library.Object);
        bool onSavedCalled = false;
        var tracks = new[] { new PlaylistTrack { Title = "Track 1", Artist = "Artist 1" } };

        await mainVm.OnAddToProjectRequested(tracks, () => onSavedCalled = true);

        Assert.False(onSavedCalled);
        nav.Verify(n => n.NavigateTo(It.IsAny<string>()), Times.Never);
        var toast = Assert.Single(mainVm.Toasts);
        Assert.Equal(NotificationType.Error, toast.Type);
        Assert.Contains("db locked", toast.Message);
    }

    private static MainViewModel CreateUninitializedMainVm(
        IEventBus bus,
        INavigationService nav,
        IDialogService dialog,
        ILibraryService library)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        SetField(vm, "_eventBus", bus);
        SetField(vm, "_navigationService", nav);
        SetField(vm, "_dialogService", dialog);
        SetField(vm, "_libraryService", library);
        SetField(vm, "_logger", NullLogger<MainViewModel>.Instance);
        SetField(vm, $"<{nameof(MainViewModel.Toasts)}>k__BackingField", new ObservableCollection<ToastNotificationViewModel>());
        return vm;
    }

    private static void SetField(object instance, string name, object value)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field not found: {name}");
        field.SetValue(instance, value);
    }
}
