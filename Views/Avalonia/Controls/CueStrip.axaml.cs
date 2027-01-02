using System.Linq;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Cue Forge V2: the pads and the cues without one, in one strip under the waveform.</summary>
public partial class CueStrip : UserControl
{
    /// <summary>Eight pads narrower than this together have no room for a time with hundredths.</summary>
    private const double NarrowPadsWidth = 720;

    public CueStrip()
    {
        InitializeComponent();
        Pads.SizeChanged += (_, e) => Pads.Classes.Set("narrow", e.NewSize.Width < NarrowPadsWidth);
    }

    /// <summary>Scrolls the row of cues without a pad to this one, and the list too.</summary>
    public void Show(OrbitCue cue) => Dispatcher.UIThread.Post(() =>
    {
        // Posted: a cue you just added has no button until the next layout.
        LooseRow.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.DataContext is HotCuePadInfo pad && ReferenceEquals(pad.Cue, cue))?.BringIntoView();
        Rows.Show(cue);
    }, DispatcherPriority.Background);

    private void OnPadContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is CueForgeViewModel vm && sender is Control { DataContext: HotCuePadInfo pad } target) CueForgePage.OpenPadMenu(vm, pad, target, e);
    }
}
