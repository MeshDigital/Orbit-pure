using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.VisualTree;
using SLSKDONET.Models;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>UI uplift U6 in the real main window: one switch stills everything, and nothing moves while idle.</summary>
[Collection("HeadlessMainWindow")]
public sealed class MotionHeadlessTests
{
    [Fact]
    public void ReduceMotion_StillsEverything_AndOffBringsItBack() => WithMotion(s =>
    {
        var host = s.Window.FindControl<TransitioningContentControl>("PageHost")!;
        var button = s.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NavLibrary");
        var sidebar = s.Window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("nav-sidebar"));
        Assert.IsType<PageEnterTransition>(host.PageTransition);
        Assert.NotEmpty(button.Transitions!);
        Assert.NotEmpty(sidebar.Transitions!);

        Use(s, reduced: true);
        Assert.Null(host.PageTransition);
        var moving = s.Window.GetVisualDescendants().OfType<Control>()
            .Where(c => c.IsEffectivelyVisible)
            .Where(c => c is Button or TextBox || c.Classes.Contains("fade") || c.Classes.Contains("nav-sidebar") || c.Classes.Contains("mix-stage"))
            .Where(c => c.Transitions is { Count: > 0 }).Select(c => $"{c.GetType().Name} {c.Name}").ToArray();
        Assert.Empty(moving);
        var maximize = s.Window.FindControl<Button>("MaximizeButton")!;
        var buttons = s.Window.FindControl<StackPanel>("CaptionButtons")!;
        var shown = buttons.IsVisible;
        buttons.IsVisible = true;
        s.PumpUi(5);
        Assert.True(maximize.Transitions is not { Count: > 0 });
        buttons.IsVisible = shown;

        Use(s, reduced: false);
        Assert.IsType<PageEnterTransition>(host.PageTransition);
        Assert.NotEmpty(button.Transitions!);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuickPageChanges_EndOnAFullyVisiblePage(bool reduced) => WithMotion(s =>
    {
        Use(s, reduced);
        // Faster than the transition, and back to pages already shown: a cancelled one must leave nothing faded.
        foreach (var go in new[] { s.MainVm.NavigateHomeCommand, s.MainVm.NavigateLibraryCommand, s.MainVm.NavigateSearchCommand, s.MainVm.NavigateLibraryCommand })
        {
            go.Execute(null);
            s.PumpUi(1);
        }
        Wait(s, 500);
        Assert.Equal(PageType.Library, s.MainVm.CurrentPageType);
        var page = (Control)s.MainVm.CurrentPage!;
        Assert.True(page.IsEffectivelyVisible);
        foreach (var visual in page.GetSelfAndVisualAncestors())
        {
            Assert.Equal(1, visual.Opacity);
            Assert.True(visual.RenderTransform is null || visual.RenderTransform.Value.IsIdentity, visual.GetType().Name);
        }
    });

    [Fact]
    public void Switching_KeepsTheOpenSettingsTab() => WithMotion(s =>
    {
        s.MainVm.NavigateSettingsCommand.Execute(null);
        Wait(s, 400);
        var tabs = ((Control)s.MainVm.CurrentPage!).GetVisualDescendants().OfType<TabControl>().First(t => t.Classes.Contains("tabs-side"));
        tabs.SelectedIndex = tabs.ItemCount - 1;
        s.PumpUi(5);
        foreach (var reduced in new[] { true, false })
        {
            Use(s, reduced);
            Assert.Equal(tabs.ItemCount - 1, tabs.SelectedIndex);
            Assert.True(tabs.IsAttachedToVisualTree());
        }
    });

    [Fact]
    public void NothingMovesWhileIdle() => WithMotion(s =>
    {
        Use(s, reduced: false);
        s.MainVm.NavigateLibraryCommand.Execute(null);
        Wait(s, 800);
        var moved = new List<string>();
        void Note(AvaloniaPropertyChangedEventArgs e) => moved.Add($"{e.Sender.GetType().Name} {(e.Sender as Control)?.Name} {e.Property.Name}");
        using (Visual.OpacityProperty.Changed.Subscribe(new Observer(Note)))
        using (Visual.RenderTransformProperty.Changed.Subscribe(new Observer(Note)))
            Wait(s, 700);
        Assert.Empty(moved.Distinct());
    });

    [Fact]
    public void BusyDot_PulsesOnlyWhileVisible_AndNotWhenReduced() => WithMotion(s =>
    {
        var dot = new Ellipse { Width = 8, Height = 8 };
        dot.Classes.Add("pulse_amber");
        var parent = new Border { Child = dot };
        var window = new Window { Width = 100, Height = 100, Content = parent };
        window.Show();
        int Changes()
        {
            var n = 0;
            using (dot.GetObservable(Visual.OpacityProperty).Subscribe(new Observer<double>(_ => n++))) Wait(s, 300);
            return n;
        }
        try
        {
            Use(s, reduced: false);
            Assert.True(Changes() > 2);
            dot.IsVisible = false;
            Wait(s, 50);
            Assert.Equal(1, Changes()); // the current value only
            dot.IsVisible = true;
            parent.IsVisible = false;
            Wait(s, 50);
            Assert.Equal(1, Changes());
            parent.IsVisible = true;
            Assert.True(Changes() > 2);
            Use(s, reduced: true);
            Assert.Equal(1, Changes()); // stopped while it was running
            Assert.Equal(1, dot.Opacity);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixWaveforms_PartUnderTheMouse_AndCloseBehindIt(bool reduced) => WithMotion(s =>
    {
        var overlay = new SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl { Height = 80, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        overlay.Classes.Add("splits-on-hover");
        var window = new Window { Width = 400, Height = 200, Content = overlay };
        window.Show();
        try
        {
            Use(s, reduced);
            Wait(s, 100);
            bool between = false, past = false;
            using var _ = overlay.GetPropertyChangedObservable(SLSKDONET.Views.Avalonia.Controls.TransitionOverlayControl.SplitProperty)
                .Subscribe(new Observer(_ => { between |= overlay.Split is > 0.05 and < 0.95; past |= overlay.Split is < 0 or > 1; }));
            Assert.Equal(0, overlay.Split);
            MoveTo(40, 1);
            MoveTo(180, 0);
            Assert.Equal(!reduced, between); // slides, or switches at once
            Assert.False(past); // the same there and back: no bounce that pushes them through each other
        }
        finally { window.Close(); }

        void MoveTo(double y, double split)
        {
            window.MouseMove(new Point(200, y), Avalonia.Input.RawInputModifiers.None);
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 5000 && overlay.Split != split;) Wait(s, 20);
            Assert.Equal(split, overlay.Split);
        }
    });

    private static void Use(HeadlessSession s, bool reduced)
    {
        Motion.State.IsOn = !reduced;
        s.PumpUi(5);
    }

    private static void Wait(HeadlessSession s, int milliseconds)
    {
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds;)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            s.PumpUi(1);
        }
    }

    // Set directly, so the tests say the same on a PC where Windows' own animations are off.
    private static void WithMotion(Action<HeadlessSession> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var host = s.Window.FindControl<TransitioningContentControl>("PageHost")!;
        host.ClearValue(TransitioningContentControl.PageTransitionProperty); // the test host sets it to none
        Use(s, reduced: false);
        try { test(s); }
        finally
        {
            Use(s, reduced: false);
            host.PageTransition = null;
            s.Reset();
        }
    });

    private sealed class Observer(Action<AvaloniaPropertyChangedEventArgs> next) : IObserver<AvaloniaPropertyChangedEventArgs>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(AvaloniaPropertyChangedEventArgs value) => next(value);
    }

    private sealed class Observer<T>(Action<T> next) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => next(value);
    }
}
