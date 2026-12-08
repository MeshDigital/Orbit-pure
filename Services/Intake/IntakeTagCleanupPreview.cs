using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Library.Maintenance;

namespace SLSKDONET.Services.Intake;

/// <summary>
/// Pure tag-cleanup preview for Intake rows (#657): reuses the existing #550
/// <see cref="TagIssueDetector"/> rule pack, and parses <c>Artist - Title</c> from the filename
/// when both tags are blank. Never writes to disk.
/// </summary>
public static class IntakeTagCleanupPreview
{
    private static readonly LibraryIdentityIndex EmptyIndex = new(
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private static readonly TagIssueOptions DefaultOptions = new();

    /// <summary>
    /// Returns a concise preview of what tag cleanup would fix for <paramref name="item"/>,
    /// or <c>null</c> when the tags look clean (or the item is a duplicate/reject).
    /// </summary>
    public static string? Build(IntakeItemEntity item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Lane is IntakeLane.Duplicate or IntakeLane.Reject or IntakeLane.Pending)
            return null;

        var artist = item.Artist?.Trim();
        var title = item.Title?.Trim();

        // When both tags are blank, try parsing "Artist - Title" from the filename.
        if (string.IsNullOrWhiteSpace(artist) && string.IsNullOrWhiteSpace(title))
        {
            var stem = Path.GetFileNameWithoutExtension(item.SourcePath);
            var dash = stem.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0 && dash + 3 < stem.Length)
            {
                var parsedArtist = stem[..dash].Trim();
                var parsedTitle = stem[(dash + 3)..].Trim();
                if (!string.IsNullOrWhiteSpace(parsedArtist) && !string.IsNullOrWhiteSpace(parsedTitle))
                    return $"Tag preview: Artist → \"{parsedArtist}\", Title → \"{parsedTitle}\" (from filename)";
            }
            return null;
        }

        var identity = new TagIdentity(item.Id, artist, title, Album: null, Label: null, FilePath: item.SourcePath);
        var proposals = TagIssueDetector.Detect(identity, EmptyIndex, DefaultOptions);
        if (proposals.Count == 0) return null;

        var fieldSummaries = new List<string>();
        foreach (var change in proposals.SelectMany(p => p.Changes).Take(3))
        {
            if (string.IsNullOrWhiteSpace(change.Value)) continue;
            fieldSummaries.Add($"{change.Field} → \"{change.Value}\"");
        }

        return fieldSummaries.Count == 0
            ? null
            : $"Tag preview: {string.Join(", ", fieldSummaries)}";
    }
}
