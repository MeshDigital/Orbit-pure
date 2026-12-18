using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Downloads;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// Headless Avalonia regression test for #842 (SW29):
/// Clicking Download on a chosen Search result must enqueue that exact peer, filename, and size
/// into DownloadManager and display "Waiting for &lt;user&gt;" (never "No offers yet") on the
/// Download Center page.
/// </summary>
[Collection("HeadlessMainWindow")]
public sealed class SearchChosenResultDownloadHeadlessTests
{
    [Fact]
    public void ClickingDownloadOnChosenSearchResult_QueuesExactPeerAndShowsWaitingOnDownloadsPage()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var config = s.Provider.GetRequiredService<AppConfig>();
            var downloadManager = s.Provider.GetRequiredService<DownloadManager>();
            var searchVm = s.Provider.GetRequiredService<SearchViewModel>();
            var downloadCenterVm = s.Provider.GetRequiredService<DownloadCenterViewModel>();

            var previousFormats = config.PreferredFormats?.ToList() ?? new List<string>();
            var previousMinBitrate = config.PreferredMinBitrate;
            DownloadContext? queuedCtx = null;

            try
            {
                config.PreferredFormats = new List<string> { "flac", "mp3" };
                config.PreferredMinBitrate = 128;

                s.Navigation.NavigateTo("Search");
                s.PumpUi(15);

                var searchPage = Assert.IsType<SearchPage>(s.MainVm.CurrentPage);
                Assert.Same(searchVm, searchPage.DataContext);

                var chosenTrack = new Track
                {
                    Artist = "Shynee",
                    Title = "Basstripper - In The City",
                    Album = "City EP",
                    Username = "peer_chosen_842",
                    Filename = @"@@music\Basstripper - In The City.flac",
                    Size = 35_987_654,
                    Bitrate = 965,
                    Format = "flac",
                    Length = 240,
                    HasFreeUploadSlot = true,
                    QueueLength = 0,
                };

                searchVm.ShowFilteredOutResults = true;
                searchVm.AddSearchResultForTest(chosenTrack);
                WaitUntil(s, () => searchVm.SearchResultsView.Any(r => r.RawResult.Model.Username == "peer_chosen_842"));
                s.PumpUi(10);

                var rowVm = Assert.Single(searchVm.SearchResultsView, r => r.RawResult.Model.Username == "peer_chosen_842");
                searchVm.SelectedResults.Clear();
                searchVm.SelectedResults.Add(rowVm);
                s.PumpUi(10);

                s.Window.UpdateLayout();
                s.PumpUi(5);

                var downloadButton = searchPage.GetVisualDescendants()
                    .OfType<Button>()
                    .FirstOrDefault(b => string.Equals(ToolTip.GetTip(b)?.ToString(), "Queue the selected files (Enter)", StringComparison.Ordinal)
                                         && b.IsEffectivelyVisible)
                    ?? throw new InvalidOperationException("Visible Search Download button not found.");

                s.ClickControl(downloadButton);

                WaitUntil(s, () => downloadManager.ActiveDownloads
                    .Any(c => c.OverrideCandidate?.Username == "peer_chosen_842"));

                queuedCtx = downloadManager.ActiveDownloads
                    .First(c => c.OverrideCandidate?.Username == "peer_chosen_842");

                Assert.NotNull(queuedCtx.OverrideCandidate);
                Assert.Equal("peer_chosen_842", queuedCtx.OverrideCandidate!.Username);
                Assert.Equal(@"@@music\Basstripper - In The City.flac", queuedCtx.OverrideCandidate.Filename);
                Assert.Equal(35_987_654L, queuedCtx.OverrideCandidate.Size);

                s.Navigation.NavigateTo("Projects");
                WaitUntil(s, () => s.MainVm.CurrentPage is DownloadsPage
                                   && downloadCenterVm.HubRows.Any(r => r.Track.GlobalId == queuedCtx.GlobalId));
                s.PumpUi(15);

                var downloadsPage = Assert.IsType<DownloadsPage>(s.MainVm.CurrentPage);
                var row = Assert.Single(downloadCenterVm.HubRows, r => r.Track.GlobalId == queuedCtx.GlobalId);
                Assert.Equal("Waiting for peer_chosen_842", row.Activity);
                Assert.DoesNotContain("No offers yet", row.Activity, StringComparison.OrdinalIgnoreCase);

                var visibleTexts = downloadsPage.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
                    .Select(t => t.Text!)
                    .ToList();
                Assert.Contains("Waiting for peer_chosen_842", visibleTexts);
            }
            finally
            {
                config.PreferredFormats = previousFormats;
                config.PreferredMinBitrate = previousMinBitrate;
                if (queuedCtx != null)
                {
                    s.WaitFor(downloadManager.DeleteTrackFromDiskAndHistoryAsync(queuedCtx.GlobalId));
                }
                s.WaitFor(downloadManager.StopAsync());
                searchVm.ResetState();
                s.Reset();
            }
        });
    }

    private static void WaitUntil(HeadlessSession s, Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && !condition())
        {
            s.PumpUi(5);
            Thread.Sleep(15);
        }
        s.PumpUi(5);
    }
}
