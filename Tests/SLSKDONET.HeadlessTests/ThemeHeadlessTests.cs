using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using SLSKDONET.Configuration;
using SLSKDONET.Utils;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>UI uplift U7 (#811) in the real main window: the theme changes at once, and light is readable.</summary>
[Collection("HeadlessMainWindow")]
public sealed class ThemeHeadlessTests
{
    [Fact]
    public void Switching_ChangesTheOpenPage_AndKeepsTheSettingsTab() => WithThemes(s =>
    {
        s.MainVm.NavigateSettingsCommand.Execute(null);
        s.PumpUi(20);
        var tabs = ((Control)s.MainVm.CurrentPage!).GetVisualDescendants().OfType<TabControl>().First(t => t.Classes.Contains("tabs-side"));
        var appearance = tabs.Items.OfType<TabItem>().Single(t => t.Header as string == "Appearance");
        tabs.SelectedItem = appearance;
        s.PumpUi(10);
        var text = ((Control)s.MainVm.CurrentPage!).GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Reduce motion");
        var dark = ColorOf(text.Foreground);

        Use(s, AppThemeChoice.Light);
        Assert.True(Luminance(ColorOf(text.Foreground)) < Luminance(dark) / 4);
        Assert.Same(appearance, tabs.SelectedItem);
        Assert.True(tabs.IsAttachedToVisualTree());

        Use(s, AppThemeChoice.Dark);
        Assert.Equal(dark, ColorOf(text.Foreground));
    });

    [Fact]
    public void DarkScope_StaysDarkInTheLightTheme() => WithThemes(s =>
    {
        var player = s.Window.GetVisualDescendants().OfType<ExpandedPlayerView>().FirstOrDefault() ?? new ExpandedPlayerView();
        Color Text0() => ColorOf((IBrush)player.FindResource(player.ActualThemeVariant, "BrushText0")!);
        var dark = Text0();
        Use(s, AppThemeChoice.Light);
        Assert.Equal(ThemeVariant.Dark, player.ActualThemeVariant);
        Assert.Equal(dark, Text0());
        Assert.NotEqual(dark, ColorOf((IBrush)s.Window.FindResource("BrushText0")!));
    });

    [Fact]
    public void GenreGalaxy_FollowsTheTheme_WhileHomeIsOpen() => WithThemes(s =>
    {
        s.Navigation.NavigateTo("Home");
        s.PumpUi(20);
        var galaxy = s.Window.GetVisualDescendants().OfType<SLSKDONET.Views.Avalonia.Controls.GenreGalaxyCanvas>().First();
        Assert.True(galaxy.TextColor.Red > 200, $"{galaxy.TextColor} in dark");
        Use(s, AppThemeChoice.Light);
        Assert.True(galaxy.TextColor.Red < 60, $"{galaxy.TextColor} in light");
    });

    [Fact]
    public void GlassSwitch_MakesEveryFloatingSurfaceSolid_InBothThemes() => WithThemes(s =>
    {
        IEnumerable<(string Name, Color Color)> Fills()
        {
            yield return ("BrushDeck", ColorOf((IBrush)s.Window.FindResource("BrushDeck")!));
            yield return ("MenuFlyoutPresenterBackground", ColorOf((IBrush)s.Window.FindResource("MenuFlyoutPresenterBackground")!));
            foreach (var stop in ((IGradientBrush)s.Window.FindResource("BrushFloat")!).GradientStops) yield return ("BrushFloat", stop.Color);
        }

        try
        {
            foreach (var theme in new[] { AppThemeChoice.Dark, AppThemeChoice.Light })
            {
                Use(s, theme);
                AppGlass.Apply(true);
                s.PumpUi(5);
                var glass = Fills().ToList();
                Assert.All(glass, f => Assert.True(f.Color.A < 255, $"{theme} {f.Name} is solid with Glass on"));
                AppGlass.Apply(false);
                s.PumpUi(5);
                Assert.All(Fills(), f => Assert.True(f.Color.A == 255, $"{theme} {f.Name} is see-through with Glass off"));
                AppGlass.Apply(true);
                s.PumpUi(5);
                Assert.Equal(glass, Fills().ToList());
            }
        }
        finally { AppGlass.Apply(true); }
    });

    [Fact]
    public void ColoursNamedInCode_FollowTheTheme() => WithThemes(s =>
    {
        var brush = ThemedBrush.Of(Colors.Gold);
        Assert.Equal(Colors.Gold, ColorOf(brush));
        Use(s, AppThemeChoice.Light);
        Assert.Same(brush, ThemedBrush.Of(Colors.Gold));
        Assert.True(ReadableText.Contrast(ColorOf(brush), Color.Parse("#C7DBD9")) >= 4.5); // a selected row
        Use(s, AppThemeChoice.Dark);
        Assert.Equal(Colors.Gold, ColorOf(brush));
    });

    /// <summary>Every enabled text on the main pages, as really shown, against the surfaces behind it.</summary>
    [Fact]
    public void LightText_IsReadableOnTheMainPages() => WithThemes(s =>
    {
        Use(s, AppThemeChoice.Light);
        var poor = new SortedSet<string>();
        var seen = 0;
        var cover = s.Window.FindResource("BrushOnCover");
        Assert.NotNull(cover);
        foreach (var (page, go) in new[]
        {
            ("Home", s.MainVm.NavigateHomeCommand), ("Library", s.MainVm.NavigateLibraryCommand), ("Search", s.MainVm.NavigateSearchCommand),
            ("Settings", s.MainVm.NavigateSettingsCommand),
        })
        {
            go.Execute(null);
            for (var i = 0; i < 20; i++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); s.PumpUi(2); }
            var tabs = ((Control)s.MainVm.CurrentPage!).GetVisualDescendants().OfType<TabControl>().FirstOrDefault(t => t.Classes.Contains("tabs-side"));
            for (var tab = 0; tab < (tabs?.ItemCount ?? 1); tab++)
            {
                if (tabs != null) { tabs.SelectedIndex = tab; s.PumpUi(10); }
                foreach (var text in s.Window.GetVisualDescendants().OfType<TextBlock>())
                {
                    if (!text.IsEffectivelyVisible || !text.IsEffectivelyEnabled || string.IsNullOrWhiteSpace(text.Text)) continue;
                    // A generated cover: a decorative letter, the same in both themes, beside the title itself.
                    if (text.Text!.Length == 1 && ReferenceEquals(text.Foreground, cover)) continue;
                    if (Shown(text) is not var (front, behind)) continue;
                    seen++;
                    var contrast = ReadableText.Contrast(front, behind);
                    if (contrast < 4.45) poor.Add($"{page}: \"{text.Text}\" {front} on {behind} = {contrast:F2}");
                }
            }
        }
        Assert.True(seen > 150, $"only {seen} texts found");
        Assert.True(poor.Count == 0, string.Join("\n", poor));
    });

    /// <summary>Text colour and the colour behind it, or null over a picture or gradient.</summary>
    private static (Color Front, Color Behind)? Shown(TextBlock text)
    {
        if (text.Foreground is not ISolidColorBrush foreground) return null;
        var layers = new List<Color>();
        double opacity = foreground.Opacity;
        foreach (var visual in text.GetSelfAndVisualAncestors())
        {
            opacity *= visual.Opacity;
            var background = visual switch
            {
                Border b => b.Background, ContentPresenter c => c.Background, Panel p => p.Background, TextBlock t => t.Background,
                Window w => w.Background, _ => null,
            };
            if (background is null) continue;
            if (background is not ISolidColorBrush solid) return null;
            var color = solid.Color;
            layers.Add(Color.FromArgb((byte)(color.A * solid.Opacity), color.R, color.G, color.B));
            if (layers[^1].A == 255) break;
        }
        var behind = Color.Parse("#F3F4F6");
        for (var i = layers.Count - 1; i >= 0; i--) behind = Over(layers[i], layers[i].A / 255.0, behind);
        return (Over(foreground.Color, foreground.Color.A / 255.0 * opacity, behind), behind);
    }

    private static Color Over(Color top, double alpha, Color below)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(a * alpha + b * (1 - alpha));
        return Color.FromRgb(Mix(top.R, below.R), Mix(top.G, below.G), Mix(top.B, below.B));
    }

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;

    private static double Luminance(Color color) => 1.05 / ReadableText.Contrast(color, Colors.White) - 0.05;

    private static void Use(HeadlessSession s, AppThemeChoice theme)
    {
        AppTheme.Apply(theme);
        s.PumpUi(5);
    }

    private static void WithThemes(Action<HeadlessSession> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        Use(s, AppThemeChoice.Dark);
        try { test(s); }
        finally
        {
            Use(s, AppThemeChoice.Dark);
            s.Reset();
        }
    });
}
