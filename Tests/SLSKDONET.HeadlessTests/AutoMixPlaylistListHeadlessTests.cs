using System;
using System.Diagnostics;
using System.Linq;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// #865, found in the live test drive: a playlist made in the Library after Auto-Mix had loaded
/// never showed in the Auto-Mix picker ("No playlists found yet") until a manual refresh.
/// </summary>
public sealed class AutoMixPlaylistListHeadlessTests
{
    [Fact]
    public void APlaylistMadeElsewhere_ShowsInAutoMix_AndLeavesWhenDeleted()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("FlowBuilder");
            s.PumpUi(10);
            var flowPage = Assert.IsType<FlowBuilderPage>(s.MainVm.CurrentPage);
            var flowVm = Assert.IsType<FlowBuilderViewModel>(
                flowPage.GetVisualDescendants().OfType<FlowBuilderView>().First().DataContext);
            WaitUntil(s, () => !flowVm.IsLoading);

            var library = s.Provider.GetRequiredService<ILibraryService>();
            var title = "Made in Library " + Guid.NewGuid().ToString("N")[..6];
            var created = library.CreateEmptyPlaylistAsync(title);
            s.WaitFor(created);
            var id = created.Result.Id;

            WaitUntil(s, () => flowVm.Playlists.Any(p => p.Id == id));
            Assert.Equal(id, flowVm.Playlists[0].Id); // newest first, like a full reload
            Assert.NotEqual("No playlists found yet.", flowVm.StatusText);

            flowVm.PickedPlaylist = flowVm.Playlists[0];
            WaitUntil(s, () => flowVm.SelectedPlaylist?.Id == id && !flowVm.IsLoading);

            s.WaitFor(library.DeletePlaylistJobAsync(id));
            WaitUntil(s, () => flowVm.Playlists.All(p => p.Id != id));
            Assert.Null(flowVm.SelectedPlaylist);
            Assert.Contains("was deleted", flowVm.StatusText);
        });
    }

    /// <summary>The page used to open with the remembered playlist's name and "Choose a playlist":
    /// its tracks were never loaded.</summary>
    [Fact]
    public void OpeningThePage_LoadsTheRememberedPlaylist()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var library = s.Provider.GetRequiredService<ILibraryService>();
            var flowVm = s.Provider.GetRequiredService<FlowBuilderViewModel>();
            WaitUntil(s, () => !flowVm.IsLoading);
            var created = library.CreateEmptyPlaylistAsync("Remembered " + Guid.NewGuid().ToString("N")[..6]);
            s.WaitFor(created);
            var id = created.Result.Id;
            WaitUntil(s, () => flowVm.Playlists.Any(p => p.Id == id));
            flowVm.SelectedPlaylist = flowVm.Playlists.First(p => p.Id == id); // remembered, not loaded
            Assert.DoesNotContain("This playlist is empty", flowVm.StatusText ?? "");

            s.Navigation.NavigateTo("FlowBuilder");

            WaitUntil(s, () => !flowVm.IsLoading && (flowVm.StatusText ?? "").StartsWith("This playlist is empty"));
            s.WaitFor(library.DeletePlaylistJobAsync(id));
            WaitUntil(s, () => flowVm.Playlists.All(p => p.Id != id));
        });
    }

    private static void WaitUntil(HeadlessSession s, Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException("Condition not met within 10 s.");
            s.PumpUi(5);
            System.Threading.Thread.Sleep(10);
        }
    }
}
