using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SLSKDONET.Converters;
using SLSKDONET.Utils;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// The import sheet said "Analyse 3.267 new tracks" on a Dutch Windows while the rest of the UI
/// said "2,400": "N0" follows the OS culture. Counts go through CountFormat / CountConverter.
/// </summary>
public class CountFormatGuardTests
{
    private static readonly Regex InterpolatedN0 = new(@"\{[^{}""]+:N0\}", RegexOptions.Compiled);
    private static readonly Regex BindingN0 = new(@"StringFormat='[^']*\{0:N0\}", RegexOptions.Compiled);

    private static readonly Regex StringLiteralRegex = new(
        @"@""(?:""""|[^""])*""|""(?:\\.|[^""\\])*""",
        RegexOptions.Compiled);
    private static readonly Regex ParentheticalPluralRegex = new(
        @"(?<!\.)\b[a-z][a-z-]*\(e?s\)",
        RegexOptions.Compiled);
    private static readonly Regex LoggerLineRegex = new(
        @"_logger|Logger\.|Serilog\.Log\.|Log(Information|Warning|Error|Debug|Trace|Critical)\(|Debug\.WriteLine|Console\.Write|Trace\.Write",
        RegexOptions.Compiled);

    private static readonly Regex HandWrittenDurationRegex = new(
        @"@?""[^{}""]*?(?<!H:|h:)(?<!\w)(?:hh?\\?:mm\\?:ss|mm\\?:ss(?:\\\.ff)?|m\\?:ss)""|" +
        @"\{[^{}""]+:(?<!H:|h:)(?:hh?\\?:mm\\?:ss|mm\\?:ss|m\\?:ss)\}|" +
        @"\(int\)\w+\.TotalMinutes[^;\n""]*?:\s*\{[^}]*\.Seconds:(?:00|D2)",
        RegexOptions.Compiled);

    private static readonly string[] UiDirs = { "ViewModels", "Views", "Models", "Converters", "Services" };

    private static readonly IReadOnlyDictionary<string, string> DurationFormatAllowlist =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Services/Video/YouTubeChapterExportService.cs"] =
                "YouTube chapter text export requires zero-padded MM:SS / HH:MM:SS timestamps (00:00).",
        };

    [Fact]
    public void Counts_AreInvariant_OnADutchMachine()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("nl-NL");
            Assert.Equal("3,267", CountFormat.N(3267));
            Assert.Equal("3,267 tracks", CountFormat.Of(3267, "track"));
            Assert.Equal("1 track", CountFormat.Of(1, "track"));
            var converter = new CountConverter();
            Assert.Equal("3,267", converter.Convert(3267, typeof(string), null, CultureInfo.CurrentCulture));
            Assert.Equal("3,267 files found", converter.Convert(3267, typeof(string), "{0} files found", CultureInfo.CurrentCulture));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void NoCultureDependentCountFormats_InUi()
    {
        var root = RepoGuard.Root;
        var offenders = new[] { "ViewModels", "Services", "Views" }
            .Select(d => Path.Combine(root, d)).Where(Directory.Exists)
            .SelectMany(d => RepoGuard.EnumerateFiles(d, "*.cs", skipTestData: true)
                .Concat(RepoGuard.EnumerateFiles(d, "*.axaml", skipTestData: true)))
            .Where(f => !RepoGuard.IsLegacy(f))
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
            .Where(x => InterpolatedN0.IsMatch(x.line) || BindingN0.IsMatch(x.line))
            .Select(x => $"{RepoGuard.Rel(x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "Culture-dependent count formats (\"{x:N0}\" / StringFormat {0:N0}) found; use CountFormat.N(x) " +
            "or Converter={StaticResource CountConverter}:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void NoParentheticalPlurals_InUserFacingText()
    {
        var offenders = FindUiOffenders(file =>
        {
            var rel = RepoGuard.Rel(file);
            if (DurationFormatAllowlist.ContainsKey(rel)) return new List<string>();
            var lines = File.ReadAllLines(file);
            bool axaml = file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase);
            var fileOffenders = new List<string>();
            bool inLogCall = false;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.TrimStart();
                if (axaml)
                {
                    if (trimmed.StartsWith("<!--", StringComparison.Ordinal)) continue;
                    if (ParentheticalPluralRegex.IsMatch(line))
                        fileOffenders.Add($"{rel}:{i + 1}: {trimmed}");
                    continue;
                }

                if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                    trimmed.StartsWith("*", StringComparison.Ordinal))
                    continue;

                var code = StripInlineComment(line);
                if (LoggerLineRegex.IsMatch(code)) inLogCall = true;
                if (inLogCall)
                {
                    if (code.TrimEnd().EndsWith(";", StringComparison.Ordinal)) inLogCall = false;
                    continue;
                }

                if (StringLiteralRegex.Matches(code).Any(m => ParentheticalPluralRegex.IsMatch(m.Value)))
                    fileOffenders.Add($"{rel}:{i + 1}: {trimmed}");
            }
            return fileOffenders;
        });

        Assert.True(offenders.Count == 0,
            $"Parenthetical plurals like \"track(s)\" found in user-facing text ({offenders.Count}); use CountFormat.Of(...) instead:\n  " +
            string.Join("\n  ", offenders));
    }

    [Fact]
    public void NoHandWrittenDurationFormats_InUi()
    {
        var offenders = FindUiOffenders(file =>
        {
            var rel = RepoGuard.Rel(file);
            if (DurationFormatAllowlist.ContainsKey(rel)) return new List<string>();
            var lines = File.ReadAllLines(file);
            bool axaml = file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase);
            var fileOffenders = new List<string>();
            bool inLogCall = false;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.TrimStart();
                if (axaml)
                {
                    if (trimmed.StartsWith("<!--", StringComparison.Ordinal)) continue;
                    if (HandWrittenDurationRegex.IsMatch(line))
                        fileOffenders.Add($"{rel}:{i + 1}: {trimmed}");
                    continue;
                }

                if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                    trimmed.StartsWith("*", StringComparison.Ordinal))
                    continue;

                var code = StripInlineComment(line);
                if (LoggerLineRegex.IsMatch(code)) inLogCall = true;
                if (inLogCall)
                {
                    if (code.TrimEnd().EndsWith(";", StringComparison.Ordinal)) inLogCall = false;
                    continue;
                }

                if (HandWrittenDurationRegex.IsMatch(code))
                    fileOffenders.Add($"{rel}:{i + 1}: {trimmed}");
            }
            return fileOffenders;
        });

        Assert.True(offenders.Count == 0,
            $"Hand-written duration format found ({offenders.Count}); use NumFormat.Duration / DurationMs / CuePosition:\n  " +
            string.Join("\n  ", offenders));
    }

    private static List<string> FindUiOffenders(Func<string, List<string>> scanFile) =>
        UiDirs.Select(d => Path.Combine(RepoGuard.Root, d)).Where(Directory.Exists)
            .SelectMany(d => RepoGuard.EnumerateFiles(d, "*.cs", skipTestData: true)
                .Concat(RepoGuard.EnumerateFiles(d, "*.axaml", skipTestData: true)))
            .Where(f => !RepoGuard.IsLegacy(f))
            .SelectMany(scanFile)
            .ToList();

    private static string StripInlineComment(string line)
    {
        bool inString = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
                inString = !inString;
            else if (!inString && line[i] == '/' && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }
}
