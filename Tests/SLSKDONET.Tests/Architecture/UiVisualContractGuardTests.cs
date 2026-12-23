using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>The parts of DOCS/UI_DESIGN_SYSTEM.md a test can check: readable text, styled tabs, calm data bars.</summary>
public class UiVisualContractGuardTests
{
    private const double MinimumTextContrast = 4.5; // WCAG AA for normal text

    /// <summary>Bg0-Bg3 carry running text. Bg4/Bg5 are hover and pressed fills, whose text is Text0/Text1.</summary>
    [Theory]
    [InlineData("ColorText0", 5)]
    [InlineData("ColorText1", 5)]
    [InlineData("ColorText2", 3)]
    [InlineData("ColorText3", 3)]
    public void Text_IsReadableOnEverySurface(string text, int highestSurface)
    {
        var colors = TokenColors();
        for (var i = 0; i <= highestSurface; i++)
        {
            var contrast = Contrast(colors[text], colors[$"ColorBase{i}"]);
            Assert.True(contrast >= MinimumTextContrast,
                string.Create(CultureInfo.InvariantCulture, $"{text} on ColorBase{i} is {contrast:F2}:1, needs {MinimumTextContrast}:1"));
        }
    }

    /// <summary>Neighbouring surfaces used to differ by 1.05:1, so only hairlines told them apart.</summary>
    [Fact]
    public void EachSurface_IsVisiblyLighterThanTheOneBelow()
    {
        var colors = TokenColors();
        for (var i = 1; i <= 5; i++)
        {
            Assert.True(Luminance(colors[$"ColorBase{i}"]) > Luminance(colors[$"ColorBase{i - 1}"]));
            var step = Contrast(colors[$"ColorBase{i}"], colors[$"ColorBase{i - 1}"]);
            Assert.True(step >= 1.08, string.Create(CultureInfo.InvariantCulture, $"ColorBase{i} is only {step:F2}:1 above ColorBase{i - 1}"));
        }
    }

    /// <summary>The shell brush is see-through, so on any other surface it would show whatever is behind it.</summary>
    [Fact]
    public void ShellBrush_IsOnlyUsedByTheMainWindowShell()
    {
        var others = RepoGuard.ViewAxamlFiles()
            .Where(f => Path.GetFileName(f) != "MainWindow.axaml" && File.ReadAllText(f).Contains("BrushShell", StringComparison.Ordinal))
            .Select(RepoGuard.Rel).ToList();
        Assert.True(others.Count == 0, "BrushShell used outside the shell: " + string.Join(", ", others));
    }

    [Fact]
    public void EveryTabControl_HasATabStyle()
    {
        var bare = Elements("TabControl").Where(e => !e.Tag.Contains("Classes=\"tabs-", StringComparison.Ordinal)).Select(e => e.Where).ToList();
        Assert.True(bare.Count == 0, "TabControl without Classes=\"tabs-underline\" shows Fluent's oversized headers: " + string.Join(", ", bare));
    }

    /// <summary>Teal means "action" or "running now". A measured value is data, so its bar is neutral.</summary>
    [Fact]
    public void MeasuredValueBars_AreNotAccentColoured()
    {
        var measured = new Regex(@"\sValue=""\{Binding [\w.]*(Energy|EnergyValue|EnergyScore|Danceability|Valence\w*|Confidence|\w+Score)[,}]");
        var teal = Elements("ProgressBar")
            .Where(e => e.Tag.Contains("Classes=\"meter", StringComparison.Ordinal) && measured.IsMatch(e.Tag))
            .Where(e => !Regex.IsMatch(e.Tag, @"Classes=""meter[^""]*\b(neutral|success|warning|error|info)\b"))
            .Select(e => e.Where).ToList();
        Assert.True(teal.Count == 0, "Use Classes=\"meter neutral\" for measured values: " + string.Join(", ", teal));
    }

    private static IEnumerable<(string Tag, string Where)> Elements(string name)
    {
        foreach (var file in RepoGuard.ViewAxamlFiles())
        {
            var text = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(text, $@"<{name}(?=[\s/>])[^>]*>"))
                yield return (m.Value, $"{RepoGuard.Rel(file)}:{text.AsSpan(0, m.Index).Count('\n') + 1}");
        }
    }

    private static Dictionary<string, string> TokenColors() =>
        Regex.Matches(File.ReadAllText(Path.Combine(RepoGuard.Root, "Themes", "DesignTokens.axaml")),
                @"<Color x:Key=""(?<key>\w+)"">#(?<hex>[0-9A-Fa-f]{6})</Color>")
            .ToDictionary(m => m.Groups["key"].Value, m => m.Groups["hex"].Value);

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
    }
}
