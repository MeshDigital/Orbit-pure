using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>The lyrics next to the player (#676); keeps the current line in view.</summary>
public partial class LyricsPanel : UserControl
{
    private LyricsViewModel? _vm;

    public LyricsPanel() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Attach(DataContext as LyricsViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach(DataContext as LyricsViewModel);
        _vm?.Refresh(); // lyrics may have been turned on or off in Settings
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Attach(null); // the view model outlives the page
        base.OnDetachedFromVisualTree(e);
    }

    private void Attach(LyricsViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm != null) _vm.PropertyChanged -= OnViewModelChanged;
        _vm = vm;
        if (_vm != null) _vm.PropertyChanged += OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LyricsViewModel.CurrentIndex) && _vm is { CurrentIndex: >= 0 } vm)
            LineList.ContainerFromIndex(Math.Min(vm.CurrentIndex + 2, vm.Lines.Count - 1))?.BringIntoView(); // with the next lines visible
    }
}
