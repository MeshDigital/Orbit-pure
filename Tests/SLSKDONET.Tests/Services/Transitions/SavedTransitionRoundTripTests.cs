using System;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services.Repositories;
using SLSKDONET.Services.Timeline;
using SLSKDONET.Services.Transitions;
using Xunit;

namespace SLSKDONET.Tests.Services.Transitions;

/// <summary>
/// A transition saved in the Mix editor must play the same after it is stored and read back.
/// It didn't (2026-12-20): cue-timed transitions were stored as "EqSwap" and came back as a plain
/// Blend, and a saved EQ swap or Wave came back typed Crossfade, which playback builds from.
/// </summary>
public class SavedTransitionRoundTripTests
{
    private static PlaylistTrackTransition RoundTrip(string presetName, TransitionType type, int bars = 16)
    {
        var saved = new PlaylistTrackTransition
        {
            PlaylistId = Guid.NewGuid(),
            OutgoingPlaylistTrackId = Guid.NewGuid(),
            IncomingPlaylistTrackId = Guid.NewGuid(),
            PresetName = presetName,
            Type = type,
            DurationBars = bars,
        };
        var entity = TransitionRepository.ToEntity(saved, TransitionScopeKind.Playlist, "out", "in", useAsPairDefault: true);
        return TransitionRepository.ToDomain(entity);
    }

    [Theory]
    [InlineData("Drop Handover")]
    [InlineData("Drop Sync")]
    [InlineData("Rolling")]
    [InlineData("Relaxed")]
    [InlineData("1-Bar Drop Swap")]
    public void ACueTimedTransition_KeepsItsName_AndPlaysAsThatTransition(string presetName)
    {
        var builtIn = TransitionPresetLibrary.Build(presetName, null, 32);

        var loaded = RoundTrip(presetName, builtIn.Type, bars: 32);
        var model = loaded.ToTransitionModel();

        Assert.Equal(presetName, loaded.PresetName);
        Assert.Equal(TransitionType.EqSwap, model.Type);
        Assert.Equal(builtIn.EqSwapLow, model.EqSwapLow);
        Assert.Equal(builtIn.EqSwapMid, model.EqSwapMid);
        Assert.Equal(builtIn.EqHardLowSwap, model.EqHardLowSwap);
        Assert.Equal(builtIn.EqHardLowSwapAtEnd, model.EqHardLowSwapAtEnd);
        Assert.Equal(builtIn.EqDropHandoverShape, model.EqDropHandoverShape);
    }

    [Theory]
    [InlineData("Blend", TransitionType.EqSwap)]
    [InlineData("Wave", TransitionType.WaveDuck)]
    [InlineData("Fade", TransitionType.Crossfade)]
    [InlineData("Rise", TransitionType.FilterSweep)]
    [InlineData("Cut", TransitionType.Cut)]
    public void AFixedTechnique_PlaysAsItsOwnType_NotACrossfade(string presetName, TransitionType type)
    {
        var loaded = RoundTrip(presetName, type);

        Assert.Equal(presetName, loaded.PresetName);
        Assert.Equal(type, loaded.ToTransitionModel().Type);
    }

    [Fact]
    public void Labels_NameTheCueTimedTransition()
    {
        Assert.Equal("Drop Handover", TransitionLabelFormatter.FriendlyTechnique("Drop Handover"));
        Assert.Equal("EQ swap", TransitionLabelFormatter.FriendlyTechnique("Blend"));
    }
}
