using System.Collections.Generic;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// "Locate file…" (moved from the retired Workstation to the Library, 2026-11-28): the row asks the
/// Library to re-point the track, never starts playback, and is offered as the repair for a missing file.
/// </summary>
public class PlaylistTrackWorkspaceHandoffTests
{
    [Fact]
    public void LocateFile_AsksTheLibraryToRelink_WithoutPlayingTheTrack()
    {
        using var bus = new EventBusService();
        var requests = new List<LocateTrackFileRequestEvent>();
        var playbackRequests = new List<PlayTrackRequestEvent>();
        using var requestSubscription = bus.GetEvent<LocateTrackFileRequestEvent>().Subscribe(requests.Add);
        using var playbackSubscription = bus.GetEvent<PlayTrackRequestEvent>().Subscribe(playbackRequests.Add);
        using var track = CreateTrack(bus);

        Assert.True(track.LocateFileCommand.CanExecute(null));
        track.LocateFileCommand.Execute(null);

        Assert.Same(track.Model, Assert.Single(requests).Track);
        Assert.Empty(playbackRequests);
    }

    [Fact]
    public void AMissingFile_IsRepairedWithLocateFile()
    {
        using var bus = new EventBusService();
        using var track = CreateTrack(bus);
        track.Model.ResolvedFilePath = string.Empty;

        Assert.True(track.NeedsFileRepair);
        Assert.Same(track.LocateFileCommand, track.PreparationRepairCommand);
        Assert.True(track.LocateFileCommand.CanExecute(null));
    }

    private static PlaylistTrackViewModel CreateTrack(IEventBus bus) => new(new PlaylistTrack
    {
        PlaylistId = System.Guid.NewGuid(),
        TrackUniqueHash = "workspace-handoff-hash",
        Artist = "Artist",
        Title = "Track",
        Status = TrackStatus.Downloaded,
        AvailabilityState = TrackAvailabilityState.LocalUnanalyzed,
        ResolvedFilePath = @"C:\Music\track.flac",
    }, bus);
}
