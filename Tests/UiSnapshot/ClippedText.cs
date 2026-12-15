using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;

/// <summary>Finds visible text that gets less room than it needs and isn't cut with an ellipsis: "24 trac".</summary>
static class ClippedText
{
    public static IEnumerable<string> Find(Window window, Action pump)
    {
        var found = window.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.TextWrapping == TextWrapping.NoWrap && t.Bounds is { Height: > 0, Width: > 0 })
            .Select(t => (Block: t, Text: TextOf(t), Width: Needed(t)))
            .Where(x => x.Text.Trim().Length > 0 && x.Width > x.Block.Bounds.Width + 1.5)
            .ToList();
        var before = found.Select(x => x.Block.Bounds.Width).ToList();
        foreach (var x in found) x.Block.InvalidateMeasure();
        pump();
        for (int i = 0; i < found.Count; i++)
        {
            var (block, text, width) = found[i];
            var stale = block.Bounds.Width > before[i] + 1;
            if (!stale && block.TextTrimming != TextTrimming.None) continue; // an ellipsis is deliberate
            yield return $"{(stale ? "STALE" : "CUT")} \"{text}\" has {before[i]:0} of {width:0}px{(stale ? $", re-measured {block.Bounds.Width:0}" : "")} [{string.Join(".", block.Classes)}] in {Path(block)}";
        }
    }

    private static string TextOf(TextBlock t) =>
        t.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text ?? "";

    private static double Needed(TextBlock t)
    {
        using var layout = new TextLayout(TextOf(t), new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch), t.FontSize, t.Foreground, letterSpacing: t.LetterSpacing);
        return layout.Width + t.Padding.Left + t.Padding.Right;
    }

    private static string Path(TextBlock t) =>
        string.Join(" < ", t.GetVisualAncestors().OfType<Control>().Take(4).Select(a => a.GetType().Name + (a.Classes.Count > 0 ? "." + string.Join(".", a.Classes.Where(c => c[0] != ':')) : "")));
}
