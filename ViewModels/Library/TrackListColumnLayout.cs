namespace SLSKDONET.ViewModels.Library;

/// <summary>Which optional track-list columns are shown. <see cref="ArtistColumn"/> false means the
/// artist moves onto a second line under the title instead of disappearing.</summary>
public readonly record struct TrackListColumns(
    bool Energy, bool Format, bool Forensics, bool Duration, bool Rating,
    bool ArtistColumn = true, bool Preparation = true,
    bool Vocals = false, bool MixLabel = false);

/// <summary>Which filters show in the toolbar itself; the others are in its More filters menu.</summary>
public readonly record struct TrackListToolbar(bool TierChips, bool StatusSegment, bool GridReview, bool DoubleDrop = true);

/// <summary>
/// Fits the track list's columns to the space it has. Hidden columns take no space. When the list
/// is too narrow, secondary information steps aside in this order: Forensics, Preparation, Rating,
/// Duration, Vocals, Format, Energy, and finally the separate Artist column (artist
/// moves under Title). Artwork, title (≥ 180 px) and BPM/key always stay. Preparation therefore uses
/// wide-screen space for actionable readiness without making narrow rows taller or clipped.
/// In Mix mode the transition label shares the title cell: the artist folds under the title first, which
/// frees at least as much room, so no data column is lost to it. If it still doesn't fit, only its icon shows.
/// </summary>
public static class TrackListColumnLayout
{
    public const double ArtworkWidth = 56, ArtistWidth = 150,
        TitleMinWidth = 180, BpmKeyWidth = 116, ScrollbarAllowance = 16;

    /// <summary>Five stars and the heart; narrower cut the heart off under the next column.</summary>
    public const double MinRatingWidth = 124, MaxRatingWidth = 160;

    public const double EnergyWidth = 90, FormatWidth = 100, ForensicsWidth = 120, DurationWidth = 80,
        RatingWidth = MinRatingWidth, PreparationWidth = 136, VocalsWidth = 64, MixLabelWidth = 150;

    /// <summary>The narrowest layout: artwork, title (minimum), BPM/key and the scrollbar.</summary>
    public const double MinimumWidth = ArtworkWidth + TitleMinWidth + BpmKeyWidth + ScrollbarAllowance;

    /// <summary>Everything that shows before any optional data column drops: the minimum layout plus
    /// a separate artist column. The hover actions sit in the title cell and take no width of their own.</summary>
    public const double AlwaysShownWidth = MinimumWidth + ArtistWidth;

    // Toolbar widths, each with the 8 px gap before it; LibraryToolbarHeadlessTests checks them in the real window.
    // Base = padding, search box, More filters and Columns. Clear is always reserved, so using a filter never moves others.
    private const double ToolbarBase = 360, ToolbarNarrowSearchSaves = 80, ClearWidth = 60,
        StatusWidth = 220, GridReviewWidth = 100, TierChipsWidth = 260, MixButtonsWidth = 156, MixTextWidth = 28, FilterChipWidth = 130;

    /// <summary>Fits the toolbar row above the list. What doesn't fit moves into the More filters menu: first the
    /// quality chips, then Grid review, then the status segment (Grid review comes back if that leaves room). More
    /// filters and leaving Mix mode always stay; Mix mode's Double drop moves last. Filters set elsewhere
    /// (liked, key, genre, vocals, duplicates) add a chip each, which needs room too. Unknown width (0) shows everything.</summary>
    public static TrackListToolbar FitToolbar(double availableWidth, bool mixMode = false, int filterChips = 0)
    {
        var all = new TrackListToolbar(true, true, true);
        if (availableWidth <= 0) return all;

        double Needed(TrackListToolbar t) => ToolbarBase + ClearWidth + filterChips * FilterChipWidth
            + (t.StatusSegment ? StatusWidth : -ToolbarNarrowSearchSaves) + (t.GridReview ? GridReviewWidth : 0)
            + (t.TierChips ? TierChipsWidth : 0) + (mixMode ? MixButtonsWidth + (t.TierChips ? MixTextWidth : 0) : 0);

        TrackListToolbar[] steps = [all, new(false, true, true), new(false, true, false), new(false, false, true)];
        foreach (var step in steps)
            if (Needed(step) <= availableWidth) return step;
        var least = new TrackListToolbar(false, false, false);
        return least with { DoubleDrop = Needed(least) <= availableWidth };
    }

    public static TrackListColumns Fit(
        double availableWidth,
        bool wantFormat,
        bool wantForensics,
        bool wantDuration,
        double artistWidth = ArtistWidth,
        double energyWidth = EnergyWidth,
        double formatWidth = FormatWidth,
        double forensicsWidth = ForensicsWidth,
        double durationWidth = DurationWidth,
        double ratingWidth = RatingWidth,
        double preparationWidth = PreparationWidth,
        bool wantVocals = false,
        bool wantMixLabel = false)
    {
        bool energy = true, format = wantFormat, forensics = wantForensics, duration = wantDuration, rating = true;
        bool artist = true, preparation = true, vocals = wantVocals, mixLabel = wantMixLabel;
        if (availableWidth <= 0) return new(energy, format, forensics, duration, rating, artist, preparation, vocals, mixLabel);

        // Account for the user's actual fixed-column widths, not just their defaults. Title remains
        // flexible, so widening a column folds secondary columns instead of overflowing the row.
        double Needed() => MinimumWidth
            + (artist ? artistWidth : 0)
            + (energy ? energyWidth : 0) + (format ? formatWidth : 0) + (forensics ? forensicsWidth : 0)
            + (duration ? durationWidth : 0) + (rating ? ratingWidth : 0)
            + (preparation ? preparationWidth : 0) + (vocals ? VocalsWidth : 0)
            + (mixLabel ? MixLabelWidth : 0);

        if (mixLabel && Needed() > availableWidth) artist = false;
        if (Needed() > availableWidth) forensics = false;
        if (Needed() > availableWidth) preparation = false;
        if (Needed() > availableWidth) rating = false;
        if (Needed() > availableWidth) duration = false;
        if (Needed() > availableWidth) vocals = false;
        if (Needed() > availableWidth) format = false;
        if (Needed() > availableWidth) energy = false;
        if (Needed() > availableWidth) mixLabel = false;
        if (Needed() > availableWidth) artist = false;
        return new(energy, format, forensics, duration, rating, artist, preparation, vocals, mixLabel);
    }
}
