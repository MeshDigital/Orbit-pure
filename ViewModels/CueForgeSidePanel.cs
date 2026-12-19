namespace SLSKDONET.ViewModels;

/// <summary>The tabs of Cue Forge's side panel, next to the cue list.</summary>
public enum CueForgeSideTab
{
    /// <summary>The selected cue: name, colour, pad, role, move.</summary>
    Cue,
    /// <summary>What Generate does: detection profile and the drop rules.</summary>
    Generate,
    /// <summary>Beat grid and tempo repair.</summary>
    Grid,
}

/// <summary>
/// Which side-panel tab shows. Selecting a cue opens Cue, because that is where you edit it;
/// clearing the selection (Esc) goes back to the tab you were on, unless you picked a tab
/// yourself in between. Changing the drop rules never picks a new cue, so it never moves you off
/// Generate.
/// </summary>
public sealed class CueForgeSidePanelState
{
    private CueForgeSideTab? _returnTo;
    private object? _selected;

    public CueForgeSideTab Tab { get; private set; } = CueForgeSideTab.Cue;

    /// <summary>You picked a tab.</summary>
    public void Choose(CueForgeSideTab tab)
    {
        _returnTo = null;
        Tab = tab;
    }

    /// <summary>The selected cue changed. Returns true when the tab changed.</summary>
    public bool OnSelectionChanged(object? cue)
    {
        var before = Tab;
        bool newCue = cue != null && !ReferenceEquals(cue, _selected);
        _selected = cue;
        if (newCue && Tab != CueForgeSideTab.Cue)
        {
            _returnTo = Tab;
            Tab = CueForgeSideTab.Cue;
        }
        else if (cue == null && _returnTo is { } back)
        {
            _returnTo = null;
            Tab = back;
        }
        return Tab != before;
    }
}
