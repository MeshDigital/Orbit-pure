using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SLSKDONET.Configuration;
using SLSKDONET.Engine.Analysis;

namespace SLSKDONET.Engine.Cueing;

/// <summary>Your drop rule for one genre. A null part isn't set: it falls back to the genre's built-in
/// build-in bars, or to the app-wide [OUT] and after-drop settings.</summary>
/// <param name="Before">Bars before the drop, e.g. "32,16,8"; "none" for no build-in cues.</param>
/// <param name="OutBars">Bars after the last drop where [OUT] goes.</param>
/// <param name="After">Bars after each drop that get a memory cue, e.g. "16,32"; "none" for none.</param>
public sealed record GenreDropRule(string? Before = null, int? OutBars = null, string? After = null)
{
    public bool IsEmpty => Before is null && OutBars is null && After is null;
}

/// <summary>
/// Which cues surround a drop, per genre, while the drop rules are on Auto: the bars before it, the
/// after-drop cues and [OUT]. The cue editors and automatic generation read the same rules.
/// Stored as text in [Cues] GenreDropRules: <c>Drum and Bass=32,16,8|48|16;House=32,16||</c>.
/// </summary>
public static class GenreDropRules
{
    public const string None = "none";
    public const string Other = "Other";

    /// <summary>The genres that can have their own rule.</summary>
    public static IReadOnlyList<string> Genres { get; } = new[]
    {
        "Drum and Bass", "Dubstep", "House", "Techno", "Trance", "Hard Dance", "Hip Hop", "Pop", Other,
    };

    /// <summary>The rule a track's genre falls under; <see cref="Other"/> when it is unknown or has none of its own.</summary>
    public static string KeyFor(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return Other;
        string g = genre.ToLowerInvariant();
        if (Regex.IsMatch(g, @"hip[\s-]?hop|\brap\b|r&b|\brnb\b")) return "Hip Hop";
        if (Regex.IsMatch(g, @"hardstyle|hardcore|hard dance")) return "Hard Dance";
        if (g.Contains("trance")) return "Trance";
        var bucket = GenreTaxonomy.MapFreeText(genre).Bucket;
        if (bucket != GenreBucket.Other) return GenreTaxonomy.CanonicalDisplay(bucket, null);
        return Regex.IsMatch(g, @"\bpop\b|reggaeton|dancehall|afrobeat") ? "Pop" : Other;
    }

    /// <summary>The built-in build-in bars of a genre, as text ("16,8").</summary>
    public static string BuiltInBars(string key) =>
        string.Join(",", DropCountdownCues.ResolveBars(DropCountdownCues.AutoTemplate(key == Other ? null : key, 0), null, 0));

    // ── Reading the settings ────────────────────────────────────────────────────────────────

    /// <summary>The stored rule for a genre; an empty one when there is none or the rules aren't on Auto.</summary>
    public static GenreDropRule RuleFor(AppConfig config, string? genre) =>
        DropCountdownCues.Normalize(config.DropCountdownMode, config.CustomCountdownBars).Mode == DropCountdownCues.Auto
        && Parse(config.GenreDropRules).TryGetValue(KeyFor(genre), out var rule) ? rule : new GenreDropRule();

    /// <summary>Bars before each drop, largest first.</summary>
    public static IReadOnlyList<int> BarsBefore(AppConfig config, string? genre, double bpm) =>
        RuleFor(config, genre).Before is { } own
            ? own == None ? Array.Empty<int>() : DropCountdownCues.ResolveBars(DropCountdownCues.Custom, null, 0, own)
            : DropCountdownCues.ResolveBars(config.DropCountdownMode, genre, bpm, config.CustomCountdownBars);

    public static int OutBars(AppConfig config, string? genre) =>
        Math.Clamp(RuleFor(config, genre).OutBars ?? config.DropOutBarsAfterLastDrop, 4, 128);

    /// <summary>After-drop bars as text ("16,32"; empty for none).</summary>
    public static string AfterText(AppConfig config, string? genre) =>
        RuleFor(config, genre).After is { } own ? own == None ? "" : own : config.DropPostBars ?? "";

    public static IReadOnlyList<int> BarsAfter(AppConfig config, string? genre) =>
        DropCountdownCues.ParsePostDropBars(AfterText(config, genre));

    // ── Storage ─────────────────────────────────────────────────────────────────────────────

    public static Dictionary<string, GenreDropRule> Parse(string? text)
    {
        var rules = new Dictionary<string, GenreDropRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = entry.IndexOf('=');
            if (eq <= 0 || Genres.FirstOrDefault(g => g.Equals(entry[..eq].Trim(), StringComparison.OrdinalIgnoreCase)) is not { } key) continue;
            var parts = entry[(eq + 1)..].Split('|', StringSplitOptions.TrimEntries);
            string? Part(int i) => i < parts.Length && parts[i].Length > 0 ? parts[i] : null;
            var rule = new GenreDropRule(
                Bars(Part(0)),
                int.TryParse(Part(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int o) && o is >= 4 and <= 128 ? o : null,
                Bars(Part(2)));
            if (!rule.IsEmpty) rules[key] = rule;
        }
        return rules;
    }

    public static string Format(IReadOnlyDictionary<string, GenreDropRule> rules) =>
        string.Join(";", Genres.Where(g => rules.TryGetValue(g, out var r) && !r.IsEmpty)
            .Select(g => $"{g}={rules[g].Before}|{rules[g].OutBars?.ToString(CultureInfo.InvariantCulture)}|{rules[g].After}"));

    /// <summary>Typed bars as stored: "none", a clean list, or null for text without a usable number.</summary>
    public static string? Bars(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        if (typed.Trim().Equals(None, StringComparison.OrdinalIgnoreCase) || typed.Trim() == "0") return None;
        var bars = DropCountdownCues.ParsePostDropBars(typed);
        return bars.Count == 0 ? null : string.Join(",", bars);
    }
}
