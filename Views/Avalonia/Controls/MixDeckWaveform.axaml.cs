using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>One track in Cue Forge's Mix view; the interaction is <see cref="CueForgeWaveformControl"/>'s.</summary>
public partial class MixDeckWaveform : UserControl
{
    // Only runs while the deck is on screen.
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    public static readonly StyledProperty<IBrush?> MixBrushProperty =
        AvaloniaProperty.Register<MixDeckWaveform, IBrush?>(nameof(MixBrush));
    /// <summary>Colour of the mix point and of the part that overlaps the other track.</summary>
    public IBrush? MixBrush { get => GetValue(MixBrushProperty); set => SetValue(MixBrushProperty, value); }

    public static readonly StyledProperty<IBrush?> MixFillProperty =
        AvaloniaProperty.Register<MixDeckWaveform, IBrush?>(nameof(MixFill));
    public IBrush? MixFill { get => GetValue(MixFillProperty); set => SetValue(MixFillProperty, value); }

    private MixDeckViewModel? Deck => DataContext as MixDeckViewModel;

    public MixDeckWaveform()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => { if (IsEffectivelyVisible) Deck?.Tick(); };
        Waveform.ScrubbingChanged += (_, scrubbing) => Deck?.SetScrubbing(scrubbing);
        Waveform.ContextRequested += OnContextRequested;
        AddHandler(PointerPressedEvent, (_, _) => Deck?.Activate(), RoutingStrategies.Tunnel);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MixBrushProperty) Waveform.MixBrush = MixBrush;
        else if (change.Property == MixFillProperty) Waveform.MixFill = MixFill;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Deck is not { TrackDuration: > 0 } deck) return;
        bool atPointer = e.TryGetPosition(Waveform, out var p);
        double t = atPointer ? Waveform.TimeAt(p) : deck.PlayPosition;
        BuildMenu(deck, t, atPointer ? Waveform.CueAt(p) : null).Open(Waveform);
        e.Handled = true;
    }

    /// <summary>The Cues view's menus (waveform and cue), plus the mix point.</summary>
    internal static ContextMenu BuildMenu(MixDeckViewModel deck, double t, SLSKDONET.Models.OrbitCue? cue)
    {
        var session = deck.Session;
        var menu = new ContextMenu();
        MenuItem Add(string header, Action action) { var item = CueForgePage.Item(header, action); menu.Items.Add(item); return item; }

        if (cue != null)
        {
            session.SelectedCue = cue;
            Add("Play from here", () => deck.PlayFrom(cue.Timestamp));
            if (deck.IsLinked) Add("Meet here", () => deck.TrackMovedCommand.Execute(cue.Timestamp).Subscribe());
            Add($"{deck.MixPointLabel} here", () => deck.MoveMixPointCommand.Execute(cue.Timestamp).Subscribe());
            Add("Move playhead here", () => deck.Seek(cue.Timestamp));
            menu.Items.Add(new Separator());
            Add("Rename…", () => deck.Rename(cue));
            menu.Items.Add(CueForgePage.ColourMenu(session, cue));
            menu.Items.Add(CueForgePage.PadMenu(session, cue));
            Add("Delete", () => session.DeleteCueCommand.Execute(cue).Subscribe());
            return menu;
        }
        string At(double s) => CueForgeGrid.FormatTime(s);
        double snapped = session.SnapTime(t);
        if (deck.IsLinked) Add($"Meet here ({At(snapped)})", () => deck.TrackMovedCommand.Execute(snapped).Subscribe());
        Add($"{deck.MixPointLabel} here ({At(snapped)})", () => deck.MoveMixPointCommand.Execute(snapped).Subscribe());
        menu.Items.Add(new Separator());
        Add($"Add cue here ({At(snapped)})", () => session.AddCueAtCommand.Execute(t).Subscribe());
        Add("Set Drop 1 here", () => session.SetNumberedDropAt(t, 1));
        Add("Set Drop 2 here", () => session.SetNumberedDropAt(t, 2));
        Add($"Intro ends here ({At(session.SnapSectionTime(t))})", () => session.SetIntroEndAtCommand.Execute(t).Subscribe());
        Add($"Outro starts here ({At(session.SnapSectionTime(t))})", () => session.SetOutroStartAtCommand.Execute(t).Subscribe());
        Add("Move playhead here", () => deck.Seek(t));
        menu.Items.Add(new Separator());
        var snap = new MenuItem { Header = "Snap to" };
        foreach (var resolution in CueEditorSession.SnapResolutions)
        {
            var r = resolution;
            var item = CueForgePage.Item(r, () => { session.SnapResolution = r; session.SnapToGrid = true; });
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = session.SnapToGrid && session.SnapResolution == r;
            snap.Items.Add(item);
        }
        var off = CueForgePage.Item("Off (Q)", () => session.SnapToGrid = false);
        off.ToggleType = MenuItemToggleType.Radio;
        off.IsChecked = !session.SnapToGrid;
        snap.Items.Add(off);
        menu.Items.Add(snap);
        return menu;
    }
}
