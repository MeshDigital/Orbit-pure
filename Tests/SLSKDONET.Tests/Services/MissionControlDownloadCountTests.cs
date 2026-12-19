using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// Home's Live operations line says "N downloading". A live run showed "1 downloading" after
/// the only download had completed, because every track in the download list was counted.
/// </summary>
public class MissionControlDownloadCountTests
{
    private static DownloadContext Ctx(PlaylistTrackState state, string hash)
        => new(new PlaylistTrack { TrackUniqueHash = hash }) { State = state };

    [Fact]
    public void OnlyTracksTransferringNow_CountAsDownloading()
    {
        var downloads = new[]
        {
            Ctx(PlaylistTrackState.Completed, "a"),
            Ctx(PlaylistTrackState.Failed, "b"),
            Ctx(PlaylistTrackState.Pending, "c"),
            Ctx(PlaylistTrackState.Downloading, "d"),
            Ctx(PlaylistTrackState.Cancelled, "e"),
        };

        Assert.Equal(1, MissionControlService.CountDownloading(downloads));
        Assert.Equal(0, MissionControlService.CountDownloading(new[] { Ctx(PlaylistTrackState.Completed, "a") }));
    }
}
