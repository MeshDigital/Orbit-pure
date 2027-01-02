using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>The parts of DOCS/UI_DESIGN_SYSTEM.md a test can check: readable text, styled tabs, calm data bars.</summary>
public class UiVisualContractGuardTests
{
    private const double MinimumTextContrast = 4.5; // WCAG AA for normal text

    /// <summary>Bg0-Bg3 carry running text. Bg4/Bg5 are hover and pressed fills, whose text is Text0/Text1.</summary>
    [Theory]
    [InlineData("Dark", "ColorText0", 5)]
    [InlineData("Dark", "ColorText1", 5)]
    [InlineData("Dark", "ColorText2", 3)]
    [InlineData("Dark", "ColorText3", 3)]
    [InlineData("Light", "ColorText0", 5)]
    [InlineData("Light", "ColorText1", 5)]
    [InlineData("Light", "ColorText2", 3)]
    [InlineData("Light", "ColorText3", 3)]
    public void Text_IsReadableOnEverySurface(string theme, string text, int highestSurface)
    {
        var colors = TokenColors(theme);
        for (var i = 0; i <= highestSurface; i++)
        {
            var contrast = Contrast(colors[text], colors[$"ColorBase{i}"]);
            Assert.True(contrast >= MinimumTextContrast,
                string.Create(CultureInfo.InvariantCulture, $"{theme}: {text} on ColorBase{i} is {contrast:F2}:1, needs {MinimumTextContrast}:1"));
        }
    }

    /// <summary>Neighbouring surfaces used to differ by 1.05:1, so only hairlines told them apart.</summary>
    [Fact]
    public void EachSurface_IsVisiblyLighterThanTheOneBelow()
    {
        var colors = TokenColors("Dark");
        for (var i = 1; i <= 5; i++)
        {
            Assert.True(Luminance(colors[$"ColorBase{i}"]) > Luminance(colors[$"ColorBase{i - 1}"]));
            var step = Contrast(colors[$"ColorBase{i}"], colors[$"ColorBase{i - 1}"]);
            Assert.True(step >= 1.08, string.Create(CultureInfo.InvariantCulture, $"ColorBase{i} is only {step:F2}:1 above ColorBase{i - 1}"));
        }
    }

    /// <summary>Light: a page on the shell, white cards on the page, then fills that get darker.</summary>
    [Fact]
    public void LightSurfaces_AreVisiblyDifferent()
    {
        var colors = TokenColors("Light");
        foreach (var (a, b) in new[] { (0, 1), (1, 2), (2, 3), (3, 4), (4, 5) })
            Assert.True(Contrast(colors[$"ColorBase{a}"], colors[$"ColorBase{b}"]) >= 1.08, $"ColorBase{a} and ColorBase{b} look the same");
    }

    /// <summary>Views that float over other content. Glass anywhere else puts text on whatever is behind it.</summary>
    private static readonly HashSet<string> FloatingViews = new(StringComparer.Ordinal)
    {
        "ExpandedPlayerView.axaml", "MiniPlayerWindow.axaml", "PlayerDeck.axaml",
    };

    private static readonly Regex GlassUse = new(
        @"BrushGlass\w*|GlassBackgroundBrush|ColorGlass\w*|\bClasses(?:\.glass)?\s*=\s*""(?:[^""{]*\s)?glass(?:\s[^""]*)?""|\bClasses\.glass\b", RegexOptions.Compiled);

    /// <summary>Lists, cards, panels and pages are solid; only what floats may be see-through.</summary>
    [Fact]
    public void Glass_IsOnlyOnFloatingSurfaces()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoGuard.Root, "Views"), "*.axaml", SearchOption.AllDirectories))
        {
            if (FloatingViews.Contains(Path.GetFileName(file))) continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                if (GlassUse.IsMatch(lines[i])) offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.True(offenders.Count == 0, "Glass belongs on floating surfaces only (UI_DESIGN_SYSTEM.md):\n" + string.Join("\n", offenders));
    }

    /// <summary>The other half of the rule: what floats really is on the glass layer. It once was all solid, unnoticed.</summary>
    [Theory]
    [InlineData("PlayerDeck.axaml", "x:Name=\"DeckSurface\" Background=\"{StaticResource BrushDeck}\"")]
    [InlineData("MiniPlayerWindow.axaml", "<Border Background=\"{StaticResource BrushFloat}\"")]
    [InlineData("LibraryPage.axaml", "<Border Classes=\"float\" Grid.Row=\"1\" IsVisible=\"{Binding Tracks.HasSelectedTracks}\"")]
    [InlineData("MainWindow.axaml", "<Border Classes=\"float\"")]
    [InlineData("CommandSearchView.axaml", "<Border Classes=\"dialog\"")]
    public void FloatingSurfaces_AreGlass(string view, string surface)
    {
        var file = RepoGuard.ViewAxamlFiles().Single(f => Path.GetFileName(f) == view);
        Assert.Contains(surface, File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryDialogWindow_IsOnTheFloatingLayer()
    {
        var bare = Elements("Window").Where(e => e.Where.Contains("Dialog.axaml", StringComparison.Ordinal))
            .Where(e => !e.Tag.Contains("Classes=\"float\"", StringComparison.Ordinal) || e.Tag.Contains(" Background=", StringComparison.Ordinal))
            .Select(e => e.Where).ToList();
        Assert.True(bare.Count == 0, "Dialog windows use Classes=\"float\" and no Background of their own: " + string.Join(", ", bare));
    }

    /// <summary>The player bar's fill is the most see-through one, made for the window's own backdrop. Over a page it is unreadable.</summary>
    [Fact]
    public void DeckBrush_IsOnlyUsedByThePlayerDeck()
    {
        var others = RepoGuard.ViewAxamlFiles()
            .Where(f => Path.GetFileName(f) != "PlayerDeck.axaml" && File.ReadAllText(f).Contains("BrushDeck", StringComparison.Ordinal))
            .Select(RepoGuard.Rel).ToList();
        Assert.True(others.Count == 0, "BrushDeck used outside the player bar: " + string.Join(", ", others));
    }

    /// <summary>
    /// Text on glass over a hard backdrop. Pop-ups lie over pages, so over their brightest or darkest text; the player
    /// bar lies on the window, which Windows keeps near the theme's own dark or light, so over the furthest surface.
    /// </summary>
    [Theory]
    [InlineData("Dark", "ColorFloat", "ColorText0")]
    [InlineData("Dark", "ColorFloatTop", "ColorText0")]
    [InlineData("Dark", "ColorDeck", "ColorBase4")]
    [InlineData("Light", "ColorFloat", "ColorText0")]
    [InlineData("Light", "ColorFloatTop", "ColorText0")]
    [InlineData("Light", "ColorDeck", "ColorBase4")]
    public void Text_IsReadableOnGlass(string theme, string glass, string backdrop)
    {
        var colors = TokenColors(theme);
        var fill = Regex.Match(ThemeBlock(theme), $@"""{glass}"">#(?<a>[0-9A-F]{{2}})(?<rgb>[0-9A-F]{{6}})<");
        Assert.True(fill.Success, $"{theme} {glass} is not see-through");
        var alpha = int.Parse(fill.Groups["a"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var surface = string.Concat(new[] { 0, 2, 4 }.Select(i =>
        {
            int Part(string hex) => int.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return ((int)Math.Round(Part(fill.Groups["rgb"].Value) * alpha + Part(colors[backdrop]) * (1 - alpha))).ToString("X2", CultureInfo.InvariantCulture);
        }));
        foreach (var text in new[] { "ColorText0", "ColorText1", "ColorText2", "ColorText3" })
            Assert.True(Contrast(colors[text], surface) >= MinimumTextContrast,
                string.Create(CultureInfo.InvariantCulture, $"{theme}: {text} on {glass} is {Contrast(colors[text], surface):F2}:1"));
    }

    /// <summary>Glass on glass turns to mud: a glass control may not sit inside a glass panel.</summary>
    [Fact]
    public void Glass_IsNeverOnGlass()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoGuard.Root, "Views"), "*.axaml", SearchOption.AllDirectories))
        {
            foreach (var panel in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants().Where(IsGlassPanel))
                offenders.AddRange(panel.Descendants().Where(IsGlassPanel)
                    .Select(inner => $"{Path.GetFileName(file)}:{((IXmlLineInfo)inner).LineNumber}"));
        }
        Assert.True(offenders.Count == 0, "A glass panel sits inside a glass panel: " + string.Join(", ", offenders));
    }

    private static bool IsGlassPanel(XElement e) =>
        e.Name.LocalName == "Border"
        && ((e.Attribute("Classes")?.Value.Split(' ').Contains("glass") ?? false)
            || (e.Attribute("Background")?.Value.Contains("Glass", StringComparison.Ordinal) ?? false));

    /// <summary>Status colours are used as text, on every surface that carries running text.</summary>
    [Theory]
    [InlineData("ColorAccent")]
    [InlineData("ColorSuccess")]
    [InlineData("ColorWarning")]
    [InlineData("ColorError")]
    [InlineData("ColorInfo")]
    public void LightStatusText_IsReadable(string text)
    {
        var colors = TokenColors("Light");
        for (var i = 0; i <= 3; i++)
            Assert.True(Contrast(colors[text], colors[$"ColorBase{i}"]) >= MinimumTextContrast, $"{text} on ColorBase{i} is {Contrast(colors[text], colors[$"ColorBase{i}"]):F2}:1");
        Assert.True(Contrast(colors["ColorOnAccent"], colors["ColorAccent"]) >= MinimumTextContrast);
    }

    /// <summary>A name in only one theme would crash or vanish in the other; a fixed colour in Brushes would ignore the theme.</summary>
    [Fact]
    public void BothThemes_HaveTheSameNames_AndBrushesNameNoColour()
    {
        static IEnumerable<string> Names(string theme) => Regex.Matches(ThemeBlock(theme), @"<Color x:Key=""(\w+)""").Select(m => m.Groups[1].Value).Order();
        Assert.Equal(Names("Dark"), Names("Light"));
        var brushes = Regex.Replace(File.ReadAllText(Path.Combine(RepoGuard.Root, "Themes", "Brushes.axaml")), "<!--.*?-->", "", RegexOptions.Singleline);
        Assert.DoesNotMatch(@"Color=""#", brushes);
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

    private static Dictionary<string, string> TokenColors(string theme) =>
        Regex.Matches(ThemeBlock(theme), @"<Color x:Key=""(?<key>\w+)"">#(?<hex>[0-9A-Fa-f]{6})</Color>")
            .ToDictionary(m => m.Groups["key"].Value, m => m.Groups["hex"].Value);

    private static string ThemeBlock(string theme)
    {
        var block = Regex.Match(File.ReadAllText(Path.Combine(RepoGuard.Root, "Themes", "DesignTokens.axaml")),
            $@"<ResourceDictionary x:Key=""{theme}"">.*?</ResourceDictionary>", RegexOptions.Singleline);
        Assert.True(block.Success, $"No {theme} colours in DesignTokens.axaml");
        return block.Value;
    }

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
