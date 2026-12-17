using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using SLSKDONET.Views.Avalonia;

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Views.Avalonia.Controls;

public partial class LibraryPlaylistTrackSurface : UserControl
{
    private int _selectionAnchorIndex = -1;
    private int _focusedIndex = -1;
    private InsertBetweenRowControl? _activeMagneticGap;
    private TrackListViewModel? _boundVm;
    private INotifyCollectionChanged? _boundFilteredCollection;

    // Drag-initiation state: a track row press becomes a drag once the pointer moves past the
    // threshold, so it can be dropped onto a playlist in the sidebar or the player queue.
    private Point? _dragStartPoint;
    private PlaylistTrackViewModel? _dragCandidateTrack;

    public LibraryPlaylistTrackSurface()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        // The surface's width decides which optional columns fit (TrackListColumnLayout). Only while
        // visible: it shares the VM with TrackListView, and whichever one is shown owns the width.
        SizeChanged += (_, e) =>
        {
            if (IsVisible && e.NewSize.Width > 0 && DataContext is TrackListViewModel vm) vm.ListWidth = e.NewSize.Width;
        };
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Focus();

        if (DataContext is not TrackListViewModel vm)
            return;

        if (!TryResolveGapContextRequest(e.Source, out var request, out var gapControl))
            return;

        if (request.FromTrack.IsPlaceholder)
            return;

        var focusIndex = vm.FilteredTracks.IndexOf(request.FromTrack);
        if (focusIndex < 0)
            return;

        _selectionAnchorIndex = focusIndex;
        _focusedIndex = focusIndex;
        ApplySelectionSet(vm, new[] { request.FromTrack });
        SetMagneticGap(gapControl);
    }

    private void OnRootPointerExited(object? sender, PointerEventArgs e)
    {
        SetMagneticGap(null);

        // Mouse left the library surface — stop any active hover-preview
        if (DataContext is TrackListViewModel vm)
            vm.StopPreview();
    }

    private void OnTrackRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.Source is Control source && source.GetSelfAndVisualAncestors().OfType<Button>().Any())
            return;

        if (DataContext is not TrackListViewModel vm || sender is not Border row || row.DataContext is not PlaylistTrackViewModel track)
            return;

        if (track.IsPlaceholder)
            return;

        var index = vm.FilteredTracks.IndexOf(track);
        if (index < 0)
            return;

        _dragStartPoint = e.GetPosition(this);
        _dragCandidateTrack = track;

        ApplyPointerSelection(vm, index, e.KeyModifiers);
        _focusedIndex = index;
        UpdateFocusedRowVisual(vm);
        RefreshInsertGapStates(vm);
        Focus();
        e.Handled = true;
    }

    private void OnTrackRowPointerEntered(object? sender, PointerEventArgs e)
    {
        // Trigger hover-preview for downloaded tracks (debounced inside the service)
        if (DataContext is TrackListViewModel vm && sender is Border row && row.DataContext is PlaylistTrackViewModel track && !track.IsPlaceholder)
            vm.PreviewTrack(track);

        OnTrackRowPointerMoved(sender, e);
    }

    private async void OnTrackRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is not TrackListViewModel vm || sender is not Border row || row.DataContext is not PlaylistTrackViewModel track)
            return;

        if (track.IsPlaceholder)
            return;

        if (_dragStartPoint.HasValue && ReferenceEquals(_dragCandidateTrack, track))
        {
            var current = e.GetCurrentPoint(this);
            if (!current.Properties.IsLeftButtonPressed)
            {
                _dragStartPoint = null;
                _dragCandidateTrack = null;
            }
            else
            {
                var diff = current.Position - _dragStartPoint.Value;
                if (Math.Abs(diff.X) > 5 || Math.Abs(diff.Y) > 5)
                {
                    _dragStartPoint = null;
                    _dragCandidateTrack = null;

                    if (!string.IsNullOrEmpty(track.GlobalId))
                    {
                        var data = new DataObject();
                        data.Set(DragContext.LibraryTrackFormat, track.GlobalId);
                        await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
                    }

                    return;
                }
            }
        }

        RefreshInsertGapStates(vm);

        var index = vm.FilteredTracks.IndexOf(track);
        if (index < 0)
            return;

        var y = e.GetPosition(row).Y;
        var targetAnchorIndex = y < row.Bounds.Height * 0.5 ? index - 1 : index;
        var targetGap = ResolveGapByAnchorIndex(vm, targetAnchorIndex);
        SetMagneticGap(targetGap);
    }

    private void OnTrackRowPointerExited(object? sender, PointerEventArgs e)
    {
        // Keep current magnetic state until another row/gap claims hover.
        _dragStartPoint = null;
        _dragCandidateTrack = null;
    }

    private void OnInsertGapPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is InsertBetweenRowControl gap)
            SetMagneticGap(gap);
    }

    private void OnInsertGapPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is InsertBetweenRowControl gap)
            SetMagneticGap(gap);
    }

    private void OnInsertGapPointerExited(object? sender, PointerEventArgs e)
    {
        // Keep current magnetic state while moving between row and gap; root exit clears stale state.
    }

    private void OnTrackScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (DataContext is TrackListViewModel vm)
        {
            if (sender is ScrollViewer scroller) vm.OnListScrolled(scroller.Offset.Y);
            RefreshInsertGapStates(vm);
        }
    }

    private void OnTrackColumnResizeDelta(object? sender, VectorEventArgs e)
    {
        if (DataContext is TrackListViewModel vm && sender is Control { Tag: string column })
            vm.ResizeColumn(column, e.Vector.X);
    }

    private void OnTrackColumnResizeCompleted(object? sender, VectorEventArgs e)
    {
        if (DataContext is TrackListViewModel vm) vm.SaveViewStateNow();
    }

    private void OnRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not TrackListViewModel vm || vm.FilteredTracks.Count == 0)
            return;

        var currentIndex = _focusedIndex >= 0 ? _focusedIndex : ResolveLeadSelectionIndex(vm);
        if (currentIndex < 0)
            currentIndex = 0;

        var targetIndex = currentIndex;
        switch (e.Key)
        {
            case Key.Up:
                targetIndex = currentIndex - 1;
                break;
            case Key.Down:
                targetIndex = currentIndex + 1;
                break;
            case Key.PageUp:
                targetIndex = currentIndex - 10;
                break;
            case Key.PageDown:
                targetIndex = currentIndex + 10;
                break;
            case Key.Home:
                targetIndex = 0;
                break;
            case Key.End:
                targetIndex = vm.FilteredTracks.Count - 1;
                break;
            case Key.Enter:
                ExecuteLeadTrackPrimaryAction(vm);
                e.Handled = true;
                return;
            case Key.Space when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                ExecuteFocusedSpaceAction(vm, e.KeyModifiers);
                e.Handled = true;
                return;
            default:
                return;
        }

        targetIndex = Clamp(targetIndex, 0, vm.FilteredTracks.Count - 1);
        ApplyKeyboardSelection(vm, targetIndex, e.KeyModifiers);
        _focusedIndex = targetIndex;
        UpdateFocusedRowVisual(vm);
        RefreshInsertGapStates(vm);
        e.Handled = true;
    }

    private void ApplyPointerSelection(TrackListViewModel vm, int index, KeyModifiers modifiers)
    {
        var candidate = vm.FilteredTracks[index];
        if (candidate.IsPlaceholder)
            return;

        if ((modifiers & KeyModifiers.Shift) == KeyModifiers.Shift && _selectionAnchorIndex >= 0)
        {
            SetRangeSelection(vm, _selectionAnchorIndex, index);
            return;
        }

        if ((modifiers & KeyModifiers.Control) == KeyModifiers.Control)
        {
            var next = vm.SelectedTracks.ToList();
            if (next.Contains(candidate))
                next.Remove(candidate);
            else
                next.Add(candidate);

            _selectionAnchorIndex = index;
            ApplySelectionSet(vm, next);
            return;
        }

        _selectionAnchorIndex = index;
        ApplySelectionSet(vm, new[] { candidate });
    }

    private void ApplyKeyboardSelection(TrackListViewModel vm, int index, KeyModifiers modifiers)
    {
        if ((modifiers & KeyModifiers.Control) == KeyModifiers.Control)
            return;

        if ((modifiers & KeyModifiers.Shift) == KeyModifiers.Shift && _selectionAnchorIndex >= 0)
        {
            SetRangeSelection(vm, _selectionAnchorIndex, index);
            return;
        }

        var candidate = vm.FilteredTracks[index];
        if (candidate.IsPlaceholder)
            return;

        _selectionAnchorIndex = index;
        ApplySelectionSet(vm, new[] { candidate });
    }

    private void SetRangeSelection(TrackListViewModel vm, int startIndex, int endIndex)
    {
        var from = startIndex <= endIndex ? startIndex : endIndex;
        var to = startIndex <= endIndex ? endIndex : startIndex;
        var range = new List<PlaylistTrackViewModel>();
        for (var idx = from; idx <= to; idx++)
        {
            var candidate = vm.FilteredTracks[idx];
            if (!candidate.IsPlaceholder)
                range.Add(candidate);
        }

        ApplySelectionSet(vm, range);
    }

    private void ApplySelectionSet(TrackListViewModel vm, IEnumerable<PlaylistTrackViewModel> nextSelection)
    {
        var selected = nextSelection.Distinct().ToList();

        foreach (var track in vm.SelectedTracks.ToList())
            track.IsSelected = false;

        foreach (var track in selected)
            track.IsSelected = true;

        vm.UpdateSelection(selected);
        UpdateFocusedRowVisual(vm);
        RefreshInsertGapStates(vm);
    }

    private void ExecuteFocusedSpaceAction(TrackListViewModel vm, KeyModifiers modifiers)
    {
        var index = _focusedIndex >= 0 ? _focusedIndex : ResolveLeadSelectionIndex(vm);
        if (index < 0 || index >= vm.FilteredTracks.Count)
            return;

        var track = vm.FilteredTracks[index];
        if (track.IsPlaceholder)
            return;

        if ((modifiers & KeyModifiers.Control) == KeyModifiers.Control)
        {
            ApplyPointerSelection(vm, index, KeyModifiers.Control);
            return;
        }

        ApplySelectionSet(vm, new[] { track });
    }

    private void UpdateFocusedRowVisual(TrackListViewModel vm)
    {
        var focusedTrack = (_focusedIndex >= 0 && _focusedIndex < vm.FilteredTracks.Count)
            ? vm.FilteredTracks[_focusedIndex]
            : vm.LeadSelectedTrack;

        // The placeholder is a single shared instance across every not-yet-loaded row, so if it
        // were left in place here every currently-realized placeholder row would satisfy the
        // ReferenceEquals check below simultaneously and all light up as "focused" at once.
        if (focusedTrack is { IsPlaceholder: true })
            focusedTrack = null;

        foreach (var border in this.GetVisualDescendants().OfType<Border>())
        {
            if (!border.Classes.Contains("track-row"))
                continue;

            if (focusedTrack is not null && ReferenceEquals(border.DataContext, focusedTrack))
                border.Classes.Add("focused");
            else
                border.Classes.Remove("focused");
        }
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        AttachToVm(DataContext as TrackListViewModel);
        if (DataContext is TrackListViewModel vm)
        {
            RefreshInsertGapStates(vm);
            RestoreScrollOffset(vm.ListScrollOffset);
        }
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        PublishSmartInsertPreviewHint(null);
        AttachToVm(null);
    }

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        AttachToVm(DataContext as TrackListViewModel);
        if (DataContext is TrackListViewModel vm)
            RefreshInsertGapStates(vm);
    }

    private void AttachToVm(TrackListViewModel? nextVm)
    {
        if (ReferenceEquals(_boundVm, nextVm))
        {
            if (nextVm is not null) RestoreScrollOffset(nextVm.ListScrollOffset);
            return;
        }

        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm.ScrollRestoreRequested -= OnScrollRestoreRequested;
            if (_boundFilteredCollection is not null)
                _boundFilteredCollection.CollectionChanged -= OnFilteredTracksCollectionChanged;
            _boundFilteredCollection = null;
        }

        _boundVm = nextVm;

        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnVmPropertyChanged;
            _boundVm.ScrollRestoreRequested += OnScrollRestoreRequested;
            _boundFilteredCollection = _boundVm.FilteredTracks as INotifyCollectionChanged;
            if (_boundFilteredCollection is not null)
                _boundFilteredCollection.CollectionChanged += OnFilteredTracksCollectionChanged;
            RestoreScrollOffset(_boundVm.ListScrollOffset);
        }
    }

    private void OnScrollRestoreRequested(object? sender, double offsetY) => RestoreScrollOffset(offsetY);

    private void RestoreScrollOffset(double offsetY)
    {
        if (this.FindControl<ScrollViewer>("TrackScrollViewer") is { } scroller)
            ScrollPositionRestorer.Restore(scroller, offsetY);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.Equals(e.PropertyName, nameof(TrackListViewModel.FilteredTracks), System.StringComparison.Ordinal))
            return;

        if (_boundVm is null)
            return;

        if (_boundFilteredCollection is not null)
            _boundFilteredCollection.CollectionChanged -= OnFilteredTracksCollectionChanged;

        _boundFilteredCollection = _boundVm.FilteredTracks as INotifyCollectionChanged;
        if (_boundFilteredCollection is not null)
            _boundFilteredCollection.CollectionChanged += OnFilteredTracksCollectionChanged;

        RefreshInsertGapStates(_boundVm);
    }

    private void OnFilteredTracksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_boundVm is not null)
            RefreshInsertGapStates(_boundVm);
    }

    private void RefreshInsertGapStates(TrackListViewModel vm)
    {
        foreach (var item in EnumerateRealizedRowsAndGaps(vm))
        {
            var hasNext = item.Index + 1 < vm.FilteredTracks.Count;
            var nextTrack = hasNext ? vm.FilteredTracks[item.Index + 1] : null;
            var nextIsUsable = hasNext && nextTrack?.IsPlaceholder == false;

            item.Gap.IsVisible = nextIsUsable;

            if (!nextIsUsable)
            {
                // A not-yet-loaded neighbor just keeps the gap's prior state — the next
                // CollectionChanged-triggered RefreshInsertGapStates call (already wired via
                // OnFilteredTracksCollectionChanged) re-evaluates it once the real row arrives.
                item.Gap.IsMagneticHover = false;
                item.Gap.InsertBetweenCommandParameter = null;
                continue;
            }

            item.Gap.InsertBetweenCommandParameter = new SmartInsertContextRequest(item.Track, nextTrack!);
        }

        if (_activeMagneticGap is { IsVisible: false })
            SetMagneticGap(null);
    }

    private InsertBetweenRowControl? ResolveGapByAnchorIndex(TrackListViewModel vm, int anchorIndex)
    {
        if (anchorIndex < 0 || anchorIndex >= vm.FilteredTracks.Count - 1)
            return null;

        return EnumerateRealizedRowsAndGaps(vm)
            .Where(item => item.Index == anchorIndex)
            .Select(item => item.Gap)
            .FirstOrDefault();
    }

    private IEnumerable<(PlaylistTrackViewModel Track, Border Row, InsertBetweenRowControl Gap, int Index)> EnumerateRealizedRowsAndGaps(TrackListViewModel vm)
    {
        foreach (var panel in this.GetVisualDescendants().OfType<StackPanel>())
        {
            if (panel.DataContext is not PlaylistTrackViewModel track || track.IsPlaceholder)
                continue;

            var row = panel.Children.OfType<Border>().FirstOrDefault(border => border.Classes.Contains("track-row"));
            var gap = panel.Children.OfType<InsertBetweenRowControl>().FirstOrDefault();
            if (row is null || gap is null)
                continue;

            var index = vm.FilteredTracks.IndexOf(track);
            if (index < 0)
                continue;

            yield return (track, row, gap, index);
        }
    }

    private void SetMagneticGap(InsertBetweenRowControl? gap)
    {
        if (ReferenceEquals(_activeMagneticGap, gap))
            return;

        if (_activeMagneticGap is not null)
            _activeMagneticGap.IsMagneticHover = false;

        _activeMagneticGap = gap;

        if (_activeMagneticGap is { IsVisible: true })
            _activeMagneticGap.IsMagneticHover = true;

        var previewRequest = _activeMagneticGap?.InsertBetweenCommandParameter as SmartInsertContextRequest;
        PublishSmartInsertPreviewHint(previewRequest);
    }

    private void PublishSmartInsertPreviewHint(SmartInsertContextRequest? request)
    {
        var libraryVm = ResolveLibraryViewModel();
        if (libraryVm?.PreviewSmartInsertContextCommand is null)
            return;

        if (libraryVm.PreviewSmartInsertContextCommand.CanExecute(request))
            libraryVm.PreviewSmartInsertContextCommand.Execute(request);
    }

    private LibraryViewModel? ResolveLibraryViewModel()
    {
        return this.GetSelfAndVisualAncestors()
            .OfType<LibraryPage>()
            .Select(page => page.DataContext)
            .OfType<LibraryViewModel>()
            .FirstOrDefault();
    }

    private bool TryResolveGapContextRequest(object? source, out SmartInsertContextRequest request, out InsertBetweenRowControl? gapControl)
    {
        request = default!;
        gapControl = null;

        if (source is not Control control)
            return false;

        gapControl = control
            .GetSelfAndVisualAncestors()
            .OfType<InsertBetweenRowControl>()
            .FirstOrDefault();

        if (gapControl?.InsertBetweenCommandParameter is not SmartInsertContextRequest resolved)
            return false;

        request = resolved;
        return true;
    }

    private static int ResolveLeadSelectionIndex(TrackListViewModel vm)
    {
        var lead = vm.LeadSelectedTrack;
        if (lead is null)
            return -1;

        return vm.FilteredTracks.IndexOf(lead);
    }

    private static int Clamp(int value, int min, int max)
    {
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    private static void ExecuteLeadTrackPrimaryAction(TrackListViewModel vm)
    {
        var lead = vm.LeadSelectedTrack;
        if (lead is null || vm.Operations?.PlayTrackCommand is null)
            return;

        if (vm.Operations.PlayTrackCommand.CanExecute(lead))
            vm.Operations.PlayTrackCommand.Execute(lead);
    }
}
