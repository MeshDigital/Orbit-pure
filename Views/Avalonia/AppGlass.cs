using System;
using System.Linq;
using Avalonia;
using Avalonia.Markup.Xaml.Styling;

namespace SLSKDONET.Views.Avalonia;

/// <summary>
/// Settings → Appearance → Glass, for the floating layer (player bar, selection bar, toasts, pop-ups, dialogs).
/// Off adds Themes/GlassOff.axaml to the application's own resources, which win over the theme's, so every brush
/// follows at once. The window's Mica is <c>MainWindow.ApplyGlass</c>.
/// </summary>
public static class AppGlass
{
    private static readonly Uri SolidColors = new("avares://ORBIT/Themes/GlassOff.axaml");

    public static void Apply(bool enabled)
    {
        if (Application.Current is not { } app) return;
        var merged = app.Resources.MergedDictionaries;
        var solid = merged.OfType<ResourceInclude>().FirstOrDefault(r => r.Source == SolidColors);
        if (enabled == (solid is null)) return;
        if (solid is null) merged.Add(new ResourceInclude((Uri?)null) { Source = SolidColors });
        else merged.Remove(solid);
    }
}
