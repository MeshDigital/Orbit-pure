using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Big lyrics that keep the current line in the middle, until the user scrolls to read ahead.</summary>
public partial class LyricsStage : UserControl
{
    private static readonly TimeSpan ReadAhead = TimeSpan.FromSeconds(4);
    private LyricsViewModel? _vm;
    private DateTime _followAgainAt;

    public LyricsStage()
    {
        InitializeComponent();
        // Room above the first and below the last line, so those can be in the middle too.
        Scroller.SizeChanged += (_, _) => { PadEnds(); CentreSoon(); };
        Scroller.AddHandler(PointerWheelChangedEvent, (_, _) => _followAgainAt = DateTime.UtcNow + ReadAhead,
            RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Attach(DataContext as LyricsViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach(DataContext as LyricsViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Attach(null); // the view model outlives this view
        base.OnDetachedFromVisualTree(e);
    }

    private void Attach(LyricsViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm != null) _vm.PropertyChanged -= OnViewModelChanged;
        _vm = vm;
        if (_vm == null) return;
        _vm.PropertyChanged += OnViewModelChanged;
        PadEnds();
        CentreSoon();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LyricsViewModel.Lines))
        {
            _followAgainAt = default;
            PadEnds();
            Scroller.Offset = default;
            CentreSoon();
        }
        else if (e.PropertyName == nameof(LyricsViewModel.CurrentIndex)) Centre();
    }

    private void PadEnds()
    {
        double room = _vm?.IsTimed == true ? Math.Max(0, Scroller.Bounds.Height / 2 - 32) : 48;
        LineList.Margin = new Thickness(0, room);
    }

    private void CentreSoon() => Dispatcher.UIThread.Post(Centre, DispatcherPriority.Background); // after layout

    private void Centre()
    {
        if (_vm is not { IsTimed: true } vm || DateTime.UtcNow < _followAgainAt) return;
        if (LineList.ContainerFromIndex(Math.Max(0, vm.CurrentIndex)) is not { } line) return;
        double middle = LineList.Margin.Top + line.Bounds.Center.Y;
        Scroller.Offset = new Vector(0, Math.Max(0, middle - Scroller.Bounds.Height / 2));
    }
}
