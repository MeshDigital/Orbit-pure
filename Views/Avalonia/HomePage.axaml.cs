using Avalonia.Controls;
using System;
using System.Globalization;

namespace SLSKDONET.Views.Avalonia;

/// <summary>
/// Phase 6D: Home page with dashboard stats and quick actions.
/// </summary>
public partial class HomePage : UserControl
{
    public HomePage()
    {
        InitializeComponent();
    }

    public HomePage(SLSKDONET.ViewModels.HomeViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    /// <summary>Below this the large card gets a row of its own: the shelf needs the width.</summary>
    internal const double HeroBesideShelfWidth = 960;

    /// <summary>Below this the hero's cover is smaller, so its text and buttons fit beside it.</summary>
    internal const double HeroFullCoverWidth = 1240;

    private SLSKDONET.ViewModels.HomeViewModel? _shown;

    protected override void OnPropertyChanged(global::Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) ArrangeDiscover();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_shown != null) _shown.PropertyChanged -= OnHomeChanged;
        _shown = DataContext as SLSKDONET.ViewModels.HomeViewModel;
        if (_shown != null) _shown.PropertyChanged += OnHomeChanged;
        ShelfScroll.ScrollChanged -= OnShelfScrolled;
        ShelfScroll.ScrollChanged += OnShelfScrolled;
        ArrangeDiscover();
    }

    private void OnHomeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SLSKDONET.ViewModels.HomeViewModel.HasHero)) ArrangeDiscover();
        else if (e.PropertyName == nameof(SLSKDONET.ViewModels.HomeViewModel.SelectedDiscoverTab)) ShelfScroll.Offset = default;
    }

    private void ArrangeDiscover()
    {
        if (Shelf == null) return;
        bool hero = _shown?.HasHero == true, beside = hero && Bounds.Width >= HeroBesideShelfWidth;
        DiscoverPanel.Classes.Set("narrow", !beside);
        DiscoverPanel.Classes.Set("tight", beside && Bounds.Width < HeroFullCoverWidth);
        Grid.SetColumnSpan(Hero, beside ? 1 : 3);
        Grid.SetRow(Shelf, beside || !hero ? 0 : 1);
        Grid.SetColumn(Shelf, beside ? 2 : 0);
        Grid.SetColumnSpan(Shelf, beside ? 1 : 3);
        Shelf.Margin = new global::Avalonia.Thickness(0, beside || !hero ? 0 : 16, 0, 0);
    }

    private void OnShelfScrolled(object? sender, ScrollChangedEventArgs e)
    {
        ShelfBack.IsVisible = ShelfScroll.Offset.X > 1;
        ShelfForward.IsVisible = ShelfScroll.Offset.X < ShelfScroll.Extent.Width - ShelfScroll.Viewport.Width - 1;
    }

    private void OnShelfBack(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) => PageShelf(-1);
    private void OnShelfForward(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) => PageShelf(1);

    /// <summary>One screenful on or back. The spacing between two cards belongs to the step, so cards stay whole.</summary>
    private void PageShelf(int direction)
    {
        var step = ShelfScroll.Viewport.Width + 12;
        var page = Math.Round(ShelfScroll.Offset.X / step) + direction;
        ShelfScroll.Offset = new global::Avalonia.Vector(Math.Clamp(page * step, 0, Math.Max(0, ShelfScroll.Extent.Width - ShelfScroll.Viewport.Width)), 0);
    }

    // Home is a cached singleton page; refresh its numbers when it is shown again.
    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (DataContext as SLSKDONET.ViewModels.HomeViewModel)?.OnShown();
    }
}

