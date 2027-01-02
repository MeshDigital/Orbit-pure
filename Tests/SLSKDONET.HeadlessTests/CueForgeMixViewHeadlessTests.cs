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

/// <summary>Cue Forge's Mix view (#911 CM1): its layout, and its two waveforms with the real mouse and keyboard.
/// They must work like the Cues view's waveform.</summary>
[Collection("HeadlessMainWindow")]
public sealed class CueForgeMixViewHeadlessTests
{
    [Fact]
    public void TheOverlayIsAboveBothTracks_AllFitOnALaptop_AndTheKeysStayInTheMixView() => InMixView(m =>
    {
        Assert.Equal("Transition 1 of 2", m.Mix.PairPosition);
        var decks = m.Designer.FindControl<ScrollViewer>("Decks")!;
        var overlay = decks.GetVisualDescendants().OfType<TransitionOverlayControl>().Single(o => o.IsEffectivelyVisible);
        double Top(Control c) => c.TranslatePoint(default, decks)!.Value.Y;
        Assert.Empty(decks.GetVisualDescendants().OfType<WaveformControl>().Where(w => w.IsEffectivelyVisible)); // never both kinds
        foreach (var w in new[] { m.Out, m.In })
        {
            Assert.True(w.IsEffectivelyVisible);
            Assert.True(Top(overlay) + overlay.Bounds.Height <= Top(w));
            Assert.True(Top(w) + w.Bounds.Height <= decks.Bounds.Height, $"waveform ends at {Top(w) + w.Bounds.Height}, the area at {decks.Bounds.Height}");
        }

        int cues = m.Vm.Session.Cues.Count;
        m.S.PressKey(Key.PageDown);
        string second = m.Vm.BrowserTracks[1].GlobalId;
        m.Until(() => m.Mix.PairPosition == "Transition 2 of 2" && m.Editor.OutgoingDeck.Session.TrackHash == second);
        m.S.PumpUi(20);
        m.S.PressKey(Key.D); // drops a cue on the mix's own track, not on the hidden Cues view's
        Assert.Equal(cues, m.Vm.Session.Cues.Count);
        m.S.PressKey(Key.Escape); // the new cue is selected: the first Escape lets go of it
        Assert.True(m.Mix.IsMixView);
        m.S.PressKey(Key.Escape);
        m.Until(() => m.Mix.IsCuesView);
        Assert.False(m.Designer.IsEffectivelyVisible);
    });

    [Fact]
    public void TheDecksOpenAtTheMixPoint_EvenWithTheTrackLoadedInThePlayer() => InMixView(m =>
    {
        var deck = m.Editor.OutgoingDeck;
        double at = m.Editor.EffectiveSourceTriggerSeconds;
        Assert.True(at > 60);
        var loaded = new SLSKDONET.Services.Audio.NowPlayingSample(m.Vm.BrowserTracks[0].GlobalId, 0, 240, null, 0, IsPlaying: false);
        m.Editor.ApplyNowPlaying(loaded);
        m.S.PumpUi(5);
        Assert.InRange(m.X(m.Out, at), 0, m.Out.Bounds.Width);
        Assert.Equal(at, deck.PlayPosition, 3);

        // Playing, it shows where the player is, without moving the view.
        double scroll = deck.ScrollOffset;
        m.Editor.ApplyNowPlaying(loaded with { CurrentFraction = 0.25, IsPlaying = true });
        m.S.PumpUi(5);
        Assert.Equal(60, deck.PlayPosition, 3);
        Assert.Equal(scroll, deck.ScrollOffset, 9);
    });

    /// <summary>Your playhead and the player's are two lines. A click used to take the player's away for good.</summary>
    [Fact]
    public void ThePlayersLineKeepsMoving_AfterYouPlaceYourOwnPlayhead() => InMixView(m =>
    {
        var (outgoing, incoming) = (m.Editor.OutgoingDeck, m.Editor.IncomingDeck);
        string a = m.Vm.BrowserTracks[0].GlobalId, b = m.Vm.BrowserTracks[1].GlobalId;
        var playing = new SLSKDONET.Services.Audio.NowPlayingSample(a, 0.25, 240, null, 0, IsPlaying: true);
        void Show(SLSKDONET.Services.Audio.NowPlayingSample s) { m.Editor.ApplyNowPlaying(s); m.Vm.ApplyNowPlaying(s); m.S.PumpUi(5); }

        m.Click(m.Out, 300);
        double mine = outgoing.PlayPosition;
        Show(playing);
        Assert.Equal(60, m.Out.PlayerPosition!.Value, 3);
        Assert.Null(m.In.PlayerPosition);
        Show(playing with { CurrentFraction = 0.3 });
        Assert.Equal(72, m.Out.PlayerPosition!.Value, 3);
        Assert.True(m.Out.IsPlayerPlaying);
        Assert.Equal(mine, outgoing.PlayPosition, 6);
        Assert.True(m.Vm.BrowserTracks[0].IsPlaying);
        Assert.Equal(30, m.Vm.BrowserTracks[0].PlayingPercent, 3);

        // The next track comes in: both lines move.
        Show(playing with { CurrentFraction = 0.8, IncomingHash = b, IncomingFraction = 0.1 });
        Assert.Equal(incoming.TrackDuration * 0.1, m.In.PlayerPosition!.Value, 3);
        Assert.NotNull(m.Out.PlayerPosition);
        Assert.True(m.Vm.BrowserTracks[1].IsPlaying);

        // It took over, and is paused: its line waits there, and yours hasn't moved.
        Show(new SLSKDONET.Services.Audio.NowPlayingSample(b, 0.2, 240, null, 0, IsPlaying: false));
        Assert.Null(m.Out.PlayerPosition);
        Assert.Equal(48, m.In.PlayerPosition!.Value, 3);
        Assert.False(m.In.IsPlayerPlaying);
        Assert.Equal(mine, outgoing.PlayPosition, 6);
        Assert.DoesNotContain(m.Vm.BrowserTracks, t => t.IsPlaying);
    });

    /// <summary>The next track starting moved the list to it, while the view stayed on the old transition.</summary>
    [Fact]
    public void TheListStaysOnTheOpenTransition_WhenThePlayerGoesToTheNextTrack() => InMixView(m =>
    {
        var player = m.S.Provider.GetRequiredService<PlayerViewModel>();
        var before = player.CurrentTrack;
        string open = m.Vm.TrackHash!;
        var next = m.Vm.BrowserTracks[1];
        try
        {
            // Opened while the player has it, so Cue Forge follows the player.
            player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Title = "Mix 1", Artist = "x", TrackUniqueHash = open });
            m.S.WaitFor(m.Vm.LoadTrackAsync(open, "Mix 1", "x"));
            m.S.PumpUi(10);
            player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Title = next.Title, Artist = next.Artist, TrackUniqueHash = next.GlobalId });
            m.S.PumpUi(40);
            Assert.Equal(open, m.Vm.TrackHash);
            Assert.Equal("Transition 1 of 2", m.Mix.PairPosition);
        }
        finally { player.CurrentTrack = before; }
    });

    [Fact]
    public void ThePageTurnsWithThePlayer_UntilYouPlaceThePlayhead() => InMixView(m =>
    {
        var deck = m.Editor.OutgoingDeck;
        void PlayerAt(double seconds)
        {
            m.Editor.ApplyNowPlaying(new SLSKDONET.Services.Audio.NowPlayingSample(m.Vm.BrowserTracks[0].GlobalId, seconds / 240, 240, null, 0, IsPlaying: true));
            deck.Tick();
        }
        double RightEdge() => (deck.ScrollOffset + 1 / deck.ZoomLevel) * deck.TrackDuration;

        deck.ZoomLevel = 8;
        deck.ScrollOffset = 0.25;
        PlayerAt(RightEdge() - 0.5);
        double page = deck.ScrollOffset;
        PlayerAt(RightEdge() + 0.5);
        Assert.True(deck.ScrollOffset > page);

        deck.Seek(70);
        page = deck.ScrollOffset;
        PlayerAt(RightEdge() - 0.5);
        PlayerAt(RightEdge() + 0.5);
        Assert.Equal(page, deck.ScrollOffset, 9);
    });

    [Fact]
    public void AClickMovesThePlayhead_HoldingScrubs_AndTheViewStaysPut() => InMixView(m =>
    {
        var deck = m.Editor.OutgoingDeck;
        double scroll = deck.ScrollOffset, mixPoint = m.Editor.EffectiveSourceTriggerSeconds;

        m.Click(m.Out, 300);
        Assert.Equal(m.TimeAt(m.Out, 300), deck.PlayPosition, 3);

        m.Down(m.Out, 300);
        m.Move(m.Out, 500);
        m.Up(m.Out, 520);
        Assert.Equal(m.TimeAt(m.Out, 520), deck.PlayPosition, 3);

        // The bar ruler places the playhead too.
        m.Click(m.Out, 410, y: 5);
        Assert.Equal(m.TimeAt(m.Out, 410), deck.PlayPosition, 3);

        Assert.Equal(scroll, deck.ScrollOffset, 9);
        Assert.Equal(mixPoint, m.Editor.EffectiveSourceTriggerSeconds, 9);
        Assert.False(deck.IsPlaying);
    });

    [Fact]
    public void ACue_IsSelectedByAClick_AndDraggedOnTheGrid_OrFreelyWithShift() => InMixView(m =>
    {
        var session = m.Editor.OutgoingDeck.Session;
        m.Click(m.Out, 400);
        m.S.PressKey(Key.A);
        var cue = Assert.Single(session.Cues);
        double scroll = m.Editor.OutgoingDeck.ScrollOffset, mixPoint = m.Editor.EffectiveSourceTriggerSeconds;
        session.SelectedCue = null;

        double at = cue.Timestamp;
        m.Click(m.Out, m.X(m.Out, at));
        Assert.Same(cue, session.SelectedCue);
        Assert.Equal(at, cue.Timestamp);
        Assert.Equal(mixPoint, m.Editor.EffectiveSourceTriggerSeconds, 9); // a click plays; it doesn't move the mix
        m.Editor.OutgoingDeck.Stop();

        double from = m.X(m.Out, at);
        m.Drag(m.Out, from, from + 143);
        Assert.True(cue.Timestamp > at);
        Assert.Equal(session.SnapTime(cue.Timestamp), cue.Timestamp, 6);
        Assert.InRange(Math.Abs(cue.Timestamp - m.TimeAt(m.Out, from + 143)), 0, 30.0 / session.Bpm + 0.001); // the nearest beat

        from = m.X(m.Out, cue.Timestamp);
        m.Drag(m.Out, from, from + 101, RawInputModifiers.Shift);
        Assert.Equal(m.TimeAt(m.Out, from + 101), cue.Timestamp, 3);
        Assert.StartsWith($"Moved {cue.Name}", m.Editor.StatusMessage); // also says when it cleared the automatic cues

        Assert.Equal(scroll, m.Editor.OutgoingDeck.ScrollOffset, 9);
        m.S.PressKey(Key.Delete);
        Assert.Empty(session.Cues);
    });

    [Fact]
    public void TheMixPoint_IsDraggedByItsHandle_OntoCuesOrBeats_AndUndoGoesBackInOrder() => InMixView(m =>
    {
        var (editor, session) = (m.Editor, m.Editor.OutgoingDeck.Session);
        double first = editor.EffectiveSourceTriggerSeconds, scroll = editor.OutgoingDeck.ScrollOffset;
        double handle = m.Out.Bounds.Height - 6;

        double x = m.X(m.Out, first);
        m.Drag(m.Out, x + 3, x + 3 - 157, y: handle);
        double second = editor.EffectiveSourceTriggerSeconds;
        Assert.True(second < first);
        Assert.Equal(session.SnapTime(second), second, 6);
        Assert.Equal(second, editor.Overlay!.SourceTrigger, 6);
        Assert.Equal(scroll, editor.OutgoingDeck.ScrollOffset, 9);

        // A cue between the beats still catches it.
        session.SnapToGrid = false;
        double loose = second + 3.217;
        session.AddCueAtCommand.Execute(loose).Subscribe();
        session.SnapToGrid = true;
        m.S.PumpUi(3);
        x = m.X(m.Out, second);
        m.Drag(m.Out, x + 3, m.X(m.Out, loose) + 3 + 4, y: handle);
        Assert.Equal(loose, editor.EffectiveSourceTriggerSeconds, 6);

        m.S.PressKey(Key.Z, KeyModifiers.Control);
        Assert.Equal(second, editor.EffectiveSourceTriggerSeconds, 6);
        Assert.Single(session.Cues);
        m.S.PressKey(Key.Z, KeyModifiers.Control);
        Assert.Empty(session.Cues);
        Assert.Equal(second, editor.EffectiveSourceTriggerSeconds, 6);
        m.S.PressKey(Key.Z, KeyModifiers.Control);
        Assert.Equal(first, editor.EffectiveSourceTriggerSeconds, 6);
    });

    [Fact]
    public void ALoop_IsMadeWithL_AndItsEndIsDragged_AndTheOverlayShowsBothEnds() => InMixView(m =>
    {
        var session = m.Editor.OutgoingDeck.Session;
        m.Click(m.Out, m.X(m.Out, m.Editor.EffectiveSourceTriggerSeconds) + 20);
        m.S.PressKey(Key.L);
        var loop = Assert.Single(session.Cues, c => c.IsLoop);
        double start = loop.Timestamp, end = loop.LoopEndSeconds;

        double x = m.X(m.Out, end);
        m.Drag(m.Out, x, x + 60);

        Assert.Equal(start, loop.Timestamp, 6);
        Assert.True(loop.LoopEndSeconds > end);
        var shown = Assert.Single(m.Editor.Overlay!.OutgoingCues, c => c.EndSeconds != null);
        Assert.Equal((loop.LoopEndSeconds - start) / m.Editor.Overlay.OutgoingRate, shown.EndSeconds!.Value - shown.Seconds, 3);
    });

    [Fact]
    public void TheWheelZoomsUnderTheMouse_CtrlWheelAndTheMiddleButtonScroll() => InMixView(m =>
    {
        var deck = m.Editor.OutgoingDeck;
        double zoom = deck.ZoomLevel, under = m.TimeAt(m.Out, 350);
        m.S.Window.MouseWheel(m.At(m.Out, 350), new Vector(0, 1));
        m.S.PumpUi(3);
        Assert.True(deck.ZoomLevel > zoom);
        Assert.Equal(under, m.TimeAt(m.Out, 350), 2);
        m.S.Window.MouseWheel(m.At(m.Out, 350), new Vector(0, -1));
        m.S.PumpUi(3);
        Assert.Equal(zoom, deck.ZoomLevel, 6);

        double scroll = deck.ScrollOffset, other = m.Editor.IncomingDeck.ScrollOffset;
        m.S.Window.MouseWheel(m.At(m.Out, 350), new Vector(0, 1), RawInputModifiers.Control);
        m.S.PumpUi(3);
        Assert.True(deck.ScrollOffset < scroll);
        Assert.Equal(zoom, deck.ZoomLevel, 6);

        under = m.TimeAt(m.Out, 300);
        double at = deck.PlayPosition;
        m.S.Window.MouseDown(m.At(m.Out, 300), MouseButton.Middle);
        m.S.Window.MouseMove(m.At(m.Out, 420), RawInputModifiers.MiddleMouseButton);
        m.S.Window.MouseUp(m.At(m.Out, 420), MouseButton.Middle);
        m.S.PumpUi(3);
        Assert.Equal(under, m.TimeAt(m.Out, 420), 2); // what was under the mouse still is
        Assert.Equal(at, deck.PlayPosition, 6);
        Assert.Equal(other, m.Editor.IncomingDeck.ScrollOffset, 9);
    });

    [Fact]
    public void TheKeysActOnTheTrackLastTouched_AndTheRightClickMenuIsTheCuesViews() => InMixView(m =>
    {
        var (outgoing, incoming) = (m.Editor.OutgoingDeck, m.Editor.IncomingDeck);
        Assert.True(outgoing.IsActive);
        m.Click(m.In, 500);
        Assert.True(incoming.IsActive);
        Assert.False(outgoing.IsActive);
        m.S.PressKey(Key.A);
        Assert.Empty(outgoing.Session.Cues);
        var cue = Assert.Single(incoming.Session.Cues);

        m.S.PressKey(Key.Right);
        Assert.Equal(60 / incoming.Session.Bpm, cue.Timestamp - incoming.Session.SnapTime(m.TimeAt(m.In, 500)), 3);
        incoming.Stop();

        string[] Menu(double x)
        {
            m.S.Window.MouseDown(m.At(m.In, x), MouseButton.Right);
            m.S.Window.MouseUp(m.At(m.In, x), MouseButton.Right);
            m.S.PumpUi(5);
            var menu = m.In.ContextMenu ?? MixDeckWaveform.BuildMenu(incoming, m.TimeAt(m.In, x), m.In.CueAt(new Point(x, 60)));
            var items = menu.Items.OfType<MenuItem>().Select(i => i.Header!.ToString()!).ToArray();
            m.S.PressKey(Key.Escape);
            return items;
        }
        var empty = Menu(700);
        Assert.StartsWith("Mix in here", empty[0]);
        Assert.Contains("Set Drop 1 here", empty);
        Assert.Contains("Move playhead here", empty);
        Assert.Contains("Delete", Menu(m.X(m.In, cue.Timestamp)));
    });

    // ── The Mix view on a playlist of three tracks ────────────────────────

    private sealed record MixView(HeadlessSession S, CueForgeViewModel Vm, CueForgeTransitionsViewModel Mix, TransitionDesigner Designer)
    {
        public MixTransitionViewModel Editor => Mix.Inspector!;
        public CueForgeWaveformControl Out => Waveform("OutgoingDeckWaveform");
        public CueForgeWaveformControl In => Waveform("IncomingDeckWaveform");
        private CueForgeWaveformControl Waveform(string deck) =>
            Designer.FindControl<MixDeckWaveform>(deck)!.FindControl<CueForgeWaveformControl>("Waveform")!;

        public double TimeAt(CueForgeWaveformControl w, double x) => w.TimeAt(new Point(x, 0));
        public double X(CueForgeWaveformControl w, double seconds) => (seconds / w.TrackDuration - w.ScrollOffset) * w.ZoomLevel * w.Bounds.Width;
        public Point At(CueForgeWaveformControl w, double x, double y = 60) => w.TranslatePoint(new Point(x, y), S.Window)!.Value;

        public void Down(CueForgeWaveformControl w, double x, double y = 60, RawInputModifiers mods = default) { S.Window.MouseDown(At(w, x, y), MouseButton.Left, mods); S.PumpUi(2); }
        public void Move(CueForgeWaveformControl w, double x, double y = 60, RawInputModifiers mods = default) { S.Window.MouseMove(At(w, x, y), RawInputModifiers.LeftMouseButton | mods); S.PumpUi(2); }
        public void Up(CueForgeWaveformControl w, double x, double y = 60, RawInputModifiers mods = default) { S.Window.MouseUp(At(w, x, y), MouseButton.Left, mods); S.PumpUi(3); }
        public void Click(CueForgeWaveformControl w, double x, double y = 60) { Down(w, x, y); Up(w, x, y); }
        public void Drag(CueForgeWaveformControl w, double from, double to, RawInputModifiers mods = default, double y = 60)
        {
            Down(w, from, y, mods);
            for (int i = 1; i <= 5; i++) Move(w, from + (to - from) * i / 5, y, mods);
            Up(w, to, y, mods);
        }
        public void Until(Func<bool> done)
        {
            for (var i = 0; i < 150 && !done(); i++) { S.PumpUi(5); System.Threading.Thread.Sleep(20); }
            Assert.True(done());
        }
    }

    private static void InMixView(Action<MixView> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (width, height) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (1440, 900);
        var service = s.Provider.GetRequiredService<ILibraryService>();
        var tag = Guid.NewGuid().ToString("N")[..6];
        var created = service.CreateEmptyPlaylistAsync("Mix " + tag);
        s.WaitFor(created);
        var id = created.Result.Id;
        CueForgeTransitionsViewModel? mix = null;
        try
        {
            s.WaitFor(service.SavePlaylistTracksAsync(Enumerable.Range(1, 3).Select(i => new PlaylistTrack
            {
                Id = Guid.NewGuid(), PlaylistId = id, TrackNumber = i, SortOrder = i, TrackUniqueHash = $"mix-{tag}-{i}", Artist = "x", Title = $"Mix {i}",
                BPM = 174, CanonicalDuration = 240_000, Status = TrackStatus.Downloaded, ResolvedFilePath = $"/none/mix{i}.flac",
            }).ToList()));
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);
            var page = (CueForgePage)s.MainVm.CurrentPage!;
            var vm = (CueForgeViewModel)page.DataContext!;
            s.WaitFor(vm.LoadTrackAsync($"mix-{tag}-1", "Mix 1", "x"));
            vm.SetPlaylistContext(new PlaylistJob { Id = id, SourceTitle = "Mix" });
            var view = new MixView(s, vm, mix = vm.Transitions!, page.FindControl<TransitionDesigner>("Designer")!);
            view.Until(() => vm.BrowserTracks.Count == 3 && vm.BrowserTracks[0].GlobalId == $"mix-{tag}-1");

            // The real switch in the header.
            page.GetVisualDescendants().OfType<RadioButton>().Single(r => r.IsEffectivelyVisible && r.Content as string == "Mix").IsChecked = true;
            view.Until(() => mix.Inspector is { HasLoadedPair: true, Overlay: not null } i && i.OutgoingEditor.Session.TrackHash == $"mix-{tag}-1"
                && view.Out.TrackDuration > 0 && view.Out.Bounds.Width > 0);
            s.PumpUi(20);
            page.Focus();
            s.PumpUi(5);
            test(view);
        }
        finally
        {
            if (mix != null) { mix.AskToSave = null; mix.IsCuesView = true; }
            s.PumpUi(10);
            s.WaitFor(service.DeletePlaylistJobAsync(id));
            (s.Window.Width, s.Window.Height) = (width, height);
            s.PumpUi(10);
            s.Reset();
        }
    });
}
