using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using SLSKDONET.Helpers;

namespace SLSKDONET.Views.Avalonia.Controls
{
    public partial class VirtualGrid : UserControl
    {
        public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
            AvaloniaProperty.Register<VirtualGrid, IEnumerable?>(nameof(ItemsSource));

        public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
            AvaloniaProperty.Register<VirtualGrid, IDataTemplate?>(nameof(ItemTemplate));

        public static readonly StyledProperty<SelectionMode> SelectionModeProperty =
            AvaloniaProperty.Register<VirtualGrid, SelectionMode>(nameof(SelectionMode), SelectionMode.Multiple);

        public static readonly RoutedEvent<SelectionChangedEventArgs> SelectionChangedEvent =
            RoutedEvent.Register<VirtualGrid, SelectionChangedEventArgs>(nameof(SelectionChanged), RoutingStrategies.Bubble);

        public IEnumerable? ItemsSource
        {
            get => GetValue(ItemsSourceProperty);
            set => SetValue(ItemsSourceProperty, value);
        }

        public IDataTemplate? ItemTemplate
        {
            get => GetValue(ItemTemplateProperty);
            set => SetValue(ItemTemplateProperty, value);
        }

        public SelectionMode SelectionMode
        {
            get => GetValue(SelectionModeProperty);
            set => SetValue(SelectionModeProperty, value);
        }

        public event EventHandler<SelectionChangedEventArgs>? SelectionChanged
        {
            add => AddHandler(SelectionChangedEvent, value);
            remove => RemoveHandler(SelectionChangedEvent, value);
        }

        private readonly List<object> _selectedItems = new();
        public IList SelectedItems => _selectedItems;
        public object? SelectedItem => _selectedItems.FirstOrDefault();

        private int _selectionAnchorIndex = -1;
        private int _focusedIndex = -1;
        private bool _isUpdatingSelection = false;
        private bool _isIncrementalLoading = false;
        private int _rangeSelectionOperation;

        /// <summary>
        /// Raised once a press-and-move gesture on a row crosses the drag threshold. VirtualGrid
        /// itself stays format-agnostic (it's shared across the Library grid, Workstation,
        /// Import Preview, and Search results) — the consumer decides what DataObject/format to
        /// build and calls DragDrop.DoDragDrop with the supplied PointerEventArgs.
        /// </summary>
        public event EventHandler<VirtualGridItemDragEventArgs>? ItemDragStarted;

        /// <summary>Enter activates the focused row. The consumer chooses what activation means
        /// (Library plays the track); VirtualGrid stays independent of any particular item type.</summary>
        public event EventHandler<int>? ItemActivated;

        private Point? _dragCandidatePoint;
        private int _dragCandidateIndex = -1;
        private object? _dragCandidateItem;

        /// <summary>
        /// VirtualGrid is bound to several unrelated item types (PlaylistTrackViewModel,
        /// SelectableTrack, AnalyzedSearchResultViewModel, ...) with no shared interface, so it
        /// looks up an "IsSelected" bool property by name via reflection instead. That lookup was
        /// previously done fresh — a full member-name search — for every item on every selection
        /// sync and every incrementally-loaded page; for a large virtualized playlist that's
        /// thousands of repeated reflection lookups per scroll session. Cached per-Type here since
        /// there are only ever a handful of distinct item types bound across the whole app.
        /// </summary>
        private static readonly ConcurrentDictionary<Type, PropertyInfo?> _isSelectedPropertyCache = new();

        private static PropertyInfo? GetIsSelectedProperty(Type type) =>
            _isSelectedPropertyCache.GetOrAdd(type, t =>
            {
                var prop = t.GetProperty("IsSelected");
                return prop != null && prop.PropertyType == typeof(bool) && prop.CanRead && prop.CanWrite ? prop : null;
            });

        public VirtualGrid()
        {
            InitializeComponent();

            PartItemsRepeater.ElementPrepared += OnElementPrepared;
            PartItemsRepeater.ElementClearing += OnElementClearing;
            PartScrollViewer.ScrollChanged += OnScrollViewerScrollChanged;
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == ItemsSourceProperty)
            {
                _rangeSelectionOperation++;
                UnsubscribeFromItemsSource(change.OldValue as IEnumerable);
                _selectedItems.Clear();
                _selectionAnchorIndex = -1;
                _focusedIndex = -1;

                var newSource = change.NewValue as IEnumerable;
                SubscribeToItemsSource(newSource);

                PartItemsRepeater.ItemsSource = newSource;

                // Sync initial selections from the source
                if (newSource != null)
                {
                    foreach (var item in newSource)
                    {
                        if (item == null) continue;
                        var prop = GetIsSelectedProperty(item.GetType());
                        if (prop != null)
                        {
                            try
                            {
                                var val = (bool)prop.GetValue(item)!;
                                if (val && IsSelectable(item) && !_selectedItems.Contains(item))
                                {
                                    _selectedItems.Add(item);
                                }
                            }
                            catch { }
                        }
                    }
                }
                UpdateVisualStates();
            }
            else if (change.Property == ItemTemplateProperty)
            {
                PartItemsRepeater.ItemTemplate = change.NewValue as IDataTemplate;
            }
        }

        private void SubscribeToItemsSource(IEnumerable? source)
        {
            if (source is INotifyCollectionChanged ncc)
            {
                ncc.CollectionChanged += OnItemsSourceCollectionChanged;
            }
            SubscribeToItemProperties(source);
        }

        private void UnsubscribeFromItemsSource(IEnumerable? source)
        {
            if (source is INotifyCollectionChanged ncc)
            {
                ncc.CollectionChanged -= OnItemsSourceCollectionChanged;
            }
            UnsubscribeFromItemProperties(source);
        }

        private void SubscribeToItemProperties(IEnumerable? source)
        {
            if (source == null) return;
            foreach (var item in source)
            {
                if (item is INotifyPropertyChanged npc)
                {
                    npc.PropertyChanged += OnItemPropertyChanged;
                }
            }
        }

        private void UnsubscribeFromItemProperties(IEnumerable? source)
        {
            if (source == null) return;
            foreach (var item in source)
            {
                if (item is INotifyPropertyChanged npc)
                {
                    npc.PropertyChanged -= OnItemPropertyChanged;
                }
            }
        }

        private void OnItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
            {
                UnsubscribeFromItemProperties(e.OldItems);
                foreach (var item in e.OldItems)
                {
                    _selectedItems.Remove(item);
                }
            }
            if (e.NewItems != null)
            {
                SubscribeToItemProperties(e.NewItems);
                foreach (var item in e.NewItems)
                {
                    if (item == null) continue;
                    var prop = GetIsSelectedProperty(item.GetType());
                    if (prop != null)
                    {
                        try
                        {
                            var val = (bool)prop.GetValue(item)!;
                            if (val && IsSelectable(item) && !_selectedItems.Contains(item))
                            {
                                _selectedItems.Add(item);
                            }
                        }
                        catch { }
                    }
                }
            }
            UpdateVisualStates();
        }

        private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "IsSelected" && sender != null)
            {
                var prop = GetIsSelectedProperty(sender.GetType());
                if (prop != null)
                {
                    try
                    {
                        bool val = (bool)prop.GetValue(sender)!;
                        if (val && IsSelectable(sender))
                        {
                            if (!_selectedItems.Contains(sender))
                            {
                                _rangeSelectionOperation++;
                                _selectedItems.Add(sender);
                                UpdateVisualStates();
                                RaiseSelectionChanged(new[] { sender }, Array.Empty<object>());
                            }
                        }
                        else
                        {
                            if (_selectedItems.Contains(sender))
                            {
                                _rangeSelectionOperation++;
                                _selectedItems.Remove(sender);
                                UpdateVisualStates();
                                RaiseSelectionChanged(Array.Empty<object>(), new[] { sender });
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        private void OnElementPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e)
        {
            if (e.Element is Control control)
            {
                var item = e.Element.DataContext;
                if (item != null)
                {
                    bool isSelected = _selectedItems.Contains(item);
                    bool isFocused = _focusedIndex == e.Index;
                    control.Classes.Set("selected", isSelected);
                    control.Classes.Set("focused", isFocused);
                }
            }
        }

        private void OnElementClearing(object? sender, ItemsRepeaterElementClearingEventArgs e)
        {
            if (e.Element is Control control)
            {
                control.Classes.Remove("selected");
                control.Classes.Remove("focused");
            }
        }

        private async void OnScrollViewerScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            if (ItemsSource is ISupportIncrementalLoading incrementalSource)
            {
                var extentHeight = PartScrollViewer.Extent.Height;
                var viewportHeight = PartScrollViewer.Viewport.Height;
                var offset = PartScrollViewer.Offset.Y;

                if (extentHeight > 0 && offset + viewportHeight >= extentHeight - 150)
                {
                    if (incrementalSource.HasMoreItems && !_isIncrementalLoading)
                    {
                        _isIncrementalLoading = true;
                        try
                        {
                            await incrementalSource.LoadMoreItemsAsync(100);
                        }
                        finally
                        {
                            _isIncrementalLoading = false;
                        }
                    }
                }
            }
        }

        private void OnItemsRepeaterPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            var point = e.GetCurrentPoint(this);
            bool isLeft = point.Properties.IsLeftButtonPressed;
            bool isRight = point.Properties.IsRightButtonPressed;

            if (!isLeft && !isRight)
                return;

            // Stop selection handling if user clicked a button or interactive child element
            if (e.Source is Control source && source.GetSelfAndVisualAncestors().OfType<Button>().Any())
                return;

            var visual = e.Source as Visual;
            Control? container = null;
            while (visual != null && visual != PartItemsRepeater)
            {
                if (visual is Control ctrl && PartItemsRepeater.Children.Contains(ctrl))
                {
                    container = ctrl;
                    break;
                }
                visual = visual.GetVisualParent();
            }

            if (container != null && container.DataContext is object item)
            {
                int index = PartItemsRepeater.GetElementIndex(container);
                if (index >= 0)
                {
                    if (isRight)
                    {
                        if (!_selectedItems.Contains(item))
                        {
                            ClearSelectionInternal();
                            SelectIndexInternal(index, item);
                            _selectionAnchorIndex = index;
                            _focusedIndex = index;
                            UpdateVisualStates();
                        }
                        // Do NOT mark Handled=true for right clicks so context menus can trigger!
                        return;
                    }

                    // Track this as a candidate drag gesture; OnItemsRepeaterPointerMoved
                    // promotes it to an actual drag once the pointer moves past the threshold.
                    _dragCandidatePoint = point.Position;
                    _dragCandidateIndex = index;
                    _dragCandidateItem = item;

                    ApplyPointerSelection(index, item, e.KeyModifiers);
                    Focus();
                    e.Handled = true;
                }
            }
        }

        private void OnItemsRepeaterPointerMoved(object? sender, PointerEventArgs e)
        {
            if (!_dragCandidatePoint.HasValue || _dragCandidateItem == null) return;

            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed)
            {
                _dragCandidatePoint = null;
                return;
            }

            var diff = point.Position - _dragCandidatePoint.Value;
            if (Math.Abs(diff.X) <= 5 && Math.Abs(diff.Y) <= 5) return;

            var index = _dragCandidateIndex;
            var item = _dragCandidateItem;
            _dragCandidatePoint = null;
            _dragCandidateIndex = -1;
            _dragCandidateItem = null;

            ItemDragStarted?.Invoke(this, new VirtualGridItemDragEventArgs(index, item, e));
        }

        private void OnItemsRepeaterPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _dragCandidatePoint = null;
            _dragCandidateIndex = -1;
            _dragCandidateItem = null;
        }

        private void ApplyPointerSelection(int index, object item, KeyModifiers modifiers)
        {

            if (SelectionMode == SelectionMode.Single)
            {
                ClearSelectionInternal();
                SelectIndexInternal(index, item);
                _selectionAnchorIndex = index;
                _focusedIndex = index;
            }
            else if (SelectionMode == SelectionMode.Multiple || SelectionMode == SelectionMode.Toggle)
            {
                if ((modifiers & KeyModifiers.Shift) == KeyModifiers.Shift && _selectionAnchorIndex >= 0)
                {
                    ClearSelectionInternal();
                    int start = Math.Min(_selectionAnchorIndex, index);
                    int end = Math.Max(_selectionAnchorIndex, index);
                    SelectRange(start, end);
                    _focusedIndex = index;
                }
                else if ((modifiers & KeyModifiers.Control) == KeyModifiers.Control || SelectionMode == SelectionMode.Toggle)
                {
                    if (_selectedItems.Contains(item))
                    {
                        DeselectIndexInternal(index, item);
                    }
                    else
                    {
                        SelectIndexInternal(index, item);
                    }
                    _selectionAnchorIndex = index;
                    _focusedIndex = index;
                }
                else
                {
                    ClearSelectionInternal();
                    SelectIndexInternal(index, item);
                    _selectionAnchorIndex = index;
                    _focusedIndex = index;
                }
            }
            UpdateVisualStates();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            int count = GetItemsCount();
            if (count == 0 || PartItemsRepeater == null) return;

            bool hasFocus = _focusedIndex >= 0;
            int currentIndex = hasFocus ? _focusedIndex : 0;
            int targetIndex = currentIndex;

            if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control && SelectionMode != SelectionMode.Single)
            {
                // Match Shift+End: loaded rows appear immediately, missing virtual pages join the
                // same selection asynchronously instead of silently limiting Ctrl+A to the cache.
                SelectRange(0, count - 1);
                _selectionAnchorIndex = 0;
                _focusedIndex = currentIndex;
                UpdateVisualStates();
                e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Key.Up:
                    targetIndex = currentIndex - 1;
                    break;
                case Key.Down:
                    targetIndex = hasFocus ? currentIndex + 1 : 0;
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
                    targetIndex = count - 1;
                    break;
                case Key.Enter:
                    var activatedItem = GetItemAt(currentIndex);
                    if (activatedItem != null && IsSelectable(activatedItem))
                    {
                        if (!_selectedItems.Contains(activatedItem))
                        {
                            ClearSelectionInternal();
                            SelectIndexInternal(currentIndex, activatedItem);
                        }
                        _focusedIndex = currentIndex;
                        _selectionAnchorIndex = currentIndex;
                        UpdateVisualStates();
                        ItemActivated?.Invoke(this, currentIndex);
                    }
                    e.Handled = true;
                    return;
                case Key.Space when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                    var focusedItem = GetItemAt(currentIndex);
                    if (focusedItem != null)
                    {
                        if (_selectedItems.Contains(focusedItem))
                            DeselectIndexInternal(currentIndex, focusedItem);
                        else
                            SelectIndexInternal(currentIndex, focusedItem);
                        UpdateVisualStates();
                    }
                    e.Handled = true;
                    return;
                default:
                    return;
            }

            targetIndex = Math.Clamp(targetIndex, 0, count - 1);
            if (targetIndex != currentIndex || _focusedIndex == -1)
            {
                _focusedIndex = targetIndex;
                var targetItem = GetItemAt(targetIndex);
                if (targetItem != null)
                {
                    if (SelectionMode == SelectionMode.Single)
                    {
                        ClearSelectionInternal();
                        SelectIndexInternal(targetIndex, targetItem);
                        _selectionAnchorIndex = targetIndex;
                    }
                    else if (SelectionMode == SelectionMode.Multiple)
                    {
                        if ((e.KeyModifiers & KeyModifiers.Shift) == KeyModifiers.Shift && _selectionAnchorIndex >= 0)
                        {
                            ClearSelectionInternal();
                            int start = Math.Min(_selectionAnchorIndex, targetIndex);
                            int end = Math.Max(_selectionAnchorIndex, targetIndex);
                            SelectRange(start, end);
                        }
                        else if ((e.KeyModifiers & KeyModifiers.Control) == KeyModifiers.Control)
                        {
                            // Shift/Ctrl selection rules: Ctrl just moves focus/anchor
                            _selectionAnchorIndex = targetIndex;
                        }
                        else
                        {
                            ClearSelectionInternal();
                            SelectIndexInternal(targetIndex, targetItem);
                            _selectionAnchorIndex = targetIndex;
                        }
                    }
                }

                var element = PartItemsRepeater.GetOrCreateElement(targetIndex);
                if (element is Control ctrl)
                {
                    ctrl.BringIntoView();
                }
                UpdateVisualStates();
                e.Handled = true;
            }
        }

        /// <summary>Placeholder ("Loading…") rows are never part of the selection.</summary>
        private static bool IsSelectable(object? item) =>
            item != null && item is not SLSKDONET.ViewModels.IPlaceholderRow { IsPlaceholder: true };

        private void SelectRange(int startIndex, int endIndex)
        {
            var operation = ++_rangeSelectionOperation;
            SelectItemsInternal(GetMaterializedSelectableItems(ItemsSource, startIndex, endIndex));

            if (ItemsSource is SLSKDONET.ViewModels.Library.VirtualizedTrackCollection virtualized)
                _ = CompleteVirtualRangeSelectionAsync(virtualized, startIndex, endIndex, operation);
        }

        private async Task CompleteVirtualRangeSelectionAsync(
            SLSKDONET.ViewModels.Library.VirtualizedTrackCollection source,
            int startIndex,
            int endIndex,
            int operation)
        {
            try
            {
                await foreach (var page in source.LoadRangeForSelectionAsync(startIndex, endIndex))
                {
                    // A newer click/key gesture owns the selection now; late pages from this
                    // operation must not re-add rows the user has already moved away from.
                    if (operation != _rangeSelectionOperation) return;
                    SelectItemsInternal(page);
                    UpdateVisualStates();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Virtual range selection failed: {ex.Message}");
            }
        }

        private void SelectItemsInternal(IEnumerable<object> items)
        {
            var added = new List<object>();
            foreach (var item in items)
            {
                if (_selectedItems.Contains(item)) continue;
                _selectedItems.Add(item);
                SetIsSelectedOnItem(item, true);
                added.Add(item);
            }

            // A bulk gesture is one selection operation. Raising per row makes Library rebuild its
            // selection and reschedule transition/harmonic work thousands of times for one Ctrl+A.
            RaiseSelectionChanged(added, Array.Empty<object>());
        }

        /// <summary>
        /// Select-all and range input without touching the collection indexer. Virtualized sources
        /// enumerate only materialized rows; ordinary observable collections enumerate filtered rows.
        /// </summary>
        internal static IEnumerable<object> GetMaterializedSelectableItems(
            IEnumerable? source,
            int startIndex = 0,
            int endIndex = int.MaxValue)
        {
            if (source == null || startIndex < 0 || endIndex < startIndex) yield break;

            var index = 0;
            foreach (var item in source)
            {
                if (index > endIndex) yield break;
                if (index >= startIndex && IsSelectable(item)) yield return item!;
                index++;
            }
        }

        private void SelectIndexInternal(int index, object item)
        {
            if (!IsSelectable(item)) return;
            if (!_selectedItems.Contains(item))
            {
                _rangeSelectionOperation++;
                _selectedItems.Add(item);
                SetIsSelectedOnItem(item, true);
                RaiseSelectionChanged(new[] { item }, Array.Empty<object>());
            }
        }

        private void DeselectIndexInternal(int index, object item)
        {
            if (_selectedItems.Contains(item))
            {
                _rangeSelectionOperation++;
                _selectedItems.Remove(item);
                SetIsSelectedOnItem(item, false);
                RaiseSelectionChanged(Array.Empty<object>(), new[] { item });
            }
        }

        private void ClearSelectionInternal()
        {
            _rangeSelectionOperation++;
            var removed = _selectedItems.ToArray();
            if (removed.Length > 0)
            {
                _selectedItems.Clear();
                foreach (var item in removed)
                {
                    SetIsSelectedOnItem(item, false);
                }
                RaiseSelectionChanged(Array.Empty<object>(), removed);
            }
        }

        private void SetIsSelectedOnItem(object item, bool value)
        {
            if (_isUpdatingSelection) return;
            _isUpdatingSelection = true;
            try
            {
                var prop = GetIsSelectedProperty(item.GetType());
                if (prop != null)
                {
                    prop.SetValue(item, value);
                }
            }
            catch { }
            finally
            {
                _isUpdatingSelection = false;
            }
        }

        private void RaiseSelectionChanged(IList added, IList removed)
        {
            if (added.Count == 0 && removed.Count == 0) return;
            RaiseEvent(new SelectionChangedEventArgs(SelectionChangedEvent, removed, added));
        }

        private int GetItemsCount()
        {
            if (ItemsSource is ICollection collection)
                return collection.Count;
            if (ItemsSource is IList list)
                return list.Count;

            int count = 0;
            if (ItemsSource != null)
            {
                var enumerator = ItemsSource.GetEnumerator();
                while (enumerator.MoveNext()) count++;
            }
            return count;
        }

        private object? GetItemAt(int index)
        {
            if (ItemsSource is IList list)
            {
                if (index >= 0 && index < list.Count)
                    return list[index];
            }
            else if (ItemsSource != null)
            {
                int count = 0;
                foreach (var item in ItemsSource)
                {
                    if (count == index) return item;
                    count++;
                }
            }
            return null;
        }

        private void UpdateVisualStates()
        {
            if (PartItemsRepeater == null) return;

            // Only touch currently-realized (on-screen) rows, not the full backing collection —
            // on a large/virtualized library (e.g. 50k tracks) the old approach looped the entire
            // item count on every selection change and every page load while scrolling, doing a
            // synchronous UI-thread pass over tens of thousands of indices whose elements were
            // virtualized away anyway. ItemsRepeater.Children only ever contains the handful of
            // rows actually materialized on screen. Newly-realized rows already get their initial
            // state set correctly in OnElementPrepared; this just refreshes existing ones.
            foreach (var child in PartItemsRepeater.Children)
            {
                if (child is not Control control) continue;

                var item = control.DataContext;
                if (item == null) continue;

                int index = PartItemsRepeater.GetElementIndex(control);
                bool isSelected = _selectedItems.Contains(item);
                bool isFocused = index >= 0 && _focusedIndex == index;
                control.Classes.Set("selected", isSelected);
                control.Classes.Set("focused", isFocused);
            }
        }

        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            // Wire pointer pressed on ItemsRepeater to detect rows
            PartItemsRepeater.PointerPressed += OnItemsRepeaterPointerPressed;
            PartItemsRepeater.PointerMoved += OnItemsRepeaterPointerMoved;
            PartItemsRepeater.PointerReleased += OnItemsRepeaterPointerReleased;
        }
    }

    public class VirtualGridItemDragEventArgs : EventArgs
    {
        public int Index { get; }
        public object Item { get; }
        public PointerEventArgs PointerEventArgs { get; }

        public VirtualGridItemDragEventArgs(int index, object item, PointerEventArgs pointerEventArgs)
        {
            Index = index;
            Item = item;
            PointerEventArgs = pointerEventArgs;
        }
    }
}
