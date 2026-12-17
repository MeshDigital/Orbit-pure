using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// Internal epic code names ("A10") and developer placeholder notes ("Slice 10 Commit 2") reached
/// users in the Transitions page's status line and the Playlist Intelligence Suggest-next caption.
/// String and XAML attribute literals in view models and views must say what happens in plain words.
/// Logger messages and code/XAML comments are exempt (they're for developers).
/// </summary>
public class InternalCodeNameCopyGuardTests
{
    private static readonly Regex CodeNameInLiteral = new(
        @"""[^""\r\n]*((?-i:\bA10\b)|\bSlice\s+\d+\b|\bCommit\s+\d+\b|\bPhase\s+12\b|placeholder candidates)[^""\r\n]*""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RetiredCopyInLiteral = new(
        @"""[^""\r\n]*(\bAdd to mix\b|\bAdd to current project\b|\bMove player to the other dock\b|\bstem rack\b|\bDeck A/B\b|\bFlow mode\b|\bTurn on Flow\b|\bFLOW PATH\b|\bFlow launch ready\b)[^""\r\n]*""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [Fact]
    public void UserFacingStrings_DoNotUseRetiredTerminology()
    {
        var root = RepoGuard.Root;
        var offenders = new[] { "ViewModels", "Views" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*.*", SearchOption.AllDirectories))
            .Where(f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}Legacy{Path.DirectorySeparatorChar}")
                && !f.Contains("Workstation", StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => !IsCommentOrLogLine(l.File, l.Text))
            .Where(l => RetiredCopyInLiteral.IsMatch(StripInlineComment(l.File, l.Text)))
            .Select(l => $"{RepoGuard.Rel(l.File)}:{l.Line}")
            .ToList();

        Assert.True(offenders.Count == 0, "Retired UI terminology in user-facing text (#800): " + string.Join(", ", offenders));
    }

    [Fact]
    public void UserFacingStrings_DoNotMentionInternalCodeNames()
    {
        var root = RepoGuard.Root;
        var offenders = new[] { "ViewModels", "Views" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*.*", SearchOption.AllDirectories))
            .Where(f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}Legacy{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => !IsCommentOrLogLine(l.File, l.Text))
            .Where(l => CodeNameInLiteral.IsMatch(StripInlineComment(l.File, l.Text)))
            .Select(l => $"{RepoGuard.Rel(l.File)}:{l.Line}")
            .ToList();

        Assert.True(offenders.Count == 0, "Internal code names in user-facing text: " + string.Join(", ", offenders));
    }

    private static bool IsCommentOrLogLine(string file, string line)
    {
        if (line.Contains("_logger", StringComparison.Ordinal) || line.Contains("Log.", StringComparison.Ordinal))
            return true;

        var trimmed = line.TrimStart();
        if (file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            return trimmed.StartsWith("<!--", StringComparison.Ordinal);

        return trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/*", StringComparison.Ordinal)
            || trimmed.StartsWith("*", StringComparison.Ordinal);
    }

    private static string StripInlineComment(string file, string line)
    {
        if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            return line;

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
