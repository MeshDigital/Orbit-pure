using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// Internal epic code names ("A10") reached users in the Transitions page's status line
/// ("Stage at least 3 tracks before asking A10 for a flow proposal"), found in the 2026-11-28
/// test-drive. String literals in view models and views must say what happens in plain words.
/// Logger messages are exempt (they're for developers).
/// </summary>
public class InternalCodeNameCopyGuardTests
{
    private static readonly Regex CodeNameInLiteral = new("\"[^\"\n]*\bA10\b[^\"\n]*\"", RegexOptions.Compiled);

    [Fact]
    public void UserFacingStrings_DoNotMentionInternalCodeNames()
    {
        var root = RepoGuard.Root;
        var offenders = new[] { "ViewModels", "Views" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => !l.Text.Contains("_logger", StringComparison.Ordinal) && !l.Text.Contains("Log.", StringComparison.Ordinal))
            .Where(l => CodeNameInLiteral.IsMatch(l.Text))
            .Select(l => $"{RepoGuard.Rel(l.File)}:{l.Line}")
            .ToList();

        Assert.True(offenders.Count == 0, "Internal code names in user-facing text: " + string.Join(", ", offenders));
    }
}
