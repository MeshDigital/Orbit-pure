using System;
using Avalonia.Input;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Every cue of the open track as a list, with its role and confidence.</summary>
public partial class CueListView : UserControl
{
    public CueListView() => InitializeComponent();

    /// <summary>Brings the selected cue into view.</summary>
    public void Show(OrbitCue cue) => CueList.ScrollIntoView(cue);

    private void OnCueRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is CueForgeViewModel vm && sender is Control { DataContext: OrbitCue cue } target) CueForgePage.OpenCueRowMenu(vm, cue, target, e);
    }

    private void OnCueRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is CueForgeViewModel vm && sender is Control { DataContext: OrbitCue cue })
            vm.SeekPlayheadCommand.Execute(cue.Timestamp).Subscribe();
    }
}
