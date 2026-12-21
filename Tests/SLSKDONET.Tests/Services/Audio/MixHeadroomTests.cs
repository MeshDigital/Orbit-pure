using System;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// The playing track must not get quieter when the next one comes in. Hot masters filled the mix bus on their own,
/// so its limiter turned everything down as soon as a second track was added.
/// </summary>
public sealed class MixHeadroomTests
{
    private const int Rate = 44100;
    private const double Lead = 1000; // only the outgoing track plays this tone

    /// <summary>How much the outgoing track's level moves (dB) once a hot incoming track is in, before the drop.</summary>
    private static double OutgoingLevelChangeDb(float deckGain)
    {
        MixBusDeck Deck(double bass, double lead)
        {
            var eq = new AudioPlayerService.ThreeBandGainProvider(new TestTones(Rate, (bass, 0.6), (lead, 0.35)));
            var gain = new VolumeSampleProvider(eq);
            return new MixBusDeck { Source = gain, Gain = gain, Eq = eq, LoudnessGain = deckGain };
        }

        var model = TransitionPresetLibrary.Build("Drop Sync");
        model.EqDjShape = DjFaderShape.DoubleDrop(0.5);
        const long duration = Rate * 8;
        var bus = new AutoMixBusSampleProvider(Rate);
        bus.SetActiveDeck(Deck(60, Lead));
        bus.ScheduleTransition(new ScheduledMixTransition
        {
            Incoming = Deck(70, 1700),
            StartFrame = Rate * 2,
            DurationFrames = duration,
            DurationSeconds = 8,
            Region = AutoMixBusSampleProvider.BuildRegion(model, duration),
        });
        var mix = new float[Rate * 2 * 5];
        bus.Read(mix, 0, mix.Length);
        return 20 * Math.Log10(ToneLevel(mix, 3) / ToneLevel(mix, 0.5));
    }

    /// <summary>Level of <see cref="Lead"/> in the second starting at <paramref name="from"/>.</summary>
    private static double ToneLevel(float[] stereo, double from)
    {
        double sin = 0, cos = 0;
        int start = (int)(from * Rate);
        for (int i = start; i < start + Rate; i++)
        {
            double phase = 2 * Math.PI * Lead * i / Rate;
            sin += stereo[2 * i] * Math.Sin(phase);
            cos += stereo[2 * i] * Math.Cos(phase);
        }
        return 2 * Math.Sqrt(sin * sin + cos * cos) / Rate;
    }

    [Fact]
    public void PlayingTrack_KeepsItsLevel_WhenTheNextTrackComesIn()
    {
        Assert.True(OutgoingLevelChangeDb(1f) < -2, "without headroom this signal shows the drop; if not, the test proves nothing");
        Assert.InRange(OutgoingLevelChangeDb(AudioPlayerService.ComputeDeckGain(false, -14, null)), -0.5, 0.5);
    }

    [Theory]
    [InlineData(false, -14, -5)] // no normalisation: hot masters need the full room
    [InlineData(true, -14, 0)]   // normalised to -14 there is room already; taking more would only be quieter
    [InlineData(true, -8, -2)]
    [InlineData(true, -5, -5)]
    public void Headroom_OnlyTakesWhatNormalisationDoesNotLeave(bool normalise, double target, double expectedDb)
    {
        double withoutHeadroom = AudioPlayerService.ComputeLoudnessGainForTarget(normalise, target, -4);
        double headroomDb = 20 * Math.Log10(AudioPlayerService.ComputeDeckGain(normalise, target, -4) / withoutHeadroom);
        Assert.Equal(expectedDb, headroomDb, 2);
    }
}
