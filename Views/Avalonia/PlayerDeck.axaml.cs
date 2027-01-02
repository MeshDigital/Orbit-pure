using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia;

public partial class PlayerDeck : UserControl
{
    private const double NarrowWidth = 1200;
    private const double SlimWidth = 760;

    public PlayerDeck()
    {
        InitializeComponent();
        // Drop a library track on the player to queue it.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = DragContext.Payload<PlaylistTrackViewModel>(e, DragContext.LibraryTrackFormat) != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DragContext.Payload<PlaylistTrackViewModel>(e, DragContext.LibraryTrackFormat) is not { } track || DataContext is not PlayerViewModel player) return;
        e.Handled = true;
        player.AddToQueue(track);
    }

    private void OnQueueSidePanelClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) => QueueButton.Flyout?.Hide();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BoundsProperty || NarrowVolume == null) return;
        bool narrow = Bounds.Width < NarrowWidth;
        Classes.Set("narrow", narrow);
        Classes.Set("slim", Bounds.Width < SlimWidth);
        // Lives in a flyout, outside this control's style scope.
        NarrowVolume.IsVisible = narrow;
    }
}
