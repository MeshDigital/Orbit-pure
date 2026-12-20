using System;
using System.Diagnostics;
using System.Reactive.Subjects;
using Avalonia.Controls;
using SLSKDONET.Services.Audio;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// The shared playhead attached property: a waveform whose track is the playing one follows the
/// clock, and goes back to the start when another track (or nothing) is playing.
/// </summary>
[Collection("HeadlessMainWindow")]
public sealed class LivePlayheadHeadlessTests
{
    [Fact]
    public void Waveform_FollowsItsTrackHash_AndResetsWhenThatTrackStopsPlaying()
    {
        HeadlessUiHost.Run(s =>
        {
            var samples = new Subject<NowPlayingSample>();
            var clock = new NowPlayingClock(samples);
            var previous = LivePlayhead.ClockOverride;
            LivePlayhead.ClockOverride = clock;
            var window = new Window { Width = 320, Height = 120 };
            try
            {
                var waveform = new WaveformControl();
                LivePlayhead.SetTrackHash(waveform, "track-a");
                window.Content = waveform;
                window.Show();
                s.PumpUi(5);

                samples.OnNext(new NowPlayingSample("track-a", 0.42, 200, null, 0, true));
                WaitUntil(s, () => Math.Abs(waveform.Progress - 0.42f) < 0.005f);
                Assert.InRange(waveform.Progress, 0.415f, 0.425f);

                // The incoming track of a mix is playing too.
                samples.OnNext(new NowPlayingSample("track-b", 0.1, 200, "track-a", 0.7, true));
                WaitUntil(s, () => Math.Abs(waveform.Progress - 0.7f) < 0.005f);
                Assert.InRange(waveform.Progress, 0.695f, 0.705f);

                // Another track is playing alone: the playhead is no longer this waveform's.
                samples.OnNext(new NowPlayingSample("track-c", 0.5, 200, null, 0, true));
                WaitUntil(s, () => waveform.Progress == 0f);
                Assert.Equal(0f, waveform.Progress);
            }
            finally
            {
                window.Close();
                samples.Dispose();
                LivePlayhead.ClockOverride = previous;
                s.PumpUi(5);
            }
        });
    }

    private static void WaitUntil(HeadlessSession session, Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            session.PumpUi(2);
            if (condition()) break;
            if (sw.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("The live playhead did not follow the clock within 5s.");
            System.Threading.Thread.Sleep(10);
        }
        session.PumpUi(2);
    }
}
