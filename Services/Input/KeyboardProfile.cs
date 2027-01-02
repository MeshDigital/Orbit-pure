using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Input;

namespace SLSKDONET.Services.Input;

/// <summary>Built-in preset identifiers.</summary>
public enum BuiltInPreset
{
    OrbitDefault
}

/// <summary>
/// A named collection of <see cref="KeyboardBinding"/>s that can be serialised to/from JSON
/// and saved to disk (Epic #119, Task 3).
/// </summary>
public class KeyboardProfile
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string Name        { get; set; } = "Orbit Default";
    public string Version     { get; set; } = "1.0";
    public string Description { get; set; } = "";

    public List<KeyboardBinding> Bindings { get; set; } = new();

    // ─── JSON I/O ─────────────────────────────────────────────────────────────

    public string ToJson() => JsonSerializer.Serialize(this, _jsonOptions);

    public static KeyboardProfile FromJson(string json) =>
        JsonSerializer.Deserialize<KeyboardProfile>(json, _jsonOptions)
        ?? throw new InvalidOperationException("Failed to deserialize keyboard profile.");

    public void SaveToFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToJson());
    }

    public static KeyboardProfile LoadFromFile(string path) =>
        FromJson(File.ReadAllText(path));

    // ─── Built-in presets ─────────────────────────────────────────────────────

    public static KeyboardProfile GetBuiltIn(BuiltInPreset preset) => preset switch
    {
        _ => CreateOrbitDefaultPreset()
    };

    // ── Orbit Default ──────────────────────────────────────────────────────────
    // Single source of truth for global app shortcuts.

    private static KeyboardProfile CreateOrbitDefaultPreset()
    {
        var bindings = new List<KeyboardBinding>
        {
            // Playback
            Bind(Key.Space, KeyModifiers.None, 0, KeyboardAction.PlayPause),
            Bind(Key.Left, KeyModifiers.None, 0, KeyboardAction.SeekBackward),
            Bind(Key.Right, KeyModifiers.None, 0, KeyboardAction.SeekForward),

            // Search focus
            Bind(Key.F, KeyModifiers.Control, 0, KeyboardAction.SearchFocus),
            Bind(Key.K, KeyModifiers.Control, 0, KeyboardAction.OpenCommandSearch),

            // Global navigation
            Bind(Key.D1, KeyModifiers.Control, 0, KeyboardAction.NavigateHome),
            Bind(Key.D2, KeyModifiers.Control, 0, KeyboardAction.NavigateSearch),
            Bind(Key.D3, KeyModifiers.Control, 0, KeyboardAction.NavigateLibrary),
            Bind(Key.D4, KeyModifiers.Control, 0, KeyboardAction.NavigateDownloads),
            Bind(Key.D5, KeyModifiers.Control, 0, KeyboardAction.NavigateSettings),
            Bind(Key.Left, KeyModifiers.Alt, 0, KeyboardAction.NavigateBack),
            Bind(Key.Right, KeyModifiers.Alt, 0, KeyboardAction.NavigateForward),

            // Window & chrome
            Bind(Key.P, KeyModifiers.Control, 0, KeyboardAction.TogglePlayer),
            Bind(Key.M, KeyModifiers.Control, 0, KeyboardAction.ToggleMiniPlayer),
            Bind(Key.N, KeyModifiers.Control, 0, KeyboardAction.ToggleNavigation),
            Bind(Key.F10, KeyModifiers.None, 0, KeyboardAction.ToggleTheaterMode),
            Bind(Key.F11, KeyModifiers.None, 0, KeyboardAction.ToggleTopBar),
            Bind(Key.F12, KeyModifiers.None, 0, KeyboardAction.TogglePerformanceOverlay),
            Bind(Key.F, KeyModifiers.Control | KeyModifiers.Shift, 0, KeyboardAction.SendFeedback),
            Bind(Key.F1, KeyModifiers.Control, 0, KeyboardAction.ShowKeyboardOverlay),
        };

        return new KeyboardProfile
        {
            Name = "Orbit Default",
            Version = "2.2",
            Description = "Default ORBIT shortcuts: Space=Play/Pause, Left/Right=Seek 10s, Ctrl+F=Focus Search, Ctrl+1–5=Navigation, Alt+Left/Right=Back/Forward, Ctrl+F1=Shortcuts.",
            Bindings = bindings
        };
    }

    /// <summary>
    /// Upgrades a v1.0 auto-saved profile loaded from disk so newly exposed window shortcuts
    /// (Left/Right seek, Alt+arrows history, Ctrl+P/N, F10–F12, Ctrl+Shift+F) appear in
    /// Settings → Shortcuts and the Ctrl+F1 overlay without overwriting customized keys.
    /// </summary>
    public static bool MigrateLegacyDefaults(KeyboardProfile profile)
    {
        bool isV1 = string.Equals(profile.Version, "1.0", StringComparison.OrdinalIgnoreCase);
        bool isV20 = string.Equals(profile.Version, "2.0", StringComparison.OrdinalIgnoreCase);
        if (!isV1 && !isV20 && !string.Equals(profile.Version, "2.1", StringComparison.OrdinalIgnoreCase))
            return false;

        // A 2.x profile already had the rest: a shortcut missing there was removed on purpose.
        var defaults = CreateOrbitDefaultPreset().Bindings
            .FindAll(b => isV1 || b.Action == KeyboardAction.OpenCommandSearch
                || (isV20 && b.Action == KeyboardAction.ToggleMiniPlayer));
        foreach (var def in defaults)
        {
            bool hasAction = profile.Bindings.Exists(b => b.Action == def.Action);
            if (hasAction) continue;

            bool keyClaimedByLiveAction = profile.Bindings.Exists(b =>
                b.Deck == 0 && b.Matches(def.Key, def.Modifiers) && KeyboardActionInfo.IsLive(b.Action));
            if (keyClaimedByLiveAction) continue;

            profile.Bindings.Add(new KeyboardBinding
            {
                Key = def.Key,
                Modifiers = def.Modifiers,
                Deck = def.Deck,
                Action = def.Action,
            });
        }

        profile.Version = "2.2";
        return true;
    }

    // ─── Factory helper ───────────────────────────────────────────────────────

    private static KeyboardBinding Bind(Key key, KeyModifiers mods, int deck, KeyboardAction action) =>
        new() { Key = key, Modifiers = mods, Deck = deck, Action = action };
}
