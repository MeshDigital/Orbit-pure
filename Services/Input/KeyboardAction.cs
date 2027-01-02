using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Services.Input;

/// <summary>Grouping category for <see cref="KeyboardAction"/> values (Epic #119).</summary>
public enum ActionCategory
{
    Playback,
    Deck,
    Mixer,
    Browser,
    FX,
    Global,
    Window
}

/// <summary>All bindable DJ actions for the keyboard mapping system (Epic #119, Task 1).</summary>
public enum KeyboardAction
{
    // ── Deck actions ─────────────────────────────────────────────────────────
    PlayPause,
    Cue,
    // Jump to hot cue
    HotCue1, HotCue2, HotCue3, HotCue4, HotCue5, HotCue6, HotCue7, HotCue8,
    // Set hot cue (Shift-variant)
    SetHotCue1, SetHotCue2, SetHotCue3, SetHotCue4,
    SetHotCue5, SetHotCue6, SetHotCue7, SetHotCue8,
    // Loop
    LoopIn, LoopOut, LoopExit,
    LoopMoveForward, LoopMoveBack,
    HalfLoop, DoubleLoop,
    LoopRoll1, LoopRoll2, LoopRoll4, LoopRoll8,
    // Beat jump
    BeatJumpForward1,  BeatJumpBack1,
    BeatJumpForward2,  BeatJumpBack2,
    BeatJumpForward4,  BeatJumpBack4,
    BeatJumpForward8,  BeatJumpBack8,
    BeatJumpForward16, BeatJumpBack16,
    BeatJumpForward32, BeatJumpBack32,
    // Pitch / tempo
    PitchBendUp, PitchBendDown,
    TempoUpSmall, TempoDownSmall,
    TempoUpLarge, TempoDownLarge,
    // Sync
    Sync, MasterSync,
    // Slip / reverse
    SlipMode, Reverse, SlipReverse,
    // Quantize & key
    Quantize,
    KeyShiftUp, KeyShiftDown,
    KeyLock,
    // Extended deck controls (Rekordbox 4-Deck parity)
    JumpToBeginning,
    JumpForward,
    JumpBackward,
    AutoCue,
    VinylMode,
    TempoRange,
    KeyReset,
    AutoBeatLoop,

    // ── Mixer actions ─────────────────────────────────────────────────────────
    VolumeUp, VolumeDown,
    EqHighUp, EqHighDown,
    EqMidUp,  EqMidDown,
    EqLowUp,  EqLowDown,
    FilterUp, FilterDown,
    CrossfaderLeft, CrossfaderRight,
    HeadphoneCue,

    // ── Browser actions ───────────────────────────────────────────────────────
    BrowseUp, BrowseDown,
    LoadToDeck1, LoadToDeck2, LoadToDeck3, LoadToDeck4,
    SearchFocus,
    TagList,
    PlaylistNavigateUp, PlaylistNavigateDown,

    // ── FX actions ────────────────────────────────────────────────────────────
    Fx1Toggle, Fx2Toggle, Fx3Toggle,
    Fx1ParamUp, Fx1ParamDown,
    Fx2ParamUp, Fx2ParamDown,
    Fx3ParamUp, Fx3ParamDown,

    // ── Global app navigation ─────────────────────────────────────────────────
    NavigateHome,
    NavigateWorkstation,
    NavigateLibrary,
    NavigateDownloads,
    NavigateSearch,
    NavigateSettings,
    OpenSettings,

    // ── Overlay & shell controls ─────────────────────────────────────────────
    /// <summary>Toggle the keyboard-shortcut cheat-sheet overlay (default: Ctrl+F1).</summary>
    ShowKeyboardOverlay,
    SeekBackward,
    SeekForward,
    NavigateBack,
    NavigateForward,
    TogglePlayer,
    ToggleNavigation,
    ToggleTheaterMode,
    ToggleTopBar,
    TogglePerformanceOverlay,
    SendFeedback,
    /// <summary>Swap the main window for the mini player and back (default: Ctrl+M).</summary>
    ToggleMiniPlayer,
    /// <summary>The title bar's search: library, Soulseek and commands (default: Ctrl+K).</summary>
    OpenCommandSearch
}

/// <summary>
/// MIDI-ready abstraction layer (Epic #119, Task 17).
/// Any input source (keyboard or future MIDI) resolves to a <see cref="KeyboardAction"/>;
/// the rest of the system works only with this interface.
/// </summary>
public interface IDJAction
{
    KeyboardAction Action { get; }
    /// <summary>0 = Global (apply to focused deck), 1-4 = specific deck.</summary>
    int DeckTarget { get; }
}

/// <summary>Static category + metadata lookup helpers for <see cref="KeyboardAction"/>.</summary>
public static class KeyboardActionInfo
{
    private static readonly Dictionary<KeyboardAction, ActionCategory> _categories = BuildCategoryMap();

    /// <summary>
    /// Actions that have a live target in ORBIT and are shown in Settings → Keyboard.
    /// Retired Workstation deck actions remain on the <see cref="KeyboardAction"/> enum solely
    /// so saved profiles from earlier versions deserialize without error.
    /// </summary>
    public static IReadOnlyList<KeyboardAction> LiveActions { get; } = new[]
    {
        KeyboardAction.PlayPause,
        KeyboardAction.SeekBackward,
        KeyboardAction.SeekForward,
        KeyboardAction.SearchFocus,
        KeyboardAction.OpenCommandSearch,
        KeyboardAction.NavigateHome,
        KeyboardAction.NavigateSearch,
        KeyboardAction.NavigateLibrary,
        KeyboardAction.NavigateDownloads,
        KeyboardAction.NavigateSettings,
        KeyboardAction.NavigateBack,
        KeyboardAction.NavigateForward,
        KeyboardAction.TogglePlayer,
        KeyboardAction.ToggleMiniPlayer,
        KeyboardAction.ToggleNavigation,
        KeyboardAction.ToggleTheaterMode,
        KeyboardAction.ToggleTopBar,
        KeyboardAction.TogglePerformanceOverlay,
        KeyboardAction.SendFeedback,
        KeyboardAction.ShowKeyboardOverlay,
    };

    private static readonly HashSet<KeyboardAction> _liveActionSet = new(LiveActions);

    public static bool IsLive(KeyboardAction action) => _liveActionSet.Contains(action);

    public static ActionCategory GetCategory(KeyboardAction action) =>
        _categories.TryGetValue(action, out var cat) ? cat : ActionCategory.Global;

    public static IEnumerable<KeyboardAction> GetByCategory(ActionCategory category) =>
        _categories.Where(kv => kv.Value == category).Select(kv => kv.Key);

    /// <summary>All actions in enum order.</summary>
    public static IEnumerable<KeyboardAction> All =>
        System.Enum.GetValues<KeyboardAction>();

    private static Dictionary<KeyboardAction, ActionCategory> BuildCategoryMap()
    {
        var map = new Dictionary<KeyboardAction, ActionCategory>();

        void Add(ActionCategory cat, KeyboardAction[] actions)
        {
            foreach (var a in actions) map[a] = cat;
        }

        Add(ActionCategory.Playback, new[]
        {
            KeyboardAction.PlayPause,
            KeyboardAction.SeekBackward,
            KeyboardAction.SeekForward,
        });

        Add(ActionCategory.Deck, new[]
        {
            KeyboardAction.Cue,
            KeyboardAction.HotCue1,    KeyboardAction.HotCue2,    KeyboardAction.HotCue3,    KeyboardAction.HotCue4,
            KeyboardAction.HotCue5,    KeyboardAction.HotCue6,    KeyboardAction.HotCue7,    KeyboardAction.HotCue8,
            KeyboardAction.SetHotCue1, KeyboardAction.SetHotCue2, KeyboardAction.SetHotCue3, KeyboardAction.SetHotCue4,
            KeyboardAction.SetHotCue5, KeyboardAction.SetHotCue6, KeyboardAction.SetHotCue7, KeyboardAction.SetHotCue8,
            KeyboardAction.LoopIn,     KeyboardAction.LoopOut,     KeyboardAction.LoopExit,
            KeyboardAction.LoopMoveForward, KeyboardAction.LoopMoveBack,
            KeyboardAction.HalfLoop, KeyboardAction.DoubleLoop,
            KeyboardAction.LoopRoll1, KeyboardAction.LoopRoll2, KeyboardAction.LoopRoll4, KeyboardAction.LoopRoll8,
            KeyboardAction.BeatJumpForward1,  KeyboardAction.BeatJumpBack1,
            KeyboardAction.BeatJumpForward2,  KeyboardAction.BeatJumpBack2,
            KeyboardAction.BeatJumpForward4,  KeyboardAction.BeatJumpBack4,
            KeyboardAction.BeatJumpForward8,  KeyboardAction.BeatJumpBack8,
            KeyboardAction.BeatJumpForward16, KeyboardAction.BeatJumpBack16,
            KeyboardAction.BeatJumpForward32, KeyboardAction.BeatJumpBack32,
            KeyboardAction.PitchBendUp,    KeyboardAction.PitchBendDown,
            KeyboardAction.TempoUpSmall,   KeyboardAction.TempoDownSmall,
            KeyboardAction.TempoUpLarge,   KeyboardAction.TempoDownLarge,
            KeyboardAction.Sync,           KeyboardAction.MasterSync,
            KeyboardAction.SlipMode,       KeyboardAction.Reverse,    KeyboardAction.SlipReverse,
            KeyboardAction.Quantize,
            KeyboardAction.KeyShiftUp,     KeyboardAction.KeyShiftDown,
            KeyboardAction.KeyLock,
            KeyboardAction.JumpToBeginning, KeyboardAction.JumpForward, KeyboardAction.JumpBackward,
            KeyboardAction.AutoCue, KeyboardAction.VinylMode, KeyboardAction.TempoRange,
            KeyboardAction.KeyReset, KeyboardAction.AutoBeatLoop,
        });

        Add(ActionCategory.Mixer, new[]
        {
            KeyboardAction.VolumeUp,       KeyboardAction.VolumeDown,
            KeyboardAction.EqHighUp,       KeyboardAction.EqHighDown,
            KeyboardAction.EqMidUp,        KeyboardAction.EqMidDown,
            KeyboardAction.EqLowUp,        KeyboardAction.EqLowDown,
            KeyboardAction.FilterUp,       KeyboardAction.FilterDown,
            KeyboardAction.CrossfaderLeft, KeyboardAction.CrossfaderRight,
            KeyboardAction.HeadphoneCue,
        });

        Add(ActionCategory.Browser, new[]
        {
            KeyboardAction.BrowseUp,            KeyboardAction.BrowseDown,
            KeyboardAction.LoadToDeck1,         KeyboardAction.LoadToDeck2,
            KeyboardAction.LoadToDeck3,         KeyboardAction.LoadToDeck4,
            KeyboardAction.SearchFocus,         KeyboardAction.TagList,
            KeyboardAction.PlaylistNavigateUp,  KeyboardAction.PlaylistNavigateDown,
        });

        Add(ActionCategory.FX, new[]
        {
            KeyboardAction.Fx1Toggle,    KeyboardAction.Fx2Toggle,    KeyboardAction.Fx3Toggle,
            KeyboardAction.Fx1ParamUp,   KeyboardAction.Fx1ParamDown,
            KeyboardAction.Fx2ParamUp,   KeyboardAction.Fx2ParamDown,
            KeyboardAction.Fx3ParamUp,   KeyboardAction.Fx3ParamDown,
        });

        Add(ActionCategory.Global, new[]
        {
            KeyboardAction.SearchFocus,
            KeyboardAction.OpenCommandSearch,
            KeyboardAction.NavigateHome,
            KeyboardAction.NavigateSearch,
            KeyboardAction.NavigateLibrary,
            KeyboardAction.NavigateDownloads,
            KeyboardAction.NavigateSettings,
            KeyboardAction.OpenSettings,
            KeyboardAction.NavigateBack,
            KeyboardAction.NavigateForward,
        });

        Add(ActionCategory.Window, new[]
        {
            KeyboardAction.TogglePlayer,
            KeyboardAction.ToggleMiniPlayer,
            KeyboardAction.ToggleNavigation,
            KeyboardAction.ToggleTheaterMode,
            KeyboardAction.ToggleTopBar,
            KeyboardAction.TogglePerformanceOverlay,
            KeyboardAction.SendFeedback,
            KeyboardAction.ShowKeyboardOverlay,
        });

        return map;
    }
}
