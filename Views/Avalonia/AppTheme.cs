using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SLSKDONET.Configuration;

namespace SLSKDONET.Views.Avalonia;

/// <summary>Settings → Appearance → Theme. Applies at once: the shared brushes in Themes/Brushes.axaml follow.</summary>
public static class AppTheme
{
    public static void Apply(AppThemeChoice choice)
    {
        if (Application.Current is not { } app) return;
        var wanted = choice switch
        {
            AppThemeChoice.Light => ThemeVariant.Light,
            AppThemeChoice.System => ThemeVariant.Default,
            _ => ThemeVariant.Dark,
        };
        if (app.RequestedThemeVariant == wanted) return;
        app.RequestedThemeVariant = wanted;
    }

    /// <summary>
    /// Controls that draw themselves don't all notice that a brush changed colour, so redraw everything once.
    /// Called once at start-up; also covers Windows switching between light and dark by itself.
    /// </summary>
    public static void RedrawOnChange(Application app) => app.ActualThemeVariantChanged += (_, _) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (app.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            foreach (var window in desktop.Windows)
                foreach (var visual in window.GetSelfAndVisualDescendants()) visual.InvalidateVisual();
        }, DispatcherPriority.Loaded);
}

/// <summary>
/// <c>DarkScope.IsOn="True"</c>: this element and everything in it stays dark in the light theme. For areas over
/// artwork or visuals, and for waveform editors, whose cue, key and frequency colours are made for a dark background.
/// Brings its own copy of the brushes. A separate view file placed inside needs the attribute on its own root too,
/// because StaticResource only looks within its own file. Write it as the first attribute.
/// </summary>
public static class DarkScope
{
    public static readonly AttachedProperty<bool> IsOnProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsOn", typeof(DarkScope));

    public static bool GetIsOn(Control element) => element.GetValue(IsOnProperty);
    public static void SetIsOn(Control element, bool value) => element.SetValue(IsOnProperty, value);

    static DarkScope() => IsOnProperty.Changed.AddClassHandler<Control>((element, e) =>
    {
        if (!e.GetNewValue<bool>()) return; // only ever set in markup
        element.SetValue(ThemeVariantScope.ActualThemeVariantProperty, ThemeVariant.Dark);
        element.Resources.MergedDictionaries.Add(new ResourceInclude((System.Uri?)null) { Source = new System.Uri("avares://ORBIT/Themes/Brushes.axaml") });
    });
}
