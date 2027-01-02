using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia;

public partial class PlayerQueueList : UserControl
{
    public PlayerQueueList()
    {
        InitializeComponent();
    }

    /// <summary>A long queue opens at the track that is playing, not at the first one.</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is PlayerViewModel { CurrentQueueIndex: >= 0 } player && player.CurrentQueueIndex < player.Queue.Count)
                Rows.ScrollIntoView(player.CurrentQueueIndex);
        }, DispatcherPriority.Background);
    }
}
