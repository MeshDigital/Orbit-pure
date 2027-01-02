using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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

/// <summary>Cue Forge V2: one page for a track and the mix before or after it, with the real mouse and keyboard, and
/// nothing of the classic page lost.</summary>
[Collection("HeadlessMainWindow")]
public sealed class CueForgeStageHeadlessTests
{
    [Fact]
    public void ClosedIsOneWaveform_EditingOpensTwoLanesOnOneTimeScale_AndTheChainSwitchesSides() => InStage(m =>
    {
        Assert.True(m.Stage.IsAfter);
        Assert.True(m.Overlay.IsEffectivelyVisible);
        Assert.False(m.Own.IsEffectivelyVisible);
        Assert.False(m.Other.IsEffectivelyVisible);
        Assert.Contains("Mix 2's", m.Stage.MeetingText);
        Assert.Contains("Mix 3's", m.Stage.MeetingText);

        // A click on the closed waveform opens it.
        var at = m.Overlay.TranslatePoint(new Point(m.Overlay.Bounds.Width / 3, m.Overlay.Bounds.Height * 0.3), m.S.Window)!.Value;
        m.S.Window.MouseDown(at, MouseButton.Left);
        m.S.Window.MouseUp(at, MouseButton.Left);
        m.Settle(open: true);
        Assert.True(m.Own.IsEffectivelyVisible && m.Other.IsEffectivelyVisible);
        Assert.False(m.Overlay.IsEffectivelyVisible);
        Assert.True(m.Top(m.Own) < m.Top(m.Other)); // it goes out, so it is on top

        // The same moment stands at the same place in both lanes, also after zooming and scrolling.
        m.AssertLinked();
        m.S.Window.MouseWheel(m.At(m.Other, 400), new Vector(0, 3));
        m.S.PumpUi(5);
        m.AssertLinked();
        m.S.Window.MouseWheel(m.At(m.Own, 300), new Vector(0, -1), RawInputModifiers.Shift);
        m.S.PumpUi(5);
        m.AssertLinked();

        m.Click("MixBeforeButton");
        m.Until(() => m.Stage.IsBefore);
        m.S.PumpUi(10);
        Assert.Equal(m.Hash(1), m.Editor.OutgoingEditor.Session.TrackHash);
        Assert.True(m.Top(m.Own) > m.Top(m.Other));
        m.AssertLinked();
    });

    [Fact]
    public void DraggingEitherTrack_OrClickingItsCue_ChangesWhatMeets_AndUndoBringsItBack() => InStage(m =>
    {
        m.Stage.Open();
        m.Settle(open: true);
        double own = m.Stage.TrackMeetSeconds!.Value, other = m.Stage.Partner!.MeetSeconds!.Value, line = m.X(m.Own, own);

        // The grip on the line slides a track under it; the line and the other track stay.
        m.DragGrip(m.Own, 60);
        Assert.NotEqual(own, m.Stage.TrackMeetSeconds!.Value, 1);
        Assert.Equal(other, m.Stage.Partner!.MeetSeconds!.Value, 3);
        Assert.Equal(line, m.X(m.Own, m.Stage.TrackMeetSeconds!.Value), 0);
        m.AssertLinked();
        m.Click("StageUndoButton");
        Assert.Equal(own, m.Stage.TrackMeetSeconds!.Value, 2);

        m.DragGrip(m.Other, -60);
        Assert.Equal(own, m.Stage.TrackMeetSeconds!.Value, 2);
        Assert.NotEqual(other, m.Stage.Partner!.MeetSeconds!.Value, 1);
        m.AssertLinked();

        // A press without moving still places the playhead, and doesn't move the mix.
        double before = m.Stage.TrackMeetSeconds!.Value;
        m.Press(m.Own, 420);
        Assert.Equal(m.TimeAt(m.Own, 420), m.Vm.CurrentPlayPosition, 2);
        Assert.Equal(before, m.Stage.TrackMeetSeconds!.Value, 3);

        // Anywhere else a drag moves the playhead, as with one track.
        m.Drag(m.Own, 200, 260);
        Assert.Equal(m.TimeAt(m.Own, 260), m.Vm.CurrentPlayPosition, 1);
        Assert.Equal(before, m.Stage.TrackMeetSeconds!.Value, 3);

        // A cue you click is where they meet now, and the sentence names it.
        m.Vm.Session.SetNumberedDropAt(m.TimeAt(m.Own, 500), 2);
        m.S.PumpUi(5);
        var drop = m.Vm.Session.Cues.Single(c => c.Name == "[DROP 2]");
        m.Press(m.Own, m.X(m.Own, drop.Timestamp));
        Assert.Equal(drop.Timestamp, m.Stage.TrackMeetSeconds!.Value, 2);
        Assert.Contains("Drop 2 meets", m.Stage.MeetingText);
        m.AssertLinked();

        // Moving that cue takes the mix along, one undo brings both back.
        double cue = drop.Timestamp;
        m.Vm.Session.SelectedCue = drop;
        m.S.PressKey(Key.Right);
        Assert.Equal(cue + 60 / m.Vm.Session.Bpm, m.Stage.TrackMeetSeconds!.Value, 2);
        m.S.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, null);
        m.S.PumpUi(5);
        Assert.Equal(cue, m.Stage.TrackMeetSeconds!.Value, 2);
    });

    [Fact]
    public void GoodNextTrack_StopsAtWhatIsUnsure_ThenWalksTheListUntilEveryTrackIsChecked() => InStage(m =>
    {
        var checks = m.S.Provider.GetRequiredService<ICueCheckStore>();
        var cues = m.S.Provider.GetRequiredService<ICuePointService>();
        SLSKDONET.Data.Entities.CuePointEntity Auto(int track, string name, double at, float confidence) => new()
        {
            Id = Guid.NewGuid(), TrackUniqueHash = m.Hash(track), Label = name, TimestampInSeconds = at,
            IsAutoGenerated = true, Confidence = confidence, SlotIndex = 0, Type = SLSKDONET.Data.Entities.CuePointType.Drop,
        };
        m.S.WaitFor(cues.CreateManyAsync([Auto(1, "[DROP 1]", 60, 0.9f), Auto(3, "[DROP 1]", 60, 0.9f)]));
        bool Open(int i) => m.Vm.TrackHash == m.Hash(i) && m.Vm.Session.TrackHash == m.Hash(i);
        string Count() => m.Page.FindControl<TextBlock>("ReviewCountText")!.Text ?? "";
        m.Until(() => Open(2) && Count() == "3 to check");

        // No cues: nothing to approve, so it stays.
        m.Click("GoodNextButton");
        m.S.PumpUi(10);
        Assert.True(Open(2));
        Assert.Contains("No cues to check", m.Vm.Session.StatusText);
        Assert.Equal("No cues yet", m.Page.FindControl<TextBlock>("ReviewStopText")!.Text);

        // A cue but no drop: said once, a second press accepts it, saves, and opens the next track.
        m.Vm.Session.AddCueAtCommand.Execute(30.0).Subscribe();
        m.Click("GoodNextButton");
        m.S.PumpUi(10);
        Assert.True(Open(2) && m.Vm.Session.IsDirty);
        Assert.Contains("no drop", m.Vm.Session.StatusText);
        m.Page.Focus();
        m.S.PressKey(Key.G);
        m.Until(() => Open(3) && m.Vm.Session.Cues.Count == 1);
        Assert.Contains("2 to go", m.Vm.Session.StatusText);
        Assert.Equal("2 to check", Count());
        Assert.True(m.Vm.BrowserTracks[1].IsChecked);
        Assert.False(m.Vm.IsTrackChecked);

        // Past the end it goes on from the top, and skips what is checked.
        m.Click("GoodNextButton");
        m.Until(() => Open(1) && m.Vm.Session.Cues.Count == 1);
        m.Click("GoodNextButton");
        m.Until(() => m.Vm.IsTrackChecked);
        m.S.PumpUi(5);
        Assert.True(Open(1));
        Assert.Contains("Every track in this list is done", m.Vm.Session.StatusText);
        Assert.Equal("All checked", Count());

        // Back on the list by hand, and by a regenerate that put a drop elsewhere, one it barely found.
        m.Vm.CheckAgainCommand.Execute(m.Vm.BrowserTracks[1]).Subscribe();
        m.Until(() => Count() == "1 to check");
        m.S.WaitFor(cues.DeleteAllByTrackIdAsync(m.Hash(3)));
        m.S.WaitFor(cues.CreateManyAsync([Auto(3, "[DROP 1]", 80, 0.5f)]));
        m.S.WaitFor(m.Vm.LoadTrackAsync(m.Hash(2), "Mix 2", "x"));
        m.Click("GoodNextButton"); // no drop
        m.Click("GoodNextButton");
        m.Until(() => Open(3) && m.Vm.Session.Cues.Count == 1);
        m.Click("GoodNextButton");
        m.S.PumpUi(5);
        Assert.True(Open(3));
        Assert.Same(m.Vm.Session.Cues[0], m.Vm.Session.SelectedCue);
        Assert.Equal(80, m.Vm.CurrentPlayPosition, 2);
        Assert.Contains("isn't sure about Drop 1", m.Vm.Session.StatusText);
        Assert.Equal(CueForgeTool.Cues, m.Stage.Tool);
        m.Click("GoodNextButton");
        m.Until(() => Count() == "All checked");

        // The classic page has none of it.
        m.Page.FindControl<ToggleButton>("StageSwitch")!.IsChecked = false;
        m.S.PumpUi(5);
        Assert.False(m.Page.FindControl<StackPanel>("ReviewGroup")!.IsVisible);
        Assert.DoesNotContain(m.Vm.BrowserTracks, t => t.IsChecked);
    });

    [Fact]
    public void TheCloseUp_MovesTheSelectedCueExactly_AndTheTenMillisecondButtonsAreThere() => InStage(m =>
    {
        m.Click("FirstOnlyButton");
        m.Vm.Session.SnapToGrid = true;
        m.Vm.Session.AddCueAtCommand.Execute(60.0).Subscribe();
        var cue = m.Vm.Session.SelectedCue!;
        m.S.PumpUi(5);
        var closeUp = m.Page.GetVisualDescendants().OfType<CueCloseUpControl>().Single();
        Assert.True(closeUp.IsEffectivelyVisible && closeUp.Bounds.Width > 100, $"{closeUp.Bounds}");
        Assert.Equal(cue.Timestamp, closeUp.CueSeconds, 6);

        // Pulling the sound to the right puts an earlier moment under the line. It doesn't snap back.
        double at = cue.Timestamp, perPixel = closeUp.SpanSeconds / closeUp.Bounds.Width;
        Point On(double x) => closeUp.TranslatePoint(new Point(x, 30), m.S.Window)!.Value;
        m.S.Window.MouseDown(On(80), MouseButton.Left);
        m.S.Window.MouseMove(On(90), RawInputModifiers.LeftMouseButton);
        m.S.PumpUi(2);
        Assert.Equal(at, cue.Timestamp, 6); // nothing moves until you let go
        m.S.Window.MouseUp(On(90), MouseButton.Left);
        m.S.PumpUi(3);
        Assert.Equal(at - 10 * perPixel, cue.Timestamp, 4);

        at = cue.Timestamp;
        m.Click("FineLaterButton");
        Assert.Equal(at + 0.010, cue.Timestamp, 4);
        m.Click("FineEarlierButton");
        Assert.Equal(at, cue.Timestamp, 4);
    });

    [Fact]
    public void WithTheCueTools_TheWaveformWorksAsItAlwaysDid() => InStage(m =>
    {
        m.Stage.Open();
        m.Settle(open: true);
        m.Click("CuesToolButton");
        Assert.True(m.Named("Workbench").IsEffectivelyVisible);
        double meets = m.Stage.TrackMeetSeconds!.Value;
        m.Drag(m.Own, 300, 480); // scrubs
        Assert.Equal(m.TimeAt(m.Own, 480), m.Vm.CurrentPlayPosition, 1);
        Assert.Equal(meets, m.Stage.TrackMeetSeconds!.Value, 3);

        int cues = m.Vm.Session.Cues.Count;
        m.S.PressKey(Key.A);
        Assert.Equal(cues + 1, m.Vm.Session.Cues.Count);
        // The mix knows the cue at once, before it is saved.
        Assert.Equal(m.Vm.Session.Cues.Count, m.Editor.OutgoingDeck.Session.Cues.Count);
        Assert.False(m.Editor.OutgoingDeck.Session.IsDirty);

        // The other track, once touched, gets the keys.
        m.Press(m.Other, 300);
        int others = m.Editor.IncomingDeck.Session.Cues.Count;
        m.S.PressKey(Key.A);
        Assert.Equal(others + 1, m.Editor.IncomingDeck.Session.Cues.Count);
        Assert.Equal(cues + 1, m.Vm.Session.Cues.Count);

        // Undo goes back over both tracks, last change first.
        m.Click("StageUndoButton");
        Assert.Equal(others, m.Editor.IncomingDeck.Session.Cues.Count);
        m.Click("StageUndoButton");
        Assert.Equal(cues, m.Vm.Session.Cues.Count);
    });

    [Fact]
    public void SaveMix_KeepsWhereTheyMeet_AndFoldsBack_AndEscapeFoldsWithoutSaving() => InStage(m =>
    {
        m.Stage.Open();
        m.Settle(open: true);
        m.Vm.Session.SetNumberedDropAt(m.TimeAt(m.Own, 480), 1);
        m.S.PumpUi(5);
        m.Stage.MeetTrackAt(m.Vm.Session.Cues.Single(c => c.Name == "[DROP 1]").Timestamp);
        double own = m.Stage.TrackMeetSeconds!.Value, start = m.Editor.EffectiveSourceTriggerSeconds;
        Assert.True(m.Stage.HasUnsavedChanges);

        m.S.PressKey(Key.Escape);
        m.S.PressKey(Key.Escape); // the first lets go of a selected cue
        m.Settle(open: false);
        Assert.True(m.Stage.HasUnsavedChanges);

        m.Click("SaveMixButton");
        m.Until(() => !m.Stage.HasUnsavedChanges);
        m.S.PumpUi(40); // the cue save lets the editor look at the plan again
        m.Settle(open: false);
        Assert.False(m.Vm.Session.IsDirty);
        Assert.Equal(own, m.Stage.TrackMeetSeconds!.Value, 2);
        Assert.Equal(start, m.Editor.EffectiveSourceTriggerSeconds, 2);
        Assert.True(m.Overlay.IsEffectivelyVisible);
    });

    [Fact]
    public void AnotherTrack_BringsItsOwnMix_AndSwitchingBackShowsTheClassicPage() => InStage(m =>
    {
        m.S.PressKey(Key.PageDown);
        m.Until(() => m.Vm.TrackHash == m.Hash(3) && m.Stage.IsBefore); // the last track has no mix after it
        Assert.False(m.Stage.HasAfter);
        m.S.WaitFor(m.Vm.LoadTrackAsync(m.Hash(1), "Mix 1", "x"));
        m.Until(() => m.Stage.IsAfter && m.Editor.OutgoingEditor.Session.TrackHash == m.Hash(1));
        Assert.False(m.Stage.HasBefore);

        m.Page.FindControl<ToggleButton>("StageSwitch")!.IsChecked = false;
        m.S.PumpUi(20);
        Assert.False(m.Vm.Stage!.HasPair);
        Assert.True(m.Own.IsEffectivelyVisible);
        Assert.False(m.Other.IsEffectivelyVisible);
        Assert.Null(m.Own.MixPointSeconds);
        Assert.Contains(m.Page.GetVisualDescendants().OfType<RadioButton>(), r => r.IsEffectivelyVisible && r.Content as string == "Mix");
    });

    [Fact]
    public void TheCuesViewsShortcuts_WorkBesideTheOtherTrack() => InStage(m =>
    {
        var (vm, session) = (m.Vm, m.Vm.Session);
        m.S.PressKey(Key.Q); // a closed mix opens first, so you see what a key does
        m.Settle(open: true);
        void Toggles(Key key, Func<bool> state) { bool was = state(); m.S.PressKey(key); Assert.NotEqual(was, state()); m.S.PressKey(key); Assert.Equal(was, state()); }
        Toggles(Key.Q, () => session.SnapToGrid);
        Toggles(Key.F, () => vm.FollowPlayhead);
        vm.FollowPlayhead = false; // one switch for both tracks
        Assert.False(m.Stage.Partner!.FollowPlayhead);
        vm.FollowPlayhead = true;
        Toggles(Key.M, () => vm.MetronomeEnabled);
        double zoom = vm.WaveformZoom;
        m.S.PressKey(Key.OemMinus);
        Assert.True(vm.WaveformZoom < zoom);
        m.AssertLinked();
        m.S.PressKey(Key.OemPlus);
        m.Press(m.Own, 300);
        double at = vm.CurrentPlayPosition;
        m.S.PressKey(Key.OemCloseBrackets);
        Assert.True(vm.CurrentPlayPosition > at);
        m.S.PressKey(Key.L);
        var loop = session.Cues.Single(c => c.IsLoop);
        double length = loop.LoopEndSeconds - loop.Timestamp;
        m.S.PressKey(Key.OemComma);
        loop = session.Cues.Single(c => c.IsLoop);
        Assert.Equal(length / 2, loop.LoopEndSeconds - loop.Timestamp, 2);
        m.S.PressKey(Key.Delete);
        Assert.DoesNotContain(session.Cues, c => c.IsLoop);
        m.S.PressKey(Key.D);
        Assert.Contains(session.Cues, c => c.Role == CueRole.Drop);
        Assert.False(m.Editor.OutgoingDeck.Session.IsDirty);
    });

    /// <summary>What it looks like on the way: both lanes and the overlay at once, and flat again at the end.</summary>
    [Fact]
    public void OpeningSwingsTheLanesOut_AndLeavesNothingTilted() => InStage(m =>
    {
        Motion.State.IsOn = true;
        m.S.PumpUi(3);
        var stage = m.Page.FindControl<FoldingStage>("MixStage")!;
        var lanes = stage.Children;
        m.Stage.Open();
        m.S.PumpUi(1);
        Assert.True(stage.IsMoving);
        stage.HoldAt(0.5);
        m.S.PumpUi(3);
        Assert.Equal(0.5, stage.Parting, 6);
        Assert.True(lanes[0].RenderTransform != null && lanes[1].RenderTransform != null && lanes[2].IsVisible);
        // The movement itself, there and back, however few frames the computer draws.
        stage.HoldAt(1);
        foreach (bool open in new[] { false, true })
        {
            m.Stage.IsOpen = open;
            Assert.True(stage.IsMoving);
            m.Until(() => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); return !stage.IsMoving; });
        }
        Assert.Equal(1, stage.Parting, 6);
        Assert.Null(lanes[0].RenderTransform);
        Assert.Null(lanes[1].RenderTransform);
        Assert.False(lanes[2].IsVisible);
        Assert.True(lanes[0].IsHitTestVisible && lanes[1].IsHitTestVisible);
    });

    private static readonly (string Name, Action<CueForgeStageViewModel> Show)[] Views =
    {
        ("first", s => s.ShowsOutgoingOnly = true), ("overlap", s => s.ShowsOverlap = true),
        ("both", s => s.ShowsBoth = true), ("second", s => s.ShowsIncomingOnly = true),
    };

    /// <summary>From any view to any other: never a jump, and the way back is the way there. The movement is stopped at
    /// fixed points, so a slow computer sees the same.</summary>
    [Fact]
    public void EveryViewGoesToEveryOther_InOneEvenMovement() => InStage(m =>
    {
        var stage = m.Page.FindControl<FoldingStage>("MixStage")!;
        Motion.State.IsOn = true;
        m.S.PumpUi(3);
        // One time and one easing, the same as the player's waveforms.
        var overlay = new TransitionOverlayControl();
        overlay.Classes.Add("splits-on-hover");
        var other = new Window { Content = overlay };
        other.Show();
        m.S.PumpUi(3);
        var step = stage.Transitions!.OfType<DoubleTransition>().Single(t => t.Property == FoldingStage.StepProperty);
        var split = overlay.Transitions!.OfType<DoubleTransition>().Single(t => t.Property == TransitionOverlayControl.SplitProperty);
        other.Close();
        Assert.Equal((step.Duration, step.Easing.GetType()), (split.Duration, split.Easing.GetType()));
        foreach (double p in new[] { 0.1, 0.25, 0.5 }) Assert.Equal(1 - step.Easing.Ease(1 - p), step.Easing.Ease(p), 6);

        // A movement that takes an hour stands still; each point is set by hand.
        stage.Transitions = new Transitions { new DoubleTransition { Property = FoldingStage.StepProperty, Duration = TimeSpan.FromHours(1) } };
        try
        {
            double[] points = { 0.1, 0.3, 0.5, 0.7, 0.9 };
            var paths = new Dictionary<string, List<(double Upper, double Lower, double Overlap)>>();
            foreach (var from in Views)
                foreach (var to in Views.Where(v => v.Name != from.Name))
                {
                    string name = $"{from.Name} to {to.Name}";
                    from.Show(m.Stage);
                    Arrive(from.Name);

                    double zoom = m.Own.ZoomLevel;
                    string track = m.Vm.TrackHash!;
                    var zooms = new List<double>();
                    var path = paths[name] = new();
                    to.Show(m.Stage);
                    m.Until(() => stage.IsMoving);
                    foreach (double p in points)
                    {
                        stage.HoldAt(p);
                        m.S.PumpUi(3);
                        Assert.True(stage.IsMoving, $"{name} stopped at {p}");
                        var (upper, lower) = m.Stage.IsBefore ? (stage.Children[1], stage.Children[0]) : (stage.Children[0], stage.Children[1]);
                        path.Add((upper.Opacity, lower.Opacity, stage.Children[2].Opacity));
                        zooms.Add(m.Own.ZoomLevel);
                    }
                    Arrive(to.Name);
                    Assert.All(stage.Children, c => Assert.Null(c.RenderTransform));
                    Assert.Null(stage.Clip);
                    // The zoom is as far along as everything else.
                    double whole = Math.Log(m.Own.ZoomLevel / zoom);
                    if (m.Vm.TrackHash == track)
                        for (int i = 0; i < points.Length; i++) Assert.Equal(whole * points[i], Math.Log(zooms[i] / zoom), 0.01);
                }

            foreach (var a in Views)
                foreach (var b in Views.Where(v => v.Name != a.Name))
                {
                    var there = paths[$"{a.Name} to {b.Name}"];
                    var back = paths[$"{b.Name} to {a.Name}"];
                    for (int i = 0; i < points.Length; i++)
                    {
                        var (p, q) = (there[i], back[points.Length - 1 - i]);
                        Assert.True(Math.Abs(p.Upper - q.Upper) < 1e-6 && Math.Abs(p.Lower - q.Lower) < 1e-6 && Math.Abs(p.Overlap - q.Overlap) < 1e-6, $"{a.Name} and {b.Name} differ at {points[i]}: {p}, {q}");
                    }
                }
        }
        finally { stage.ClearValue(Animatable.TransitionsProperty); }

        void Arrive(string view)
        {
            m.Until(() =>
            {
                if (stage.IsMoving) stage.HoldAt(1);
                return !stage.IsMoving && Shown() == view && !m.Vm.IsWaveformLoading && !m.Stage.IsShowingOther;
            });
            m.S.PumpUi(3); // the last frame
        }
        string Shown() => m.Stage.ShowsOutgoingOnly ? "first" : m.Stage.ShowsIncomingOnly ? "second" : m.Stage.ShowsBoth ? "both" : m.Stage.ShowsOverlap ? "overlap" : "";
    });

    /// <summary>The next view's button is where you saw it: what a view shows or hides never moves the bar.</summary>
    [Theory]
    [InlineData(1440, 900)]
    [InlineData(1180, 760)]
    public void TheViewButtons_StayWhereTheyAre_InEveryView(double width, double height) => InStage(m =>
    {
        (m.S.Window.Width, m.S.Window.Height) = (width, height);
        string[] names = { "FirstOnlyButton", "OverlapButton", "BothButton", "SecondOnlyButton", "TestMixButton", "StageMoreButton", "MixBeforeButton", "MixAfterButton" };
        Dictionary<string, Rect>? first = null;
        // As many messages as ORBIT shows at once.
        var toasts = Enumerable.Range(1, 4).Select(i => new ToastNotificationViewModel($"Saved {i}", "A message of a line or two, as you get after most actions.", SLSKDONET.Views.NotificationType.Information)).ToList();
        toasts.ForEach(m.S.MainVm.Toasts.Add);
        try
        {
            foreach (var view in Views.Concat(Views.Reverse()))
            {
                view.Show(m.Stage);
                m.Until(() => !m.Stage.IsShowingOther && !m.Vm.IsWaveformLoading && m.Stage.HasPair);
                m.S.PumpUi(10);
                // A message never lies over a button you may want next.
                foreach (var n in names.Append(m.Stage.OffersEdit ? "EditCuesButton" : "SaveMixButton"))
                {
                    var b = m.Named(n);
                    if (!b.IsEffectivelyEnabled) continue; // the first track has no mix before it
                    m.Reach(b, $"{view.Name}: {n}");
                }
                Assert.Equal(view.Name == "overlap", m.Page.FindControl<Border>("ToolbarBorder")!.Opacity == 0);
                var now = names.ToDictionary(n => n, n => new Rect(m.Named(n).TranslatePoint(default, m.Page)!.Value, m.Named(n).Bounds.Size));
                first ??= now;
                foreach (var n in names) Assert.True(first[n] == now[n], $"{view.Name}: {n} went from {first[n]} to {now[n]}");
            }
        }
        finally { toasts.ForEach(t => m.S.MainVm.Toasts.Remove(t)); }
    });

    // ── One waveform, every tool in sight ─────────────────────────────────

    [Fact]
    public void OneTrack_HasTheWholeWaveformAreaAndEveryTool_AndTheOtherTrackIsOneClickAway() => InStage(m =>
    {
        var stage = m.Page.FindControl<FoldingStage>("MixStage")!;
        m.Click("BothButton");
        m.Settle(open: true);
        double lane = m.Own.Bounds.Height;
        if (m.Stage.IsBefore) { m.Click("MixAfterButton"); m.Until(() => m.Stage.IsAfter); } // an earlier test's choice

        m.Click("FirstOnlyButton");
        m.S.PumpUi(10);
        Assert.True(m.Stage.ShowsOneTrack);
        Assert.True(m.Own.IsEffectivelyVisible);
        Assert.False(m.Other.IsEffectivelyVisible || m.Overlay.IsEffectivelyVisible);
        Assert.Equal(m.Hash(2), m.Vm.TrackHash);
        Assert.True(m.Own.Bounds.Height > lane, $"{m.Own.Bounds.Height} is no more than {lane}");
        Assert.Equal((1d, 0d), (m.Vm.WaveformZoom, m.Vm.WaveformScroll)); // the whole track
        Assert.False(m.Named("ToolSwitch").IsEffectivelyVisible);
        AssertEveryToolInSight(m);

        // Its waveform works as it always did: a drag scrolls, it doesn't move the mix.
        Assert.False(m.Stage.ArrangesTrack);
        string meets = m.Stage.MeetingText;
        m.Drag(m.Own, 500, 300);
        Assert.Equal(meets, m.Stage.MeetingText);

        // The other track of the same mix, with an edit on this one kept.
        m.Vm.Session.AddCueAtPlayheadCommand.Execute().Subscribe();
        int cues = m.Vm.Session.Cues.Count;
        m.Click("SecondOnlyButton");
        m.Until(() => m.Vm.TrackHash == m.Hash(3) && m.Stage.HasPair && m.Stage.IsBefore);
        m.S.PumpUi(10);
        Assert.True(m.Stage.ShowsOneTrack && m.Stage.ShowsIncomingOnly);
        Assert.Equal(m.Hash(2), m.Editor.OutgoingEditor.Session.TrackHash);
        m.Until(() => m.Editor.OutgoingEditor.Session.Cues.Count == cues);

        m.Click("BothButton");
        m.Settle(open: true);
        Assert.True(stage.IsSplit && m.Other.IsEffectivelyVisible);
        Assert.True(m.Named("ToolSwitch").IsEffectivelyVisible);
        m.AssertLinked();
        m.Click("OverlapButton");
        m.Settle(open: false);
        Assert.True(m.Overlay.IsEffectivelyVisible);
    });

    [Theory]
    [InlineData(1200)]
    [InlineData(1440)]
    [InlineData(1920)]
    public void TheViewsAndTheMixButtons_AreInTheMiddle_AndNothingFallsOffTheBoard(double width) => InStage(m =>
    {
        m.S.Window.Width = width;
        m.S.PumpUi(10);
        var controls = m.Page.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Name == "StageControls");
        var strip = (Control)controls.Parent!;
        double left = controls.TranslatePoint(default, strip)!.Value.X, right = strip.Bounds.Width - left - controls.Bounds.Width;
        Assert.InRange(left - right, -2, 2);
        m.Click("FirstOnlyButton");
        m.S.PumpUi(10);
        AssertEveryToolInSight(m);
    });

    [Fact]
    public void RegenerateClearAndTheCueSpots_AreInSight_WithOneTrackAndWithTwo() => InStage(m =>
    {
        void Sections()
        {
            m.Vm.PhraseSegments.Clear();
            foreach (var (label, start) in new[] { ("Intro", 0f), ("Drop", 88f), ("Breakdown", 132f) })
                m.Vm.PhraseSegments.Add(new PhraseSegment { Label = label, Start = start, Duration = 44 });
            m.S.PumpUi(5);
        }
        foreach (var view in new[] { "BothButton", "FirstOnlyButton" })
        {
            m.Click(view);
            m.S.PumpUi(10);
            Sections();
            foreach (var name in new[] { "RegenerateButton", "ClearCuesButton" })
            {
                var button = m.Page.FindControl<Button>(name)!;
                Assert.True(button.IsEffectivelyVisible, $"{name} in {view}");
                Assert.InRange(button.TranslatePoint(new Point(button.Bounds.Width, 0), m.Page)!.Value.X, 0, m.Page.Bounds.Width);
            }

            // N steps from spot to spot and scrolls the next one into view.
            var lane = m.Page.FindControl<CueSpotLaneControl>("CueSpotLane")!;
            Assert.True(lane.IsEffectivelyVisible && lane.Bounds.Height > 0, view);
            var drop = m.Vm.CueSpots.Single(s => s.IsDrop);
            m.Vm.SeekPlayheadCommand.Execute(0).Subscribe();
            m.Page.Focus();
            for (int i = 0; i < 10 && m.Vm.CurrentPlayPosition < drop.Seconds; i++) m.S.PressKey(Key.N);
            m.S.PumpUi(3);
            Assert.Equal(drop.Seconds, m.Vm.CurrentPlayPosition, 3);
            Assert.InRange(lane.X(drop.Seconds), 0, lane.Bounds.Width);

            // A click on a spot goes exactly there; a double-click puts the cue there too.
            m.Vm.SeekPlayheadCommand.Execute(1).Subscribe();
            var at = lane.TranslatePoint(new Point(lane.X(drop.Seconds) + 3, lane.Bounds.Height / 2), m.S.Window)!.Value;
            m.S.Window.MouseDown(at, MouseButton.Left);
            m.S.Window.MouseUp(at, MouseButton.Left);
            m.S.PumpUi(3);
            Assert.Equal(drop.Seconds, m.Vm.CurrentPlayPosition, 3);
            m.S.Window.MouseDown(at, MouseButton.Left);
            m.S.Window.MouseUp(at, MouseButton.Left);
            m.S.PumpUi(3);
            Assert.Contains(m.Vm.Session.Cues, c => Math.Abs(c.Timestamp - drop.Seconds) < 0.01);

            m.Click("ClearCuesButton");
            m.S.PumpUi(3);
            Assert.Empty(m.Vm.Session.Cues);
            m.Click("StageUndoButton");
            m.S.PumpUi(3);
            Assert.NotEmpty(m.Vm.Session.Cues);
            m.Click("ClearCuesButton");
            m.S.PumpUi(3);
        }
    });

    [Fact]
    public void TheTrackList_StaysClosed_UntilYouOpenIt() => InStage(m =>
    {
        var config = m.S.Provider.GetRequiredService<SLSKDONET.Configuration.AppConfig>();
        Assert.False(new SLSKDONET.Configuration.AppConfig().CueForgeTracksOpen);
        m.Vm.IsBrowserOpen = false;
        m.Stage.Open();
        m.S.WaitFor(m.Vm.LoadTrackAsync(m.Hash(1), "Mix 1", "x"));
        m.S.Navigation.NavigateTo("Library");
        m.S.PumpUi(10);
        m.S.Navigation.NavigateTo("CueForge");
        m.S.PumpUi(10);
        Assert.False(m.Vm.IsBrowserOpen);
        m.Vm.IsBrowserOpen = true;
        Assert.True(config.CueForgeTracksOpen); // remembered
        m.Vm.IsBrowserOpen = false;
    });

    [Fact]
    public void ATrackWithNothingToMixWith_ShowsAllItsTools() => InStage(m =>
    {
        m.S.WaitFor(m.Vm.LoadTrackAsync($"alone-{m.Tag}", "Alone", "x")); // in no playlist
        m.Until(() => m.Stage.HasNoPair && m.Stage.ShowsWorkbench);
        m.S.PumpUi(10);
        Assert.False(m.Named("ToolSwitch").IsEffectivelyVisible);
        AssertEveryToolInSight(m);
    });

    /// <summary>The pads, the selected cue and each row of tools: on the page and inside it, without a tab or a scroll.</summary>
    private static void AssertEveryToolInSight(Stage2 m)
    {
        foreach (var name in new[] { "Pads", "CuePart", "LoopTools", "GridTools", "AutomaticRow", "ShowRow" })
        {
            var part = m.Named(name);
            Assert.True(part.IsEffectivelyVisible, name);
            Assert.True(part.Bounds is { Width: >= 200, Height: >= 24 }, $"{name}: {part.Bounds}");
            m.AssertInside(part, name is "Pads" ? m.Page : m.Named("Workbench"), name);
        }
    }

    /// <summary>A small laptop with the track list open: one toolbar row, and a waveform for each track.</summary>
    [Theory]
    [InlineData(1024, 720)]
    [InlineData(1180, 760)]
    [InlineData(1366, 768)]
    [InlineData(1440, 900)]
    public void InASmallWindow_BothTracksKeepAWaveform_AndEveryRowStaysOneRow(double width, double height) => InStage(m =>
    {
        // Cues without a pad take a row of their own.
        for (int i = 0; i < 9; i++) m.Vm.Session.Cues.Add(new SLSKDONET.Models.OrbitCue { Name = "Memory", Timestamp = 10 + i * 9, SlotIndex = -1 });
        (m.S.Window.Width, m.S.Window.Height) = (width, height);
        m.Vm.IsBrowserOpen = true;
        try
        {
            m.Stage.Open();
            m.Settle(open: true);
            foreach (var tool in Enum.GetValues<CueForgeTool>())
            {
                m.Stage.Tool = tool;
                m.S.PumpUi(10);
                Assert.True(m.Own.Bounds.Height >= 64 && m.Other.Bounds.Height >= 64, $"{tool}: {m.Own.Bounds.Height} and {m.Other.Bounds.Height}");
            }
            m.Click("FirstOnlyButton");
            if (width < 1180) m.Vm.IsBrowserOpen = false; // with the list the toolbar needs a second row here
            m.S.PumpUi(10);
            Assert.True(m.Own.Bounds.Height >= 120, $"one track: {m.Own.Bounds.Height}");
            Assert.InRange(m.Page.FindControl<Border>("ToolbarBorder")!.Bounds.Height, 1, 48);
            Assert.InRange(m.Named("StageControls").Bounds.Height, 1, 40);
            foreach (var name in new[] { "MixBeforeButton", "MixAfterButton", "SaveMixButton", "AllCuesButton" }) m.AssertInside(m.Named(name), m.Page, name);
            // The side buttons use the room beside the middle, and never lie over it.
            var middle = m.Named("StageControls");
            Assert.True(m.Named("MixBeforeButton").Bounds.Right <= middle.Bounds.Left + 1 && middle.Bounds.Right <= m.Named("MixAfterButton").Bounds.Left + 1);
        }
        finally { m.Vm.IsBrowserOpen = false; }
    });

    [Fact]
    public void TheCueStrip_HasEveryCue_AndSaysWhichOnesToCheck() => InStage(m =>
    {
        m.Click("FirstOnlyButton");
        var session = m.Vm.Session;
        Assert.False(m.Named("LooseRow").IsVisible);
        session.AddCueAtCommand.Execute(20.0).Subscribe();
        session.AddCueAtCommand.Execute(60.0).Subscribe();
        var (first, second) = (session.Cues[0], session.Cues[1]);
        Assert.Equal(new[] { first, second }, session.HotCuePads.Take(2).Select(p => p.Cue));

        // Off its pad it moves to the row below, still selected, with the same button to click.
        session.SelectedCue = second;
        session.SetSelectedCueSlotCommand.Execute(-1).Subscribe();
        m.S.PumpUi(5);
        Assert.True(m.Named("LooseRow").IsEffectivelyVisible);
        var loose = session.LooseCues.Single();
        Assert.True(ReferenceEquals(second, loose.Cue) && loose.IsSelected && !session.HotCuePads[1].IsAssigned);
        session.SelectedCue = first;
        Assert.False(loose.IsSelected);
        var button = m.Named("LooseRow").GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.DataContext, loose));
        var at = button.TranslatePoint(new Point(10, 10), m.S.Window)!.Value;
        m.S.Window.MouseDown(at, MouseButton.Left);
        m.S.Window.MouseUp(at, MouseButton.Left);
        m.S.PumpUi(3);
        Assert.Same(second, session.SelectedCue);
        Assert.Same(loose, session.LooseCues.Single());

        // "check" is on what "Good, next track" would stop at.
        Assert.False(session.HotCuePads[0].NeedsCheck);
        (first.Source, first.Role, first.Confidence) = (CueSource.Auto, CueRole.Drop, 0.5);
        m.S.PumpUi(3);
        Assert.True(session.HotCuePads[0].NeedsCheck);
        Assert.Contains(m.Named("Pads").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "check" && t.IsEffectivelyVisible);
        first.Confidence = 0.95;
        Assert.False(session.HotCuePads[0].NeedsCheck);

        // F2 goes to the name box of this page.
        m.Page.Focus();
        m.S.PressKey(Key.F2);
        m.S.PumpUi(5);
        Assert.True(m.Page.FindControl<CueWorkbench>("Workbench")!.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "CueNameBox").IsFocused);
    });

    [Fact]
    public void TheCueList_IsNotCutOff_AndTheStripScrollsToTheSelectedCue() => InStage(m =>
    {
        m.Click("FirstOnlyButton");
        var session = m.Vm.Session;
        for (int i = 0; i < 12; i++) session.Cues.Add(new SLSKDONET.Models.OrbitCue { Name = "A memory cue " + i, Timestamp = 10 + i * 9, SlotIndex = -1 });
        m.S.PumpUi(10);

        var row = m.Named("LooseRow");
        foreach (var cue in new[] { session.Cues[^1], session.Cues[0] })
        {
            session.SelectedCue = cue;
            m.S.PumpUi(10);
            var button = row.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is HotCuePadInfo pad && ReferenceEquals(pad.Cue, cue));
            m.AssertInside(button, row, cue.Name);
        }

        var open = (Button)m.Named("AllCuesButton");
        open.Flyout!.ShowAt(open);
        m.S.PumpUi(10);
        var list = (CueListView)((Flyout)open.Flyout).Content!;
        var presenter = list.GetVisualAncestors().OfType<FlyoutPresenter>().First();
        Assert.True(presenter.Bounds.Width >= list.Bounds.Width && list.Bounds.Width >= 560, $"{list.Bounds.Width} in {presenter.Bounds.Width}");
        open.Flyout.Hide();
    });

    // ── Nothing of the classic page may be lost ───────────────────────────

    /// <summary>Classic controls that V2 has in another form: the classic text, and the V2 control that does it.</summary>
    private static readonly Dictionary<string, string> Replaced = new()
    {
        ["RadioButton: One track at a time: its cues, loops and grid"] = CueTools,
        ["RadioButton: Two tracks together: where one goes out and the next comes in"] = "RadioButton: Where the two tracks meet, the technique, its length and levels",
        ["Button: Previous transition (Page Up)"] = "Button: The mix from the track before into this one",
        ["Button: Next transition (Page Down)"] = "Button: The mix from this track into the next one",
        ["RadioButton: Beat grid and tempo repair"] = CueTools,
        ["Button: Layers: choose waveform overlays and vertical gain"] = "ToggleButton: Energy curve",
        ["CheckBox: Energy curve"] = "ToggleButton: Energy curve",
        ["CheckBox: Onset density"] = "ToggleButton: Onset density",
        ["CheckBox: Phrase sections"] = "ToggleButton: Phrase sections",
        ["CheckBox: Beat grid"] = "ToggleButton: Beat grid",
        ["CheckBox: Vocals lane"] = "ToggleButton: Show where the singing is, under the waveform",
        ["CheckBox: Lyrics lane"] = "ToggleButton: Show the lyrics under the waveform, in time. Right-click a line to put a cue on it.",
        ["RadioButton: The selected cue: name, colour, pad, role and nudge. Selecting a cue opens this tab."] = CueTools,
        ["RadioButton: What Generate and D place: detection profile and drop rules"] = "Button: Which cues go around a drop, and comparing the profiles",
        ["Button: Find the drops and place the cues around them by these rules. Your own cues are kept; Ctrl+Z undoes."]
            = "Button: Find the drops and place this track's cues again, by your rules. Your own cues are kept; Ctrl+Z undoes.",
        ["Button: More transition actions"] = "Button: More for this mix",
        ["ToggleButton: Name, type, pad, colour and loop of the cue you click, for both tracks. A click then no longer moves the mix point."] = "MenuItem: Cue details for both tracks",
        ["Button: Play from the lead-in before the mix-out, through the blend, into the incoming track"] = "Button: Hear this mix, as it is now (Ctrl+Space; Space while the mix is closed)",
        ["Button: Save cues to the library (Ctrl+S)"] = SaveMix,
        ["Button: Save mix-out, mix-in, length and blend for this pair. In-app MIX playback uses it."] = SaveMix,
        ["Button: Undo (Ctrl+Z)"] = UndoAll,
        ["Button: Undo the last mix-point change: overlay drag, nudge or cue pick (Ctrl+Z)"] = UndoAll,
        // Both lanes share one time scale, so one zoom is enough.
        ["Button: Center on the mix-in"] = "Button: Show the whole mix",
        ["Button: Center on the mix-out"] = "Button: Show the whole mix",
        ["Button: Zoom both decks in to the same level"] = ZoomIn,
        ["Button: Zoom both decks out to the same level"] = ZoomOut,
        ["Button: Zoom in (this deck), or use the mouse wheel over the waveform"] = ZoomIn,
        ["Button: Zoom out (this deck)"] = ZoomOut,
    };
    private const string CueTools = "RadioButton: This track's cues, loops, beat grid and what its waveform shows";
    private const string SaveMix = "Button: Save both tracks' cues and this mix (Ctrl+S saves without closing)";
    private const string UndoAll = "Button: Undo the last change to the mix, the cues or the grid (Ctrl+Z)";
    private const string ZoomIn = "Button: Zoom in (plus, or mouse wheel on the waveform)";
    private const string ZoomOut = "Button: Zoom out (minus, or mouse wheel on the waveform)";

    [Fact]
    public void EveryControlOfTheClassicPage_IsInV2() => InStage(m =>
    {
        var v2 = new HashSet<string>();
        m.Stage.Open();
        foreach (var tool in Enum.GetValues<CueForgeTool>())
        {
            m.Stage.Tool = tool;
            m.Settle(open: true);
            m.Collect(v2);
            if (tool == CueForgeTool.Cues) m.CollectOpened("RulesButton", v2);
            if (tool == CueForgeTool.Mix) { m.Stage.ShowsCueDetails = true; m.S.PumpUi(5); m.Collect(v2); m.Stage.ShowsCueDetails = false; }
        }
        // One track by itself has all of this track's tools too.
        m.Stage.Tool = CueForgeTool.Cues;
        m.S.PumpUi(5);
        var beside = new HashSet<string>();
        m.Collect(beside);
        m.Stage.ShowsOutgoingOnly = true;
        m.S.PumpUi(10);
        var alone = new HashSet<string>();
        m.Collect(alone);
        var hidden = beside.Except(alone).Where(c => !c.StartsWith("RadioButton: ") && c != "Button: Show the whole mix").ToList();
        Assert.True(hidden.Count == 0, "not in sight with one track: " + string.Join(", ", hidden));
        m.Stage.ShowsBoth = true;

        m.Page.FindControl<ToggleButton>("StageSwitch")!.IsChecked = false;
        m.S.PumpUi(10);
        var classic = new HashSet<string>();
        foreach (var tab in new Action[] { () => m.Vm.IsCueTab = true, () => m.Vm.IsGenerateTab = true, () => m.Vm.IsGridTab = true })
        {
            tab();
            m.S.PumpUi(5);
            m.Collect(classic);
        }
        m.Vm.IsCueTab = true;
        m.Vm.Transitions!.IsMixView = true;
        m.Until(() => m.Vm.Transitions.Inspector is { HasLoadedPair: true, Overlay: not null });
        m.S.PumpUi(10);
        m.Collect(classic);
        m.Vm.Transitions.Inspector!.IsCueEditMode = true;
        m.S.PumpUi(5);
        m.Collect(classic);
        m.Vm.Transitions.Inspector.IsCueEditMode = false;

        Assert.True(classic.Count > 100, $"only {classic.Count} controls found on the classic page");
        var lost = classic.Except(v2).Where(c => !(Replaced.TryGetValue(c, out var now) && v2.Contains(now))).OrderBy(c => c).ToList();
        if (Environment.GetEnvironmentVariable("ORBIT_INVENTORY") is { Length: > 0 } file)
            System.IO.File.WriteAllLines(file, classic.OrderBy(c => c).Select(c => v2.Contains(c) ? $"same | {c}" : Replaced.TryGetValue(c, out var now) ? $"now  | {c} -> {now}" : $"LOST | {c}"));
        Assert.True(lost.Count == 0, $"{lost.Count} of {classic.Count} classic controls are not in V2:\n" + string.Join("\n", lost));
    });

    private sealed record Stage2(HeadlessSession S, CueForgeViewModel Vm, CueForgePage Page, string Tag)
    {
        public CueForgeStageViewModel Stage => Vm.Stage!;
        public MixTransitionViewModel Editor => Stage.Editor!;
        public CueForgeWaveformControl Own => Page.FindControl<CueForgeWaveformControl>("Waveform")!;
        public CueForgeWaveformControl Other => Page.FindControl<MixDeckWaveform>("PartnerLane")!.FindControl<CueForgeWaveformControl>("Waveform")!;
        public TransitionOverlayControl Overlay => Page.FindControl<TransitionOverlayControl>("StageOverlay")!;
        public string Hash(int i) => $"stage-{Tag}-{i}";

        public double Top(Control c) => c.TranslatePoint(default, Page)!.Value.Y;
        public double TimeAt(CueForgeWaveformControl w, double x) => w.TimeAt(new Point(x, 0));
        public double X(CueForgeWaveformControl w, double seconds) => (seconds / w.TrackDuration - w.ScrollOffset) * w.ZoomLevel * w.Bounds.Width;
        public Point At(CueForgeWaveformControl w, double x, double y = 40) => w.TranslatePoint(new Point(x, y), S.Window)!.Value;
        public void Press(CueForgeWaveformControl w, double x) { S.Window.MouseDown(At(w, x), MouseButton.Left); S.PumpUi(2); S.Window.MouseUp(At(w, x), MouseButton.Left); S.PumpUi(3); }
        public void Drag(CueForgeWaveformControl w, double from, double to)
        {
            S.Window.MouseDown(At(w, from), MouseButton.Left);
            for (int i = 1; i <= 5; i++) { S.Window.MouseMove(At(w, from + (to - from) * i / 5), RawInputModifiers.LeftMouseButton); S.PumpUi(2); }
            S.Window.MouseUp(At(w, to), MouseButton.Left);
            S.PumpUi(3);
        }
        public void DragGrip(CueForgeWaveformControl w, double by)
        {
            double x = X(w, w.MeetSeconds!.Value), y = w.GripPoint.Y;
            S.Window.MouseDown(At(w, x, y), MouseButton.Left);
            for (int i = 1; i <= 5; i++) { S.Window.MouseMove(At(w, x + by * i / 5, y), RawInputModifiers.LeftMouseButton); S.PumpUi(2); }
            S.Window.MouseUp(At(w, x + by, y), MouseButton.Left);
            S.PumpUi(3);
        }
        public Control Named(string name) => Page.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);
        public void AssertInside(Control part, Control whole, string name)
        {
            var at = part.TranslatePoint(default, whole)!.Value;
            Assert.True(at.X >= -1 && at.Y >= -1 && at.X + part.Bounds.Width <= whole.Bounds.Width + 1 && at.Y + part.Bounds.Height <= whole.Bounds.Height + 1,
                $"{name} at {at}, {part.Bounds.Size} is not inside {whole.Bounds.Size}");
        }
        public void Click(string name)
        {
            var button = Page.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
            Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, name);
            var at = Reach(button, name);
            S.Window.MouseDown(at, MouseButton.Left);
            S.Window.MouseUp(at, MouseButton.Left);
            S.PumpUi(5);
        }
        /// <summary>The middle of a button, once the pointer finds the button there. The pointer only knows what has been
        /// drawn, and a busy computer draws late; what really lies over it stays there.</summary>
        public Point Reach(Control button, string name)
        {
            for (var i = 0; ; i++)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                S.PumpUi(2);
                var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), S.Window)!.Value;
                var over = (S.Window.InputHitTest(at) as Visual)?.GetSelfAndVisualAncestors().ToList();
                if (over?.Contains(button) == true) return at;
                Assert.True(i < 150, $"{name} at {at} lies under {string.Join(" < ", over?.Take(8).Select(v => $"{v.GetType().Name} {(v as Control)?.Name}") ?? [])}");
                System.Threading.Thread.Sleep(20);
            }
        }
        /// <summary>The meeting line, and a moment 10 s after it, are at the same x in both lanes.</summary>
        public void AssertLinked()
        {
            var mix = Editor.Overlay!;
            double own = Stage.IsAfter ? mix.OutgoingRate : mix.IncomingRate, other = Stage.IsAfter ? mix.IncomingRate : mix.OutgoingRate;
            double a = Stage.TrackMeetSeconds!.Value, b = Stage.Partner!.MeetSeconds!.Value;
            Assert.Equal(X(Own, a), X(Other, b), 0);
            Assert.Equal(X(Own, a + 10 * own), X(Other, b + 10 * other), 0);
        }
        public void Settle(bool open)
        {
            var stage = Page.FindControl<FoldingStage>("MixStage")!;
            Until(() => !stage.IsMoving && stage.IsOpen == open);
            S.PumpUi(5);
        }
        public void Until(Func<bool> done)
        {
            for (var i = 0; i < 150 && !done(); i++) { S.PumpUi(5); System.Threading.Thread.Sleep(20); }
            Assert.True(done());
        }

        /// <summary>What you can see and use now, by what it says: tooltip, name, else text. Menus included.</summary>
        public void Collect(HashSet<string> into)
        {
            foreach (var c in Page.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && IsUsable(c))) Add(c, into);
        }

        /// <summary>The same for what a button opens.</summary>
        public void CollectOpened(string button, HashSet<string> into)
        {
            var flyout = (Flyout)((Button)Named(button)).Flyout!;
            flyout.ShowAt(Named(button));
            S.PumpUi(10);
            foreach (var c in ((Control)flyout.Content!).GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && IsUsable(c))) Add(c, into);
            flyout.Hide();
            S.PumpUi(3);
        }

        private static bool IsUsable(Control c) =>
            c is Button or ComboBox or TextBox or Slider or NumericUpDown && c.TemplatedParent is null && c.FindAncestorOfType<ListBox>() is null;

        private static void Add(Control c, HashSet<string> into)
        {
            string? text = ToolTip.GetTip(c) as string ?? AutomationProperties.GetName(c) ?? (c as ContentControl)?.Content as string ?? (c as TextBox)?.Watermark;
            if (!string.IsNullOrWhiteSpace(text)) into.Add($"{c.GetType().Name}: {text}");
            var flyout = (c as Button)?.Flyout;
            if (flyout is MenuFlyout menu) foreach (var item in menu.Items.OfType<MenuItem>()) into.Add($"MenuItem: {item.Header}");
            else if (flyout is Flyout { Content: Control content })
                foreach (var inner in new[] { content }.Concat(Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(content).OfType<Control>()))
                    if (inner is CheckBox { Content: string box }) into.Add($"CheckBox: {box}");
                    else if (IsUsable(inner)) Add(inner, into);
        }
    }

    private static void InStage(Action<Stage2> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (width, height) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (1440, 900);
        var service = s.Provider.GetRequiredService<ILibraryService>();
        var tag = Guid.NewGuid().ToString("N")[..6];
        var created = service.CreateEmptyPlaylistAsync("Stage " + tag);
        s.WaitFor(created);
        var id = created.Result.Id;
        CueForgeViewModel? vm = null;
        bool moves = Motion.State.IsOn;
        Motion.Apply(reduceSetting: true); // the test window has no animation clock
        try
        {
            s.WaitFor(service.SavePlaylistTracksAsync(Enumerable.Range(1, 3).Select(i => new PlaylistTrack
            {
                Id = Guid.NewGuid(), PlaylistId = id, TrackNumber = i, SortOrder = i, TrackUniqueHash = $"stage-{tag}-{i}", Artist = "x", Title = $"Mix {i}",
                BPM = i == 3 ? 172 : 174, CanonicalDuration = 240_000, Status = TrackStatus.Downloaded, ResolvedFilePath = $"/none/stage{i}.flac",
            }).ToList()));
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);
            var page = (CueForgePage)s.MainVm.CurrentPage!;
            vm = (CueForgeViewModel)page.DataContext!;
            s.WaitFor(vm.LoadTrackAsync($"stage-{tag}-2", "Mix 2", "x"));
            vm.SetPlaylistContext(new PlaylistJob { Id = id, SourceTitle = "Stage" });
            var view = new Stage2(s, vm, page, tag);
            view.Until(() => vm.BrowserTracks.Count == 3 && vm.BrowserTracks[0].GlobalId == $"stage-{tag}-1");
            page.FindControl<ToggleButton>("StageSwitch")!.IsChecked = true; // the real switch in the header
            view.Until(() => view.Stage.HasPair && view.Editor.Overlay != null && vm.TrackDuration > 0);
            view.Settle(open: false);
            page.Focus();
            s.PumpUi(5);
            test(view);
        }
        finally
        {
            if (vm != null)
            {
                vm.Transitions!.AskToSave = null;
                vm.Transitions.IsCuesView = true;
                if (vm.Stage!.ShowsOneTrack) vm.Stage.ShowsBoth = true;
                vm.Stage.IsEnabled = false;
            }
            Motion.State.IsOn = moves; // as it was: later tests must not wait for animations
            s.PumpUi(10);
            s.WaitFor(service.DeletePlaylistJobAsync(id));
            (s.Window.Width, s.Window.Height) = (width, height);
            s.PumpUi(10);
            s.Reset();
        }
    });
}
