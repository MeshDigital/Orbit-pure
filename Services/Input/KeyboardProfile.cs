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
    // Single source of truth for global app shortcuts:
    // Space=Play/Pause, Ctrl+F=Focus Search, Ctrl+1..5=Home/Search/Library/Downloads/Settings,
    // Ctrl+F1=Keyboard shortcuts overlay.

    private static KeyboardProfile CreateOrbitDefaultPreset()
    {
        var bindings = new List<KeyboardBinding>
        {
            // Playback
            Bind(Key.Space, KeyModifiers.None, 0, KeyboardAction.PlayPause),

            // Search focus
            Bind(Key.F, KeyModifiers.Control, 0, KeyboardAction.SearchFocus),

            // Global navigation Ctrl+1..5
            Bind(Key.D1, KeyModifiers.Control, 0, KeyboardAction.NavigateHome),
            Bind(Key.D2, KeyModifiers.Control, 0, KeyboardAction.NavigateSearch),
            Bind(Key.D3, KeyModifiers.Control, 0, KeyboardAction.NavigateLibrary),
            Bind(Key.D4, KeyModifiers.Control, 0, KeyboardAction.NavigateDownloads),
            Bind(Key.D5, KeyModifiers.Control, 0, KeyboardAction.NavigateSettings),

            // Keyboard overlay cheat-sheet
            Bind(Key.F1, KeyModifiers.Control, 0, KeyboardAction.ShowKeyboardOverlay),
        };

        return new KeyboardProfile
        {
            Name = "Orbit Default",
            Version = "1.0",
            Description = "Default ORBIT shortcuts: Space=Play/Pause, Ctrl+F=Focus Search, Ctrl+1–5=Navigation, Ctrl+F1=Shortcuts.",
            Bindings = bindings
        };
    }

    // ─── Factory helper ───────────────────────────────────────────────────────

    private static KeyboardBinding Bind(Key key, KeyModifiers mods, int deck, KeyboardAction action) =>
        new() { Key = key, Modifiers = mods, Deck = deck, Action = action };
}
