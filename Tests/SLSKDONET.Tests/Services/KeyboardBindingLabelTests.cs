using System.Linq;
using Avalonia.Input;
using SLSKDONET.Services.Input;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>Settings → Shortcuts showed "Ctrl+D2 [Global] → NavigateLibrary" where it meant "Ctrl+2".</summary>
public class KeyboardBindingLabelTests
{
    [Theory]
    [InlineData(Key.Space, KeyModifiers.None, 0, "Space")]
    [InlineData(Key.D2, KeyModifiers.Control, 0, "Ctrl+2")]
    [InlineData(Key.OemCloseBrackets, KeyModifiers.None, 0, "]")]
    [InlineData(Key.Oem4, KeyModifiers.Shift, 0, "Shift+[")]
    [InlineData(Key.Return, KeyModifiers.None, 0, "Enter")]
    [InlineData(Key.Left, KeyModifiers.Control, 0, "Ctrl+←")]
    [InlineData(Key.NumPad5, KeyModifiers.None, 0, "Num 5")]
    [InlineData(Key.Q, KeyModifiers.None, 2, "Q · Deck 2")]
    public void KeyLabel_IsWhatTheKeyboardSays(Key key, KeyModifiers modifiers, int deck, string expected)
        => Assert.Equal(expected, new KeyboardBinding { Key = key, Modifiers = modifiers, Deck = deck }.KeyLabel);

    [Fact]
    public void HoldingOnlyAModifier_ShowsItOnce()
        => Assert.Equal("Ctrl + Shift", KeyboardBinding.Format(Key.LeftShift, KeyModifiers.Control | KeyModifiers.Shift, " + "));

    [Fact]
    public void NoPreset_ShowsAnInternalKeyName()
    {
        var labels = System.Enum.GetValues<BuiltInPreset>()
            .SelectMany(p => KeyboardProfile.GetBuiltIn(p).Bindings)
            .Select(b => b.KeyLabel);
        Assert.All(labels, l => Assert.DoesNotContain("Oem", l));
    }
}
