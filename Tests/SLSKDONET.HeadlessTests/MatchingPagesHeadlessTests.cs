using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Round 3 of the design work: pages that match, and the two workspaces without cut-off parts.</summary>
[Collection("HeadlessMainWindow")]
public sealed class MatchingPagesHeadlessTests
{
    [Fact]
    public void Settings_ThePortArrows_AreSaved_WhenYouMoveOn() => InWindow(1440, 900, s =>
    {
        s.Navigation.NavigateTo("Settings");
        s.PumpUi(10);
        var page = s.Window.GetVisualDescendants().OfType<SettingsPage>().Single(p => p.IsEffectivelyVisible);
        page.FindControl<TabControl>("Tabs")!.SelectedIndex = 0;
        s.PumpUi(5);
        var settings = (SettingsViewModel)page.DataContext!;
        var port = settings.SoulseekListenPort;
        try
        {
            var box = page.GetVisualDescendants().OfType<NumericUpDown>().Single(n => n.IsEffectivelyVisible && n.Value == port);
            var up = box.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>().Single(b => b.Name == "PART_IncreaseButton");
            Click(up);
            Assert.Equal(port + 1, box.Value);
            Click(page.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible && t.FindAncestorOfType<NumericUpDown>() is null));
            Assert.Equal(port + 1, settings.SoulseekListenPort);
        }
        finally
        {
            settings.SoulseekListenPort = port;
        }

        void Click(Control control)
        {
            var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), s.Window)!.Value;
            s.Window.MouseDown(at, Avalonia.Input.MouseButton.Left);
            s.Window.MouseUp(at, Avalonia.Input.MouseButton.Left);
            s.PumpUi(5);
        }
    });

    [Fact]
    public void Settings_EveryCategoryHasTheSameWidth_AndTheSearchCoversThemAll() => InWindow(1440, 900, s =>
    {
        s.Navigation.NavigateTo("Settings");
        s.PumpUi(10);
        var page = s.Window.GetVisualDescendants().OfType<SettingsPage>().Single(p => p.IsEffectivelyVisible);
        var tabs = page.FindControl<TabControl>("Tabs")!;
        var items = tabs.Items.OfType<TabItem>().ToList();
        var settings = (SettingsViewModel)page.DataContext!;
        try
        {
            foreach (var tab in items)
            {
                tabs.SelectedItem = tab;
                s.PumpUi(5);
                Assert.Equal(784, page.GetVisualDescendants().OfType<FormColumn>().Single(c => c.IsEffectivelyVisible).Bounds.Width);
            }

            tabs.SelectedIndex = 0;
            Search("reduce motion");
            Assert.Equal(new object?[] { "Appearance" }, Shown());
            Assert.Equal("Appearance", ((TabItem)tabs.SelectedItem!).Header);

            Search("rekordbox"); // the open category has nothing on it; a hidden inner section doesn't count
            Assert.DoesNotContain("Appearance", Shown());

            Search("no such setting");
            Assert.False(tabs.IsVisible);
            Assert.True(page.FindControl<Control>("NothingFound")!.IsVisible);

            Search("");
            Assert.Equal(items.Count, Shown().Length);
            Assert.True(tabs.IsVisible);
        }
        finally { Search(""); tabs.SelectedIndex = 0; }

        object?[] Shown() => items.Where(t => t.IsVisible).Select(t => t.Header).ToArray();
        void Search(string text) { settings.SettingsSearchText = text; s.PumpUi(10); }
    });

    [Fact]
    public void AutoMix_BothWaveformsFitOnALaptop() => InWindow(1440, 900, s =>
    {
        s.Navigation.NavigateTo("FlowBuilder");
        s.PumpUi(10);
        var view = s.Window.GetVisualDescendants().OfType<FlowBuilderView>().First(v => v.IsEffectivelyVisible);
        var vm = (FlowBuilderViewModel)view.DataContext!;
        var (open, editing) = (vm.IsTransitionEditorOpen, vm.MixTransitionVm.IsCueEditMode);
        var cards = new[] { "A", "B" }.Select(t => new FlowTrackCardViewModel(new PlaylistTrack { Title = t, Artist = "x", BPM = 174 }, () => { }, () => { }, () => { })).ToList();
        try
        {
            foreach (var card in cards) vm.Tracks.Add(card);
            vm.IsTransitionEditorOpen = true;
            vm.MixTransitionVm.IsCueEditMode = false; // editing cues adds a row of tools per deck
            s.PumpUi(10);
            var panel = view.GetVisualDescendants().OfType<FlowTransitionEditorPanel>().First();
            var decks = panel.FindControl<TransitionDesigner>("Designer")!.FindControl<ScrollViewer>("Decks")!;
            var waveforms = decks.GetVisualDescendants().OfType<WaveformControl>().Where(w => w.IsEffectivelyVisible).ToList();
            Assert.Equal(2, waveforms.Count);
            foreach (var w in waveforms)
            {
                var bottom = w.TranslatePoint(new Point(0, w.Bounds.Height), decks)!.Value.Y;
                Assert.True(bottom <= decks.Bounds.Height, $"waveform ends at {bottom}, the area at {decks.Bounds.Height}");
            }
        }
        finally
        {
            (vm.IsTransitionEditorOpen, vm.MixTransitionVm.IsCueEditMode) = (open, editing);
            foreach (var card in cards) vm.Tracks.Remove(card);
        }
    });

    [Fact]
    public void DraggingALibraryRowOntoThePlayer_QueuesIt() => InWindow(1440, 900, s =>
    {
        var player = s.MainVm.PlayerViewModel;
        var service = s.Provider.GetRequiredService<ILibraryService>();
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        var created = service.CreateEmptyPlaylistAsync("Drag " + Guid.NewGuid().ToString("N")[..6]);
        s.WaitFor(created);
        var id = created.Result.Id;
        try
        {
            s.WaitFor(service.SavePlaylistTracksAsync(new[]
            {
                new PlaylistTrack { Id = Guid.NewGuid(), PlaylistId = id, TrackNumber = 1, TrackUniqueHash = "drag-me", Artist = "x", Title = "dropped", Status = TrackStatus.Downloaded, ResolvedFilePath = "/none/drag.flac" },
            }.ToList()));
            s.Navigation.NavigateTo("Library");
            Until(s, () => library.Projects.AllProjects.Any(p => p.Id == id));
            library.Projects.SelectedProject = library.Projects.AllProjects.First(p => p.Id == id);
            Border? row = null;
            Until(s, () => (row = s.Window.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.IsEffectivelyVisible
                && b.Classes.Contains("track-row") && b.DataContext is PlaylistTrackViewModel { Title: "dropped" })) != null);

            // The real pointer, from the row to the bar.
            var deck = s.Window.GetVisualDescendants().OfType<PlayerDeck>().First();
            var to = deck.TranslatePoint(new Point(deck.Bounds.Width / 3, deck.Bounds.Height / 2), s.Window)!.Value;
            var (from, width, still) = (default(Point), 0.0, 0);
            Until(s, () => // the pointer only finds what has been drawn, and the side panel can still make the row narrower
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                (still, width) = (row!.Bounds.Width == width ? still + 1 : 0, row.Bounds.Width);
                if (still < 5) return false;
                foreach (var part in new[] { 3.0, 4.0, 2.5, 2.0, 1.5 }) // a spot without a button: pressing one is not dragging the row
                {
                    from = row.TranslatePoint(new Point(width / part, row.Bounds.Height / 2), s.Window)!.Value;
                    if (s.Window.InputHitTest(from) is Visual hit && hit.GetSelfAndVisualAncestors().TakeWhile(v => v != row).All(v => v is not Button) && hit.GetSelfAndVisualAncestors().Contains(row)) return true;
                }
                return false;
            });
            var seen = new System.Collections.Generic.List<string>(); // failed once on CI without saying where the drag stopped
            deck.AddHandler(DragDrop.DragOverEvent, (_, _) => seen.Add("over"), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
            deck.AddHandler(DragDrop.DropEvent, (_, _) => seen.Add("drop"), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
            // Where the gesture stops, when it does.
            string Who(object? o) => o is Control c ? $"{c.GetType().Name}<{string.Join("<", c.GetVisualAncestors().Take(4).Select(v => v.GetType().Name))}" : o?.GetType().Name ?? "null";
            var grid = row.GetVisualAncestors().OfType<SLSKDONET.Views.Avalonia.Controls.VirtualGrid>().First();
            grid.ItemDragStarted += (_, e) => seen.Add($"start {e.Item?.GetType().Name} {(e.Item as PlaylistTrackViewModel)?.GlobalId}");
            s.Window.AddHandler(InputElement.PointerPressedEvent, (_, e) => seen.Add($"press {Who(e.Source)} handled={e.Handled} at {e.GetPosition(row)} row {row.Bounds}"), Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
            s.Window.AddHandler(InputElement.PointerMovedEvent, (_, e) => seen.Add($"move {Who(e.Source)} cap={Who(e.Pointer.Captured)} left={e.GetCurrentPoint(null).Properties.IsLeftButtonPressed}"), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            s.Window.AddHandler(InputElement.PointerCaptureLostEvent, (_, e) => seen.Add($"caplost {Who(e.Source)}"), Avalonia.Interactivity.RoutingStrategies.Bubble | Avalonia.Interactivity.RoutingStrategies.Direct, handledEventsToo: true);
            s.Window.MouseMove(from);
            s.Window.MouseDown(from, MouseButton.Left);
            s.Window.MouseMove(from + new Point(12, 12), RawInputModifiers.LeftMouseButton);
            s.PumpUi(3);
            s.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            s.PumpUi(3);
            s.Window.MouseUp(to, MouseButton.Left);
            s.PumpUi(5);
            Assert.True(player.Queue.Any(t => t.Title == "dropped"),
                $"Not queued. Player saw: [{string.Join(", ", seen)}], page: {s.MainVm.CurrentPageType}, row still there: {row.IsAttachedToVisualTree()}, "
                + $"under the drop point: {s.Window.InputHitTest(to)?.GetType().Name ?? "nothing"}");
        }
        finally
        {
            player.ClearQueueCommand.Execute(null);
            library.Projects.SelectedProject = null;
            s.WaitFor(service.DeletePlaylistJobAsync(id));
            s.PumpUi(5);
        }
    });

    private static void Until(HeadlessSession s, Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) { s.PumpUi(5); System.Threading.Thread.Sleep(20); }
        Assert.True(done());
    }

    private static void InWindow(double width, double height, Action<HeadlessSession> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (w, h) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (width, height);
        s.PumpUi(10);
        try { test(s); }
        finally { (s.Window.Width, s.Window.Height) = (w, h); s.PumpUi(10); s.Reset(); }
    });
}
