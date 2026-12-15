using System.Collections.Generic;
using System.Text.Json.Serialization;
using Avalonia.Input;

namespace SLSKDONET.Services.Input;

/// <summary>
/// A single key → action binding (Epic #119, Task 2).
/// </summary>
public record KeyboardBinding : IDJAction
{
    /// <summary>The primary key (Avalonia Key enum).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Key Key { get; init; }

    /// <summary>Required modifier mask (Shift / Ctrl / Alt / None).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public KeyModifiers Modifiers { get; init; }

    /// <summary>0 = Global (focused deck), 1–4 = specific deck slot.</summary>
    public int Deck { get; init; }

    /// <summary>The action this binding triggers.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public KeyboardAction Action { get; init; }

    // IDJAction
    int IDJAction.DeckTarget => Deck;

    // ─── Matching ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns true when the pressed <paramref name="key"/> + <paramref name="modifiers"/>
    /// matches this binding. Strips irrelevant flags (NumLock, Scroll) before comparing.
    /// </summary>
    public bool Matches(Key key, KeyModifiers modifiers)
    {
        const KeyModifiers relevant = KeyModifiers.Shift | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta;
        return Key == key && Modifiers == (modifiers & relevant);
    }

    // ─── Validation ───────────────────────────────────────────────────────────

    /// <summary>Throws if the binding has invalid field values.</summary>
    public void Validate()
    {
        if (Key == Key.None)
            throw new System.ArgumentException("Key cannot be None.", nameof(Key));
        if (Deck is < 0 or > 4)
            throw new System.ArgumentOutOfRangeException(nameof(Deck), "Deck must be 0–4 (0 = Global).");
    }

    // ─── Display ──────────────────────────────────────────────────────────────

    /// <summary>What a user reads on a keycap: "Ctrl+2", "[", "Shift+F1"; plus the deck when it isn't global.</summary>
    [JsonIgnore]
    public string KeyLabel => Deck == 0 ? Format(Key, Modifiers) : $"{Format(Key, Modifiers)} · Deck {Deck}";

    /// <summary>The key names printed on a keyboard, not Avalonia's enum names ("D2", "OemOpenBrackets").</summary>
    public static string Format(Key key, KeyModifiers modifiers, string separator = "+")
    {
        var parts = new List<string>(5);
        if (modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Alt))     parts.Add("Alt");
        if (modifiers.HasFlag(KeyModifiers.Shift))   parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Meta))    parts.Add("Win");

        var isModifierKey = key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;
        if (key != Key.None && !isModifierKey) parts.Add(KeyName(key));
        return string.Join(separator, parts);
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9           => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => $"Num {key - Key.NumPad0}",
        Key.Return           => "Enter",
        Key.Back             => "Backspace",
        Key.Escape           => "Esc",
        Key.PageUp           => "Page Up",
        Key.PageDown         => "Page Down",
        Key.Up               => "↑",
        Key.Down             => "↓",
        Key.Left             => "←",
        Key.Right            => "→",
        Key.OemPeriod        => ".",
        Key.OemComma         => ",",
        Key.OemMinus         => "-",
        Key.OemPlus          => "=",
        Key.OemOpenBrackets  => "[",
        Key.OemCloseBrackets => "]",
        Key.OemSemicolon     => ";",
        Key.OemQuotes        => "'",
        Key.OemQuestion      => "/",
        Key.OemPipe          => "\\",
        Key.OemTilde         => "`",
        _                    => key.ToString()
    };

    /// <summary>For logs: the key, the deck and the action.</summary>
    public override string ToString()
        => $"{Format(Key, Modifiers)} [{(Deck == 0 ? "Global" : $"Deck {Deck}")}] → {Action}";
}
