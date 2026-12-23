using Avalonia;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia;

public partial class PlayerDeck : UserControl
{
    private const double NarrowWidth = 1080;
    private const double SlimWidth = 760;

    public PlayerDeck()
    {
        InitializeComponent();
    }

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
