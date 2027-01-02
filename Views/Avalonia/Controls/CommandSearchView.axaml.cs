using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SLSKDONET.ViewModels.Shell;

namespace SLSKDONET.Views.Avalonia.Controls;

public partial class CommandSearchView : UserControl
{
    private IInputElement? _focusBefore;
    private CommandSearchViewModel? _watched;

    public CommandSearchView()
    {
        InitializeComponent();
        // Tunnel: the text box would otherwise keep Up, Down and Enter for itself.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>Marks the line Enter will open. Not a binding: the list drops its selection when its lines are
    /// replaced, and a two-way binding then left nothing marked while the search still had a choice.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_watched != null) _watched.PropertyChanged -= OnSearchChanged;
        _watched = Search;
        if (_watched != null) _watched.PropertyChanged += OnSearchChanged;
    }

    private void OnSearchChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandSearchViewModel.SelectedIndex) && _watched != null)
            Results.SelectedIndex = _watched.SelectedIndex;
    }

    private CommandSearchViewModel? Search => DataContext as CommandSearchViewModel;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty || SearchInput == null) return;

        if (change.GetNewValue<bool>())
        {
            _focusBefore = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            Dispatcher.UIThread.Post(() => SearchInput.Focus(), DispatcherPriority.Input);
        }
        else
        {
            // Shortcuts belong to the page again.
            _focusBefore?.Focus();
            _focusBefore = null;
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (Search is not { } search) return;
        switch (e.Key)
        {
            case Key.Escape: search.Close(); break;
            case Key.Enter: search.RunSelected(); break;
            case Key.Up: search.Move(-1); break;
            case Key.Down: search.Move(1); break;
            default: return;
        }
        if (search.SelectedIndex >= 0) Results.ScrollIntoView(search.SelectedIndex);
        e.Handled = true;
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender)) return; // a press inside the card
        Search?.Close();
        e.Handled = true;
    }

    private void OnResultTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is CommandSearchItem item) Search?.RunCommand.Execute(item);
    }
}
