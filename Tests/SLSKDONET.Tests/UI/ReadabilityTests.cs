using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Media;
using SLSKDONET.Utils;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.UI;

/// <summary>
/// 2026-12-15 UI sweep: white text on gold and orange key badges, and disabled buttons dimmed twice
/// (a dim colour, then 40% opacity), were close to unreadable on every page.
/// </summary>
public class ReadabilityTests
{
    public static TheoryData<string> CamelotKeys()
    {
        var data = new TheoryData<string>();
        foreach (var n in Enumerable.Range(1, 12)) { data.Add($"{n}A"); data.Add($"{n}B"); }
        return data;
    }

    [Theory]
    [MemberData(nameof(CamelotKeys))]
    public void KeyBadgeText_IsReadableOnEveryKeyColour(string camelot)
    {
        var badge = (ISolidColorBrush)PlaylistTrackViewModel.GetHarmonicColor(camelot);
        var text = (ISolidColorBrush)ReadableText.On(badge);

        var contrast = ReadableText.Contrast(text.Color, badge.Color);
        Assert.True(contrast >= 4, $"{camelot}: contrast {contrast:F1}");
    }

    [Fact]
    public void NoKeyColour_KeepsLightText()
        => Assert.Equal(ReadableText.On(null), ReadableText.On(Brushes.Transparent));

    [Fact]
    public void DisabledControls_AreMutedOnce_AndStayReadable()
    {
        var root = RepoRoot();
        var controls = File.ReadAllText(Path.Combine(root, "Themes", "Controls.axaml"));
        foreach (Match style in Regex.Matches(controls, "<Style Selector=\"[^\"]*(Button|chip)[^\"]*:disabled[^\"]*\">(.*?)</Style>", RegexOptions.Singleline))
            Assert.DoesNotContain("\"Opacity\"", style.Value);

        var tokens = File.ReadAllText(Path.Combine(root, "Themes", "DesignTokens.axaml"));
        Color Token(string key) => Color.Parse(Regex.Match(tokens, $"x:Key=\"{key}\">(#[0-9A-Fa-f]+)<").Groups[1].Value);
        // WCAG exempts disabled text; 3:1 is its floor for large text and what we hold ours to.
        Assert.True(ReadableText.Contrast(Token("ColorTextDisabled"), Token("ColorBase3")) >= 3);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "SLSKDONET.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("Could not locate the repo root.");
    }
}
