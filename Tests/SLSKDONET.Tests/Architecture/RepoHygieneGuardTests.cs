using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// Repo hygiene guards: no hack scripts / backup files in source dirs, no WPF .xaml,
/// a ratchet on raw hex colour literals in views, and no references to undefined
/// XAML resource keys.
/// </summary>
public class RepoHygieneGuardTests
{
    private static readonly string[] ProtectedDirs =
        { "Services", "ViewModels", "Views", "Models", "Data", "Database", "Engine", "Tests" };

    private static readonly string[] ForbiddenExtensions =
        { ".bak", ".orig", ".py", ".ps1", ".bat", ".tmp", ".code-workspace" };

    /// <summary>
    /// Current number of raw hex colour attribute values (e.g. Foreground="#FF00AA") in
    /// Views/**/*.axaml. RATCHET: this number may only go down. When you replace literals
    /// with theme resources, lower it to the new count. Never raise it — use a brush/colour
    /// resource from Themes/ instead of adding a new literal.
    /// </summary>
    private const int MaxRawHexColors = 0;

    /// <summary>
    /// Resource keys that are legitimately referenced but not defined in this repo because
    /// they come from Avalonia's Fluent theme (or Avalonia's built-in control themes).
    /// Only genuine framework keys belong here; a typo or missing key must be fixed in XAML.
    /// </summary>
    private static readonly HashSet<string> FrameworkResourceKeys = new(StringComparer.Ordinal)
    {
        // Fluent theme system colour (FluentTheme's Default/Dark theme dictionaries).
        "SystemChromeLowColor",
    };

    [Fact]
    public void ProtectedSourceDirs_ContainNoBackupOrScriptFiles()
    {
        var root = RepoGuard.Root;
        var offenders = new List<string>();
        foreach (var dir in ProtectedDirs)
        {
            var full = Path.Combine(root, dir);
            if (!Directory.Exists(full)) continue;
            foreach (var file in RepoGuard.EnumerateFiles(full, "*", skipTestData: true))
            {
                var name = Path.GetFileName(file);
                if (ForbiddenExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                    offenders.Add(RepoGuard.Rel(file));
            }
        }

        Assert.True(offenders.Count == 0,
            "Backup files / one-off scripts do not belong in source directories " +
            "(put tooling under Tools/ or delete it):\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void NoWpfXamlFiles_OnlyAxaml()
    {
        // No WPF .xaml files are allowed anywhere (Avalonia uses .axaml). Nothing is
        // allowlisted: Themes/ModernDarkTheme.xaml and Services/InputDialog.xaml were dead
        // WPF leftovers and have been removed.
        var offenders = RepoGuard.EnumerateFiles(RepoGuard.Root, "*.xaml", skipTestData: false)
            .Select(RepoGuard.Rel)
            .ToList();

        Assert.True(offenders.Count == 0, "WPF .xaml files found (use .axaml):\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void CueForgePageTypo_DoesNotComeBack()
    {
        Assert.False(File.Exists(Path.Combine(RepoGuard.Root, "Views", "Avalonia", "CueForgePagee.axaml")),
            "Views/Avalonia/CueForgePagee.axaml was renamed to CueForgePage.axaml; do not reintroduce the typo.");
        Assert.True(File.Exists(Path.Combine(RepoGuard.Root, "Views", "Avalonia", "CueForgePage.axaml")));
    }

    private static readonly Regex HexAttributeRegex = new("=\"#[0-9A-Fa-f]{3,8}\"", RegexOptions.Compiled);

    [Fact]
    public void RawHexColorLiterals_InViews_OnlyGoDown()
    {
        var perFile = RepoGuard.ViewAxamlFiles()
            .Select(f => (File: RepoGuard.Rel(f), Count: HexAttributeRegex.Matches(File.ReadAllText(f)).Count))
            .Where(x => x.Count > 0)
            .OrderByDescending(x => x.Count)
            .ToList();
        var total = perFile.Sum(x => x.Count);

        var top = string.Join("\n  ", perFile.Take(15).Select(x => $"{x.Count,5}  {x.File}"));
        Assert.True(total <= MaxRawHexColors,
            $"Raw hex colour literals in Views/**/*.axaml rose to {total} (ratchet max {MaxRawHexColors}). " +
            $"Use a theme brush/colour resource instead. Top files:\n  {top}");
    }

    private static readonly Regex ResourceRefRegex =
        new(@"\{(?:StaticResource|DynamicResource)\s+(?:ResourceKey=)?([A-Za-z_][\w.]*)\s*\}", RegexOptions.Compiled);

    private static readonly Regex KeyDefRegex = new("x:Key=\"([^\"]+)\"", RegexOptions.Compiled);

    [Fact]
    public void ReferencedResourceKeys_AreDefined()
    {
        var root = RepoGuard.Root;
        var allAxaml = RepoGuard.EnumerateFiles(root, "*.axaml", skipTestData: false)
            .Where(f => !RepoGuard.IsLegacy(f))
            .ToList();

        var defined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in allAxaml)
            foreach (Match m in KeyDefRegex.Matches(File.ReadAllText(f)))
                defined.Add(m.Groups[1].Value);

        var themesDir = Path.Combine(root, "Themes");
        var scanned = RepoGuard.ViewAxamlFiles()
            .Concat(Directory.Exists(themesDir) ? RepoGuard.EnumerateFiles(themesDir, "*.axaml", false) : Enumerable.Empty<string>());

        var missing = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var f in scanned)
        {
            var text = File.ReadAllText(f);
            foreach (Match m in ResourceRefRegex.Matches(text))
            {
                var key = m.Groups[1].Value;
                if (defined.Contains(key) || IsFrameworkKey(key)) continue;
                var line = text.Take(m.Index).Count(c => c == '\n') + 1;
                if (!missing.TryGetValue(key, out var list)) missing[key] = list = new List<string>();
                list.Add($"{RepoGuard.Rel(f)}:{line}");
            }
        }

        var sb = new StringBuilder();
        foreach (var (key, uses) in missing)
            sb.Append("\n  ").Append(key).Append("  <- ").Append(string.Join(", ", uses.Take(5)));
        Assert.True(missing.Count == 0,
            "XAML references resource keys that are defined nowhere (fix the key, define it in Themes/, " +
            "or — only for genuine Fluent built-ins — allowlist it):" + sb);
    }

    private static bool IsFrameworkKey(string key) => FrameworkResourceKeys.Contains(key);

    /// <summary>
    /// A key defined twice in a theme dictionary compiles fine but can throw when the
    /// dictionary loads at app startup. Theme files and App.axaml use one flat scope each,
    /// so every x:Key in them must be unique within the file. The Dark and Light colour sets
    /// are scopes of their own: the same names in both, each once, and not also outside them.
    /// </summary>
    [Fact]
    public void ThemeResourceKeys_AreUniquePerFile()
    {
        var files = RepoGuard.EnumerateFiles(Path.Combine(RepoGuard.Root, "Themes"), "*.axaml", skipTestData: false)
            .Append(Path.Combine(RepoGuard.Root, "App.axaml"));
        var dupes = new List<string>();
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            var themes = Regex.Matches(text, @"<ResourceDictionary x:Key=""(?:Dark|Light)"">.*?</ResourceDictionary>", RegexOptions.Singleline)
                .Select(m => m.Value).ToList();
            var shared = themes.Aggregate(text, (rest, theme) => rest.Replace(theme, ""));
            foreach (var scope in themes.Select(theme => shared + theme).Append(shared))
                foreach (var g in KeyDefRegex.Matches(scope).Select(m => m.Groups[1].Value).GroupBy(k => k).Where(g => g.Count() > 1))
                    dupes.Add($"{Path.GetRelativePath(RepoGuard.Root, file)}: {g.Key} x{g.Count()}");
        }
        Assert.True(dupes.Count == 0, "Duplicate resource keys:\n" + string.Join("\n", dupes));
    }

    private static readonly Regex HexStringLiteralRegex =
        new("\"(?:#[0-9A-Fa-f]{6}|#[0-9A-Fa-f]{8})\"", RegexOptions.Compiled);

    private static readonly string[] StatusEventServiceFiles =
    {
        "Services/DownloadDiscoveryService.cs",
        "Services/DownloadManager.Transfer.cs",
        "Services/DownloadManager.Scheduler.cs",
        "Services/DownloadManager.Decisions.cs",
        "Services/NetworkHealthService.cs",
        "Services/Diagnostics/TrackAuditLogger.cs",
    };

    private static readonly HashSet<int> AllowedTypographicSymbols = new()
    {
        '\u266A', // ♪
        '\u266F', // ♯
        '\u266D', // ♭
        '\u2713', // ✓ (used in CueDetr's "✓AI" agreement marker)
        '\u2665', // ♥
        '\u2661', // ♡
    };

    [Fact]
    public void RawHexColorLiterals_InViewModels_AreForbidden()
    {
        var vmRoot = Path.Combine(RepoGuard.Root, "ViewModels");
        var files = RepoGuard.EnumerateFiles(vmRoot, "*.cs", skipTestData: false)
            .Where(f => !RepoGuard.Rel(f).StartsWith("ViewModels/Workstation/", StringComparison.OrdinalIgnoreCase))
            .Append(Path.Combine(RepoGuard.Root, "Views", "MainViewModel.cs"))
            .Where(File.Exists);

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var rel = RepoGuard.Rel(file);
            var lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                var lineWithoutComment = StripTrailingLineComment(lines[i]);
                if (string.IsNullOrWhiteSpace(lineWithoutComment)) continue;
                var match = HexStringLiteralRegex.Match(lineWithoutComment);
                if (match.Success)
                    offenders.Add($"{rel}:{i + 1}: {match.Value}");
            }
        }

        Assert.True(offenders.Count == 0,
            "Raw hex colour strings found in ViewModels (use DesignTokens / enum styles instead):\n  " +
            string.Join("\n  ", offenders));
    }

    [Fact]
    public void EmojiGlyphs_InViewModelsConvertersAndStatusEvents_AreForbidden()
    {
        var root = RepoGuard.Root;
        var files = new List<string>();

        files.AddRange(RepoGuard.EnumerateFiles(Path.Combine(root, "ViewModels"), "*.cs", skipTestData: false)
            .Where(f => !RepoGuard.Rel(f).StartsWith("ViewModels/Workstation/", StringComparison.OrdinalIgnoreCase)));
        files.Add(Path.Combine(root, "Views", "MainViewModel.cs"));
        files.AddRange(RepoGuard.EnumerateFiles(Path.Combine(root, "Views", "Avalonia", "Converters"), "*.cs", skipTestData: false));
        files.AddRange(StatusEventServiceFiles.Select(r => Path.Combine(root, r.Replace('/', Path.DirectorySeparatorChar))));

        var offenders = new List<string>();
        foreach (var file in files.Where(File.Exists))
        {
            var rel = RepoGuard.Rel(file);
            var lines = File.ReadAllLines(file);
            bool insideLoggerCall = false;
            int loggerParenDepth = 0;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    trimmed.StartsWith("/*", StringComparison.Ordinal) ||
                    trimmed.StartsWith("*", StringComparison.Ordinal))
                    continue;

                if (!insideLoggerCall &&
                    (line.Contains("_logger.Log", StringComparison.Ordinal) ||
                     line.Contains("Serilog.Log.", StringComparison.Ordinal)))
                {
                    loggerParenDepth = CountParenDeltaOutsideStrings(line);
                    insideLoggerCall = loggerParenDepth > 0;
                    continue;
                }

                if (insideLoggerCall)
                {
                    loggerParenDepth += CountParenDeltaOutsideStrings(line);
                    if (loggerParenDepth <= 0)
                    {
                        insideLoggerCall = false;
                        loggerParenDepth = 0;
                    }
                    continue;
                }

                var code = StripTrailingLineComment(line);
                foreach (var rune in code.EnumerateRunes())
                {
                    if (IsForbiddenEmojiRune(rune.Value))
                    {
                        offenders.Add($"{rel}:{i + 1}: U+{rune.Value:X4}");
                        break;
                    }
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "Emoji glyphs found in ViewModels, converters, or status events (use PathIcon + enum/style classes):\n  " +
            string.Join("\n  ", offenders));
    }

    private static bool IsForbiddenEmojiRune(int value)
    {
        if (AllowedTypographicSymbols.Contains(value)) return false;
        return (value >= 0x1F300 && value <= 0x1FAFF)
            || (value >= 0x2600 && value <= 0x27BF)
            || value == 0x25B6; // ▶
    }

    private static string StripTrailingLineComment(string line)
    {
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            char c = line[i];
            if (escaped) { escaped = false; continue; }
            if (inString && c == '\\') { escaped = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (!inString && c == '/' && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }

    private static int CountParenDeltaOutsideStrings(string line)
    {
        int delta = 0;
        bool inString = false;
        bool escaped = false;
        var code = StripTrailingLineComment(line);
        foreach (char c in code)
        {
            if (escaped) { escaped = false; continue; }
            if (inString && c == '\\') { escaped = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (inString) continue;
            if (c == '(') delta++;
            else if (c == ')') delta--;
        }
        return delta;
    }

    private static readonly Regex CatchHeaderRegex =
        new(@"\bcatch\b(?:\s*\([^)]*\))?(?:\s*when\s*\([^)]*\))?\s*\{", RegexOptions.Compiled);

    private static readonly Regex IntentionalCommentRegex =
        new(@"(?://|/\*)\s*intentional\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [Fact]
    public void EmptyCatchBlocks_MustLogOrDocumentIntent()
    {
        var scanDirs = new[] { "Services", "ViewModels", "Views", "Engine", "Models", "Data", "Database" };
        var offenders = new List<string>();

        foreach (var dir in scanDirs)
        {
            var full = Path.Combine(RepoGuard.Root, dir);
            if (!Directory.Exists(full)) continue;

            foreach (var file in RepoGuard.EnumerateFiles(full, "*.cs", skipTestData: true))
            {
                var rel = RepoGuard.Rel(file);
                if (rel.StartsWith("ViewModels/Workstation/", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("Views/Avalonia/Workstation/", StringComparison.OrdinalIgnoreCase) ||
                    RepoGuard.IsLegacy(file))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                foreach (Match match in CatchHeaderRegex.Matches(text))
                {
                    // Skip matches that appear inside comments or string literals.
                    if (IsInsideStringOrComment(text, match.Index))
                        continue;

                    var openBraceIdx = match.Index + match.Length - 1;
                    var closeBraceIdx = FindMatchingBrace(text, openBraceIdx);
                    if (closeBraceIdx < 0) continue;

                    var body = text.Substring(openBraceIdx + 1, closeBraceIdx - openBraceIdx - 1);
                    if (ContainsExecutableCode(body)) continue;
                    if (IntentionalCommentRegex.IsMatch(body)) continue;

                    var line = text.Take(match.Index).Count(c => c == '\n') + 1;
                    offenders.Add($"{rel}:{line}");
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "Empty catch blocks must log/handle the exception or include an '// intentional: <reason>' comment:\n  " +
            string.Join("\n  ", offenders));
    }

    private static bool IsInsideStringOrComment(string text, int targetIndex)
    {
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inString = false;
        bool inVerbatimString = false;
        bool inChar = false;

        for (int i = 0; i < targetIndex; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n') inLineComment = false;
            }
            else if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; }
            }
            else if (inVerbatimString)
            {
                if (c == '"' && next == '"') i++;
                else if (c == '"') inVerbatimString = false;
            }
            else if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
            }
            else if (inChar)
            {
                if (c == '\\') i++;
                else if (c == '\'') inChar = false;
            }
            else if (c == '/' && next == '/') { inLineComment = true; i++; }
            else if (c == '/' && next == '*') { inBlockComment = true; i++; }
            else if (c == '@' && next == '"') { inVerbatimString = true; i++; }
            else if (c == '"') inString = true;
            else if (c == '\'') inChar = true;
        }

        return inLineComment || inBlockComment || inString || inVerbatimString || inChar;
    }

    private static int FindMatchingBrace(string text, int openBraceIdx)
    {
        int depth = 1;
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inString = false;
        bool inVerbatimString = false;
        bool inChar = false;

        for (int i = openBraceIdx + 1; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n') inLineComment = false;
            }
            else if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; }
            }
            else if (inVerbatimString)
            {
                if (c == '"' && next == '"') i++;
                else if (c == '"') inVerbatimString = false;
            }
            else if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
            }
            else if (inChar)
            {
                if (c == '\\') i++;
                else if (c == '\'') inChar = false;
            }
            else if (c == '/' && next == '/') { inLineComment = true; i++; }
            else if (c == '/' && next == '*') { inBlockComment = true; i++; }
            else if (c == '@' && next == '"') { inVerbatimString = true; i++; }
            else if (c == '"') inString = true;
            else if (c == '\'') inChar = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i;
        }

        return -1;
    }

    private static bool ContainsExecutableCode(string body)
    {
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            char next = i + 1 < body.Length ? body[i + 1] : '\0';
            if (char.IsWhiteSpace(c)) continue;
            if (c == '/' && next == '/')
            {
                while (i < body.Length && body[i] != '\n') i++;
                continue;
            }
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < body.Length && !(body[i] == '*' && body[i + 1] == '/')) i++;
                i++;
                continue;
            }
            return true;
        }
        return false;
    }
}

/// <summary>Shared repo-walking helpers for the architecture guard tests.</summary>
internal static class RepoGuard
{
    private static readonly Lazy<string> _root = new(FindSourceRoot);
    public static string Root => _root.Value;

    public static string Rel(string path) =>
        Path.GetRelativePath(Root, path).Replace('\\', '/');

    public static bool IsLegacy(string path) =>
        Rel(path).StartsWith("Views/Avalonia/Legacy/", StringComparison.OrdinalIgnoreCase);

    /// <summary>All compiled Views/**/*.axaml (Views/Avalonia/Legacy is excluded from the build).</summary>
    public static IEnumerable<string> ViewAxamlFiles() =>
        EnumerateFiles(Path.Combine(Root, "Views"), "*.axaml", skipTestData: false).Where(f => !IsLegacy(f));

    /// <summary>Recursive file walk that skips bin/obj, dot-directories and (optionally) TestData.</summary>
    public static IEnumerable<string> EnumerateFiles(string dir, string pattern, bool skipTestData)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var f in Directory.EnumerateFiles(current, pattern))
                yield return f;
            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') ||
                    name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                    (skipTestData && name.Equals("TestData", StringComparison.OrdinalIgnoreCase)))
                    continue;
                stack.Push(sub);
            }
        }
    }

    private static string FindSourceRoot()
    {
        var dir = AppDomain.CurrentDomain.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (File.Exists(Path.Combine(dir, "SLSKDONET.csproj")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new InvalidOperationException("Could not locate SLSKDONET.csproj above " + AppDomain.CurrentDomain.BaseDirectory);
    }
}
