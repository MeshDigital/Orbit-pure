using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Input;
using SLSKDONET.Services.Input;

namespace SLSKDONET.ViewModels.Workstation;

/// <summary>
/// ViewModel for the F1 keyboard-shortcut overlay.
/// Builds a grouped, human-readable table of every binding in the active profile.
/// </summary>
public sealed class KeyboardOverlayViewModel : INotifyPropertyChanged
{
    // ─── INPC ─────────────────────────────────────────────────────────────────

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // ─── Visibility ───────────────────────────────────────────────────────────

    private bool _isVisible;
    public bool IsVisible
    {
        get => _isVisible;
        private set { _isVisible = value; Notify(); }
    }

    // ─── Data ─────────────────────────────────────────────────────────────────

    private IReadOnlyList<KeyGroupViewModel> _groups = Array.Empty<KeyGroupViewModel>();
    public IReadOnlyList<KeyGroupViewModel> Groups
    {
        get => _groups;
        private set { _groups = value; Notify(); }
    }

    private string _profileName = "";
    public string ProfileName
    {
        get => _profileName;
        private set { _profileName = value; Notify(); }
    }

    // ─── Public API ───────────────────────────────────────────────────────────

    /// <summary>Toggle visibility. Rebuilds binding groups whenever opening.</summary>
    public void Toggle(IKeyboardMappingService mapping)
    {
        if (_isVisible)
        {
            IsVisible = false;
        }
        else
        {
            Rebuild(mapping);
            IsVisible = true;
        }
    }

    public void Hide() => IsVisible = false;

    // ─── Build binding groups ─────────────────────────────────────────────────

    private void Rebuild(IKeyboardMappingService mapping)
    {
        var profile = mapping.ActiveProfile;
        ProfileName = profile.Name;

        var groups = profile.Bindings
            .Where(b => KeyboardActionInfo.IsLive(b.Action))
            .GroupBy(b => KeyboardActionInfo.GetCategory(b.Action))
            .OrderBy(g => CategoryOrder(g.Key))
            .Select(g => new KeyGroupViewModel(
                CategoryLabel(g.Key),
                g.OrderBy(b => b.Action.ToString())
                  .Select(b => new OverlayBindingRow(
                      FormatAction(b.Action),
                      FormatKey(b.Key, b.Modifiers),
                      b.Deck))
                  .ToList()))
            .ToList();

        Groups = groups;
    }

    // ─── Category ordering / labelling ────────────────────────────────────────

    private static int CategoryOrder(ActionCategory cat) => cat switch
    {
        ActionCategory.Playback => 0,
        ActionCategory.Global   => 1,
        ActionCategory.Window   => 2,
        ActionCategory.Deck     => 3,
        ActionCategory.Mixer    => 4,
        ActionCategory.Browser  => 5,
        ActionCategory.FX       => 6,
        _                       => 99
    };

    private static string CategoryLabel(ActionCategory cat) => cat switch
    {
        ActionCategory.Playback => "Playback",
        ActionCategory.Deck     => "Deck Controls",
        ActionCategory.Mixer    => "Mixer",
        ActionCategory.Browser  => "Browser & Library",
        ActionCategory.FX       => "FX",
        ActionCategory.Global   => "Navigation",
        ActionCategory.Window   => "Window",
        _                       => cat.ToString()
    };

    // ─── Formatting ──────────────────────────────────────────────────────────

    internal static string FormatKey(Key key, KeyModifiers mods) => KeyboardBinding.Format(key, mods);

    internal static string FormatAction(KeyboardAction action) => action switch
    {
        KeyboardAction.PlayPause        => "Play / Pause",
        KeyboardAction.SeekBackward     => "Seek Back 10s",
        KeyboardAction.SeekForward      => "Seek Forward 10s",
        KeyboardAction.LoopIn           => "Loop In",
        KeyboardAction.LoopOut          => "Loop Out",
        KeyboardAction.LoopExit         => "Loop Exit",
        KeyboardAction.LoopMoveForward  => "Loop Move →",
        KeyboardAction.LoopMoveBack     => "Loop Move ←",
        KeyboardAction.HalfLoop         => "½ Loop",
        KeyboardAction.DoubleLoop       => "2× Loop",
        KeyboardAction.AutoBeatLoop     => "Auto Beat Loop",
        KeyboardAction.JumpToBeginning  => "Jump to Start",
        KeyboardAction.JumpForward      => "Jump Forward",
        KeyboardAction.JumpBackward     => "Jump Backward",
        KeyboardAction.AutoCue          => "Auto Cue",
        KeyboardAction.VinylMode        => "Vinyl Mode",
        KeyboardAction.TempoRange       => "Cycle Tempo Range",
        KeyboardAction.KeyReset         => "Reset Key",
        KeyboardAction.MasterSync       => "Master Sync",
        KeyboardAction.HeadphoneCue     => "Headphone Cue",
        KeyboardAction.SlipMode         => "Slip Mode",
        KeyboardAction.SlipReverse      => "Slip Reverse",
        KeyboardAction.SearchFocus         => "Focus Search",
        KeyboardAction.OpenCommandSearch   => "Search Everything",
        KeyboardAction.NavigateHome        => "Go to Home",
        KeyboardAction.NavigateSearch      => "Go to Search",
        KeyboardAction.NavigateLibrary     => "Go to Library",
        KeyboardAction.NavigateDownloads   => "Go to Downloads",
        KeyboardAction.NavigateSettings    => "Go to Settings",
        KeyboardAction.NavigateBack        => "Go Back",
        KeyboardAction.NavigateForward     => "Go Forward",
        KeyboardAction.TogglePlayer        => "Toggle Player Panel",
        KeyboardAction.ToggleMiniPlayer    => "Mini Player",
        KeyboardAction.ToggleNavigation    => "Toggle Sidebar",
        KeyboardAction.ToggleTheaterMode   => "Theater Mode",
        KeyboardAction.ToggleTopBar        => "Toggle Top Bar",
        KeyboardAction.TogglePerformanceOverlay => "Performance Overlay",
        KeyboardAction.SendFeedback        => "Send Feedback",
        KeyboardAction.PitchBendUp      => "Pitch Bend +",
        KeyboardAction.PitchBendDown    => "Pitch Bend −",
        KeyboardAction.TempoUpSmall     => "Tempo +0.1%",
        KeyboardAction.TempoDownSmall   => "Tempo −0.1%",
        KeyboardAction.TempoUpLarge     => "Tempo +1%",
        KeyboardAction.TempoDownLarge   => "Tempo −1%",
        KeyboardAction.CrossfaderLeft   => "Crossfader ←",
        KeyboardAction.CrossfaderRight  => "Crossfader →",
        KeyboardAction.EqHighUp         => "EQ High +",
        KeyboardAction.EqHighDown       => "EQ High −",
        KeyboardAction.EqMidUp          => "EQ Mid +",
        KeyboardAction.EqMidDown        => "EQ Mid −",
        KeyboardAction.EqLowUp          => "EQ Low +",
        KeyboardAction.EqLowDown        => "EQ Low −",
        KeyboardAction.FilterUp         => "Filter +",
        KeyboardAction.FilterDown       => "Filter −",
        KeyboardAction.ShowKeyboardOverlay => "Show Keyboard Overlay",
        _ => SplitPascalCase(action.ToString())
    };

    private static readonly Regex _pascalSplit =
        new(@"(?<=[a-z])(?=[A-Z0-9])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.Compiled);

    private static string SplitPascalCase(string s)
    {
        // Insert spaces before uppercase runs and digits
        var spaced = _pascalSplit.Replace(s, " ");
        // Separate trailing digits: "HotCue1" → "Hot Cue 1"
        return Regex.Replace(spaced, @"(\D)(\d)", "$1 $2");
    }
}

// ─── Supporting display models ────────────────────────────────────────────────

public sealed class KeyGroupViewModel
{
    public string Category { get; }
    public IReadOnlyList<OverlayBindingRow> Bindings { get; }

    public KeyGroupViewModel(string category, IReadOnlyList<OverlayBindingRow> bindings)
    {
        Category = category;
        Bindings = bindings;
    }
}

public sealed class OverlayBindingRow
{
    public string Action   { get; }
    public string KeyCombo { get; }
    public int    Deck     { get; }

    /// <summary>"A", "B", "C", "D", or empty for global bindings.</summary>
    public string DeckTag => Deck switch { 1 => "A", 2 => "B", 3 => "C", 4 => "D", _ => "" };

    public OverlayBindingRow(string action, string keyCombo, int deck)
    {
        Action   = action;
        KeyCombo = keyCombo;
        Deck     = deck;
    }
}
