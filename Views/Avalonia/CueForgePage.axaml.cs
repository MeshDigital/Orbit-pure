using System;
using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia;

public partial class CueForgePage : UserControl
{
    private IDisposable? _trackSubscription;
    private IDisposable? _cueSelectionSubscription;
    private IDisposable? _dockSubscription;
    private CueForgeViewModel? _vm;
    private bool _usingTabs;
    private RowDefinition PreparationSplitterRow => WorkspaceGrid.RowDefinitions[3];
    private RowDefinition PreparationRow => WorkspaceGrid.RowDefinitions[4];

    public CueForgePage()
    {
        InitializeComponent();
        PreparationTabs.Items.Add(new TabItem { Header = "Hot cues & loops" });
        PreparationTabs.Items.Add(new TabItem { Header = "Cues" });
        PreparationTabs.Items.Add(new TabItem { Header = "Cue · Generate · Grid" });

        CueNameBox.KeyDown += OnCueNameKeyDown;
        CueNameBox.LostFocus += (_, _) => _vm?.Session.CommitCueName();
        Waveform.ScrubbingChanged += (_, scrubbing) => _vm?.SetScrubbing(scrubbing);
        Waveform.ContextRequested += OnWaveformContextRequested;
        WorkspaceGrid.SizeChanged += (_, _) => ApplyResponsiveLayout();
        HeaderMiddle.SizeChanged += (_, _) => FitHeader();
        TrackFacts.SizeChanged += (_, _) => FitHeader();
        ReturnButton.SizeChanged += (_, _) => FitHeader();
        LyricLane.ContextRequested += OnLyricContextRequested;
        LayersButton.Click += (_, _) => PreparationButton.Flyout?.Hide();
        PreparationButton.Click += (_, _) => LayersButton.Flyout?.Hide();
        // The height you drag to is remembered (also across restarts); a short window then shrinks
        // the dock below it, but never hides it.
        PreparationSplitter.DragCompleted += (_, _) =>
        {
            if (_vm != null && PreparationRow.Height.Value > 0) _vm.PreferredDockHeight = PreparationRow.Height.Value;
        };
        // Clicking anywhere that isn't a text field returns keyboard focus to the page, so the
        // shortcuts (Space, A, D, 1–8…) keep working after using a button or the waveform.
        AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public CueForgePage(CueForgeViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.Session.RenameRequested -= OnRenameRequested;
        _vm = DataContext as CueForgeViewModel;
        if (_vm != null) _vm.Session.RenameRequested += OnRenameRequested;
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _trackSubscription?.Dispose();
        _cueSelectionSubscription?.Dispose();
        _dockSubscription?.Dispose();
        if (_vm != null)
        {
            _trackSubscription = _vm.WhenAnyValue(x => x.TrackHash)
                .Skip(1)
                .Subscribe(_ => Dispatcher.UIThread.Post(() => Focus()));
            _cueSelectionSubscription = _vm.WhenAnyValue(x => x.Session.SelectedCue)
                .Subscribe(cue => Dispatcher.UIThread.Post(() => { if (cue != null) CueList.ScrollIntoView(cue); }));
            _dockSubscription = _vm.WhenAnyValue(x => x.IsPreparationDockOpen)
                .Subscribe(_ => ApplyDockVisibility());
        }
        // A stem model may have been downloaded, or lyrics turned on in Settings, since the page was last open.
        _vm?.RaiseVocalStatus();
        if (_vm?.HasTrackLoaded == true)
            Dispatcher.UIThread.Post(() => { if (!IsTextInputFocused()) Focus(); });
        _vm?.RaiseLyricsStatus();
        ApplyResponsiveLayout();
        // Opening the page shows the playing track; an explicit "open this track" from the Mix panel
        // or the Library keeps its own track for this visit (see KeepLoadedTrackForThisVisit).
        if (_vm != null) _ = _vm.OnViewActivatedAsync();
        Dispatcher.UIThread.Post(() => Focus());
    }

    protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _trackSubscription?.Dispose();
        _trackSubscription = null;
        _cueSelectionSubscription?.Dispose();
        _cueSelectionSubscription = null;
        _dockSubscription?.Dispose();
        _dockSubscription = null;
        // Leaving Cue Forge: stop loop audition, momentary preview, and hand the shared player back.
        _vm?.EndMomentaryCuePreview();
        _vm?.OnViewDeactivated();
    }

    private void ApplyResponsiveLayout()
    {
        bool compactToolbar = CueForgeResponsiveLayout.UseCompactToolbar(WorkspaceGrid.Bounds.Width);
        ToolbarBorder.Classes.Set("compact-toolbar", compactToolbar);
        ToolbarBorder.Classes.Set("tight-toolbar", CueForgeResponsiveLayout.UseTightToolbar(WorkspaceGrid.Bounds.Width));
        LayersButton.IsVisible = !compactToolbar;
        PreparationButton.IsVisible = !compactToolbar;
        DockToggleButton.IsVisible = !compactToolbar;
        ToolbarOverflowButton.IsVisible = compactToolbar;

        PreparationColumns.ColumnDefinitions[2].Width = new GridLength(CueForgeResponsiveLayout.InspectorWidth(WorkspaceGrid.Bounds.Width));

        bool tabs = CueForgeResponsiveLayout.UseTabs(WorkspaceGrid.Bounds.Width);
        if (tabs != _usingTabs)
        {
            _usingTabs = tabs;
            ReparentPreparationPanels();
        }

        ApplyDockVisibility();
    }

    /// <summary>One header row: the title gets what the facts leave (it trims, with the full name as tooltip), and
    /// "Back to…" is only its arrow when that leaves too little. Narrower than that, the facts wrap below.</summary>
    private void FitHeader()
    {
        double room = HeaderMiddle.Bounds.Width - TrackFacts.DesiredSize.Width;
        if (room <= 0 || TrackFacts.DesiredSize.Width <= 0) return;
        ReturnText.IsVisible = room >= CueForgeResponsiveLayout.HeaderRoomForReturnText;
        double back = ReturnButton.IsVisible ? (ReturnText.IsVisible ? 224 : 40) : 0;
        TitleStack.MaxWidth = CueForgeResponsiveLayout.TitleWidth(room - back - TitleStack.Margin.Right);
    }

    private void ReparentPreparationPanels()
    {
        if (_usingTabs)
        {
            PreparationColumns.Children.Clear();
            for (int i = 0; i < PreparationTabs.Items.Count; i++)
                ((TabItem)PreparationTabs.Items[i]!).Content = new[] { PadsPanel, CueListPanel, InspectorPanel }[i];
        }
        else
        {
            foreach (var item in PreparationTabs.Items) ((TabItem)item!).Content = null;
            PreparationColumns.Children.Add(PadsPanel);
            PreparationColumns.Children.Add(CueListPanel);
            PreparationColumns.Children.Add(InspectorPanel);
            Grid.SetColumn(PadsPanel, 0);
            Grid.SetColumn(CueListPanel, 1);
            Grid.SetColumn(InspectorPanel, 2);
        }
        ApplyDockVisibility();
    }

    private void ApplyDockVisibility()
    {
        bool open = _vm?.IsPreparationDockOpen == true;
        double chosen = _vm?.PreferredDockHeight ?? 0; // 0: never dragged, size to the window
        double height = chosen > 0 ? chosen : 272;
        if (open && WorkspaceGrid.Bounds.Height > 0)
        {
            // What's left for the waveform and the dock: the dock gets its preferred height when the
            // waveform keeps a usable minimum, else it shrinks, down to its own minimum.
            double room = WorkspaceGrid.Bounds.Height
                - WorkspaceGrid.RowDefinitions[0].ActualHeight
                - WorkspaceGrid.RowDefinitions[1].ActualHeight
                - 18; // the waveform's vertical margins + the splitter.
            if (chosen <= 0) height = CueForgeResponsiveLayout.AutoDockHeight(room, _usingTabs);
            height = CueForgeResponsiveLayout.DockHeight(room, height);
        }
        PreparationRow.Height = open ? new GridLength(height) : new GridLength(0);
        PreparationSplitterRow.Height = open ? new GridLength(6) : new GridLength(0);
        PreparationColumns.IsVisible = open && !_usingTabs;
        PreparationTabs.IsVisible = open && _usingTabs;
    }

    private void OnOverflowLayersClick(object? sender, RoutedEventArgs e)
    {
        PreparationButton.Flyout?.Hide();
        LayersButton.Flyout?.ShowAt(ToolbarOverflowButton);
    }

    private void OnOverflowPreparationClick(object? sender, RoutedEventArgs e)
    {
        LayersButton.Flyout?.Hide();
        PreparationButton.Flyout?.ShowAt(ToolbarOverflowButton);
    }

    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Interactive controls keep their focus. Pulling focus back to the page on PointerPressed
        // can close a Button flyout before its layers, preparation actions or checkboxes are used.
        if (e.Source is global::Avalonia.Visual v &&
            (v.FindAncestorOfType<TextBox>(includeSelf: true) != null ||
             v.FindAncestorOfType<Button>(includeSelf: true) != null ||
             v.FindAncestorOfType<CheckBox>(includeSelf: true) != null ||
             v.FindAncestorOfType<ComboBox>(includeSelf: true) != null ||
             v.FindAncestorOfType<Slider>(includeSelf: true) != null ||
             v.FindAncestorOfType<global::Avalonia.Controls.Primitives.ScrollBar>(includeSelf: true) != null ||
             v.FindAncestorOfType<TabItem>(includeSelf: true) != null)) return;
        Dispatcher.UIThread.Post(() => { if (!IsTextInputFocused()) Focus(); });
    }

    private bool IsTextInputFocused() =>
        TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;

    // ── Keyboard ───────────────────────────────────────────────────────────

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _vm is not { } vm) return;
        // Typing in a text field (cue name, filter) must never trigger editing shortcuts.
        if (e.Source is TextBox || IsTextInputFocused()) return;
        if (!vm.HasTrackLoaded) return;

        var mods = e.KeyModifiers;
        bool none = mods == KeyModifiers.None;
        bool shift = mods == KeyModifiers.Shift;
        bool ctrl = mods == KeyModifiers.Control;
        bool alt = mods == KeyModifiers.Alt;
        bool handled = true;

        int pad = PadIndex(e.Key);
        if (pad >= 0 && none)
        {
            vm.BeginMomentaryPadPreview(vm.Session.HotCuePads[pad]);
        }
        else if ((e.Key is Key.D1 or Key.NumPad1 or Key.D2 or Key.NumPad2) && shift)
        {
            vm.Session.SetNumberedDropAtPlayheadCommand.Execute(e.Key is Key.D1 or Key.NumPad1 ? 1 : 2).Subscribe();
        }
        else switch (e.Key)
        {
            case Key.Space when none:
                if (!vm.Session.StopPrelisten())
                    vm.PlayPauseCommand.Execute().Subscribe();
                break;
            case Key.Left or Key.Right when vm.Session.SelectedCue != null && (none || shift || ctrl):
                string sign = e.Key == Key.Left ? "-" : "+";
                string unit = ctrl ? "fine" : shift ? "bar" : "beat";
                vm.Session.NudgeCueCommand.Execute(sign + unit).Subscribe();
                break;
            case Key.Up when none:
            case Key.Left when none:
                vm.PreviousCueCommand.Execute().Subscribe();
                break;
            case Key.Down when none:
            case Key.Right when none:
                vm.NextCueCommand.Execute().Subscribe();
                break;
            case Key.I when shift:
                vm.Session.SetIntroEndAtPlayheadCommand.Execute().Subscribe();
                break;
            case Key.O when shift:
                vm.Session.SetOutroStartAtPlayheadCommand.Execute().Subscribe();
                break;
            case Key.C when none:
                vm.BeginMomentaryCuePreview();
                break;
            case Key.V when none:
                vm.NextVocalCommand.Execute().Subscribe();
                break;
            case Key.V when shift:
                vm.PreviousVocalCommand.Execute().Subscribe();
                break;
            case Key.A when none:
                vm.Session.AddCueAtPlayheadCommand.Execute().Subscribe();
                break;
            case Key.D when none:
                vm.Session.SetDropAtPlayheadCommand.Execute().Subscribe();
                break;
            case Key.I when none:
                vm.Session.SetLoopInCommand.Execute().Subscribe();
                break;
            case Key.O when none:
                vm.Session.SetLoopOutCommand.Execute().Subscribe();
                break;
            case Key.OemOpenBrackets when none:
                vm.BeatJumpCommand.Execute(-1).Subscribe();
                break;
            case Key.OemCloseBrackets when none:
                vm.BeatJumpCommand.Execute(1).Subscribe();
                break;
            case Key.OemOpenBrackets when shift:
                vm.SlipGridFineCommand.Execute("-").Subscribe();
                break;
            case Key.OemCloseBrackets when shift:
                vm.SlipGridFineCommand.Execute("+").Subscribe();
                break;
            case Key.Left when alt:
            case Key.PageUp when none:
                vm.PreviousTrackCommand.Execute().Subscribe();
                break;
            case Key.Right when alt:
            case Key.PageDown when none:
                vm.NextTrackCommand.Execute().Subscribe();
                break;
            case Key.Q when none:
                vm.Session.SnapToGrid = !vm.Session.SnapToGrid;
                break;
            case Key.L when none:
                vm.Session.SetQuickLoopCommand.Execute(4).Subscribe();
                break;
            case Key.OemComma when none:
                vm.Session.LoopHalfCommand.Execute().Subscribe();
                break;
            case Key.OemPeriod when none:
                vm.Session.LoopDoubleCommand.Execute().Subscribe();
                break;
            case Key.B when none:
                vm.SetDownbeatAtPlayheadCommand.Execute().Subscribe();
                break;
            case Key.M when none:
                vm.MetronomeEnabled = !vm.MetronomeEnabled;
                break;
            case Key.T when none:
                vm.TapTempoCommand.Execute().Subscribe();
                break;
            case Key.F when none:
                vm.FollowPlayhead = !vm.FollowPlayhead;
                break;
            case Key.OemPlus or Key.Add when none || shift:
                vm.ZoomInCommand.Execute().Subscribe();
                break;
            case Key.OemMinus or Key.Subtract when none:
                vm.ZoomOutCommand.Execute().Subscribe();
                break;
            case Key.Delete or Key.Back when none && vm.Session.SelectedCue != null:
                vm.Session.DeleteSelectedCueCommand.Execute().Subscribe();
                break;
            case Key.Enter when none && vm.Session.SelectedCue != null:
                vm.AuditionCueCommand.Execute(vm.Session.SelectedCue).Subscribe();
                break;
            case Key.F2 when none && vm.Session.SelectedCue != null:
                vm.Session.RequestRename(vm.Session.SelectedCue);
                break;
            case Key.Escape when none:
                vm.Session.SelectedCue = null;
                break;
            case Key.S when ctrl:
                vm.Session.SaveCommand.Execute().Subscribe();
                break;
            case Key.Z when ctrl:
                vm.Session.UndoCommand.Execute().Subscribe();
                break;
            case Key.Y when ctrl:
                vm.Session.RedoCommand.Execute().Subscribe();
                break;
            default:
                handled = false;
                break;
        }
        if (handled) e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_vm is not { } vm || !vm.IsMomentaryCuePreview) return;
        if (e.Key == Key.C || PadIndex(e.Key) >= 0)
        {
            vm.EndMomentaryCuePreview();
            e.Handled = true;
        }
    }

    private static int PadIndex(Key key) => key switch
    {
        >= Key.D1 and <= Key.D8 => key - Key.D1,
        >= Key.NumPad1 and <= Key.NumPad8 => key - Key.NumPad1,
        _ => -1,
    };

    // ── Rename ─────────────────────────────────────────────────────────────

    private void OnRenameRequested(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        CueNameBox.Focus();
        CueNameBox.SelectAll();
    }, DispatcherPriority.Background);

    private void OnCueNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        if (e.Key == Key.Enter)
        {
            _vm.Session.CommitCueName();
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _vm.Session.RevertCueName();
            Focus();
            e.Handled = true;
        }
    }

    // ── Track picker ───────────────────────────────────────────────────────

    private void OnPickTrackClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.IsBrowserOpen = true;
    }

    // ── Context menus (built here so every item talks to the view model directly) ──────

    private void OnPadContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || sender is not Control { DataContext: HotCuePadInfo pad } target) return;
        var menu = new ContextMenu();
        if (pad.Cue is { } cue)
        {
            menu.Items.Add(Item("Play from here", () => vm.Session.TriggerPadCommand.Execute(pad).Subscribe()));
            menu.Items.Add(Item("Rename…", () => vm.Session.RequestRename(cue)));
            menu.Items.Add(ColourMenu(vm, cue));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Clear pad (keep as memory cue)", () => vm.Session.ClearPadCommand.Execute(pad).Subscribe()));
            menu.Items.Add(Item("Delete cue", () => vm.Session.DeleteCueCommand.Execute(cue).Subscribe()));
        }
        else
        {
            menu.Items.Add(Item($"Set hot cue {pad.PadLabel} at playhead", () => vm.Session.TriggerPadCommand.Execute(pad).Subscribe()));
        }
        menu.Open(target);
        e.Handled = true;
    }

    private void OnCueRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || sender is not Control { DataContext: OrbitCue cue } target) return;
        vm.Session.SelectedCue = cue;
        var menu = new ContextMenu();
        menu.Items.Add(Item("Audition", () => vm.AuditionCueCommand.Execute(cue).Subscribe()));
        menu.Items.Add(Item("Move playhead here", () => vm.SeekPlayheadCommand.Execute(cue.Timestamp).Subscribe()));
        menu.Items.Add(Item("Rename…", () => vm.Session.RequestRename(cue)));
        menu.Items.Add(ColourMenu(vm, cue));
        var slots = new MenuItem { Header = cue.IsLoop ? "Hot loop pad" : "Pad" };
        foreach (var option in CueEditorSession.CueSlotOptions)
        {
            var o = option;
            slots.Items.Add(Item(o.Label, () => { vm.Session.SelectedCue = cue; vm.Session.SetSelectedCueSlotCommand.Execute(o.Value).Subscribe(); }));
        }
        menu.Items.Add(slots);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Delete", () => vm.Session.DeleteCueCommand.Execute(cue).Subscribe()));
        menu.Open(target);
        e.Handled = true;
    }

    private void OnCueRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is { } vm && sender is Control { DataContext: OrbitCue cue })
            vm.SeekPlayheadCommand.Execute(cue.Timestamp).Subscribe();
    }

    private void OnWaveformContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || !vm.HasTrackLoaded) return;
        double t = e.TryGetPosition(Waveform, out var p) ? Waveform.TimeAt(p) : vm.CurrentPlayPosition;
        if (e.TryGetPosition(Waveform, out var sp) && Waveform.IsInPhraseStrip(sp) && vm.PhraseSegments.Count > 0)
        {
            OpenPhraseMenu(vm, t);
            e.Handled = true;
            return;
        }
        var menu = new ContextMenu();
        menu.Items.Add(Item($"Add cue here ({CueForgeGrid.FormatTime(vm.Session.SnapTime(t))})", () => vm.Session.AddCueAtCommand.Execute(t).Subscribe()));
        menu.Items.Add(Item("Set Drop 1 here", () => vm.Session.SetNumberedDropAt(t, 1)));
        menu.Items.Add(Item("Set Drop 2 here", () => vm.Session.SetNumberedDropAt(t, 2)));
        menu.Items.Add(Item($"Intro ends here ({CueForgeGrid.FormatTime(vm.Session.SnapSectionTime(t))})", () => vm.Session.SetIntroEndAtCommand.Execute(t).Subscribe()));
        menu.Items.Add(Item($"Outro starts here ({CueForgeGrid.FormatTime(vm.Session.SnapSectionTime(t))})", () => vm.Session.SetOutroStartAtCommand.Execute(t).Subscribe()));
        menu.Items.Add(Item("Move playhead here", () => vm.SeekPlayheadCommand.Execute(t).Subscribe()));
        menu.Open(Waveform);
        e.Handled = true;
    }

    private void OnLyricContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || !e.TryGetPosition(LyricLane, out var p) || LyricLane.LineAt(p) is not { } line) return;
        var menu = new ContextMenu();
        menu.Items.Add(Item("Add memory cue on this line", () => vm.Session.AddLyricCue(line.Seconds, line.Text)));
        menu.Items.Add(Item("Set Drop 1 here", () => vm.Session.SetNumberedDropAt(line.Seconds, 1)));
        menu.Items.Add(Item("Set Drop 2 here", () => vm.Session.SetNumberedDropAt(line.Seconds, 2)));
        menu.Items.Add(Item("Move playhead here", () => vm.SeekPlayheadCommand.Execute(line.Seconds).Subscribe()));
        menu.Open(LyricLane);
        e.Handled = true;
    }

    /// <summary>Phrase-strip actions (#225): the phrase under the pointer is selected first.</summary>
    private void OpenPhraseMenu(CueForgeViewModel vm, double t)
    {
        vm.SelectPhraseAt(t);
        var menu = new ContextMenu();
        if (vm.HasSelectedPhrase)
            menu.Items.Add(new MenuItem { Header = vm.SelectedPhraseDisplay, IsEnabled = false });

        var types = new MenuItem { Header = "Set type", IsEnabled = vm.HasSelectedPhrase };
        foreach (var type in CueForgeViewModel.PhraseTypeOptions)
        {
            var ty = type;
            types.Items.Add(Item(ty, () => vm.SetPhraseTypeCommand.Execute(ty).Subscribe()));
        }
        menu.Items.Add(types);
        menu.Items.Add(Item($"Split at playhead ({CueForgeGrid.FormatTime(vm.CurrentPlayPosition)})", () => vm.SplitPhraseAtPlayheadCommand.Execute().Subscribe()));
        var merge = Item("Merge with next phrase", () => vm.MergePhraseWithNextCommand.Execute().Subscribe());
        merge.IsEnabled = vm.HasSelectedPhrase && vm.SelectedPhraseIndex + 1 < vm.PhraseSegments.Count;
        menu.Items.Add(merge);

        var snap = new MenuItem { Header = "Boundary snap" };
        foreach (var bars in CueForgeViewModel.PhraseSnapOptions)
        {
            var b = bars;
            var item = Item(b == 1 ? "1 bar" : $"{b} bars", () => vm.PhraseSnapBars = b);
            item.ToggleType = MenuItemToggleType.Radio;
            item.IsChecked = vm.PhraseSnapBars == b;
            snap.Items.Add(item);
        }
        menu.Items.Add(snap);

        if (vm.HasUserPhrases)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Reset to the analysed phrases", () => vm.ResetPhrasesCommand.Execute().Subscribe()));
        }
        menu.Open(Waveform);
    }

    private static MenuItem ColourMenu(CueForgeViewModel vm, OrbitCue cue)
    {
        var colours = new MenuItem { Header = "Colour" };
        foreach (var hex in CueEditorSession.CueColorSwatches)
        {
            var h = hex;
            var swatch = new Border
            {
                Width = 14, Height = 14, CornerRadius = new global::Avalonia.CornerRadius(2),
                Background = new SolidColorBrush(Color.Parse(h)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            colours.Items.Add(new MenuItem
            {
                Header = h,
                Icon = swatch,
                Command = ReactiveCommand.Create(() =>
                {
                    vm.Session.SelectedCue = cue;
                    vm.Session.SetSelectedCueColorCommand.Execute(h).Subscribe();
                }),
            });
        }
        return colours;
    }

    private static MenuItem Item(string header, Action action) =>
        new() { Header = header, Command = ReactiveCommand.Create(action) };
}
