using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Previous while a mix plays undoes the mix and puts the outgoing track back 16 bars before its
/// drop, never at its start (user, 2026-12-20), and at least 16 beats before the mix-out point, so the mix can
/// play again from its start, lined up.
/// </summary>
public class PreviousDuringMixTests
{
    private const double Bpm = 174;
    private static readonly double Bar = 240.0 / Bpm;

    /// <summary>A 16-bar Drop Handover's window is exactly the 16 bars before the drop. Going back to
    /// "16 bars before the drop" put the track right on its mix-out point: the mix restarted at once,
    /// and eight presses in a row all landed on 90.9 s (log, 2026-12-20). Now 16 beats of the
    /// outgoing track play on their own first.</summary>
    [Fact]
    public void DropHandover_GoesBack16BeatsBeforeTheMixOutPoint_NotOntoIt()
    {
        double drop2 = 400;
        double mixStart = drop2 - 16 * Bar;

        double target = PlayerViewModel.PreviousDuringMixSeconds(mixStart, 16 * Bar, Bpm, 100, drop2);

        Assert.Equal(mixStart - 4 * Bar, target, 6);
    }

    [Fact]
    public void A32BarRunUp_Leaves16BeatsBeforeTheMixOutPoint_SoTheMixStaysLinedUp()
    {
        double drop2 = 400;
        double mixStart = drop2 - 32 * Bar;

        Assert.Equal(mixStart - 4 * Bar, PlayerViewModel.PreviousDuringMixSeconds(mixStart, 32 * Bar, Bpm, 100, drop2), 6);
    }

    [Fact]
    public void AMixAtTheOutro_ReplaysTheLastDrop()
    {
        // Relaxed, outro into intro: the mix starts after the outgoing track's last drop.
        double drop2 = 413.5, mixStart = 436;

        Assert.Equal(drop2 - 16 * Bar, PlayerViewModel.PreviousDuringMixSeconds(mixStart, 32 * Bar, Bpm, 159.3, drop2), 6);
    }

    [Fact]
    public void ADropAfterTheMix_IsNotTheOneToReplay()
    {
        double mixStart = 100;
        double target = PlayerViewModel.PreviousDuringMixSeconds(mixStart, 16 * Bar, Bpm, 60, 300);

        Assert.Equal(60 - 16 * Bar, target, 6);
    }

    [Fact]
    public void WithoutADrop_16BarsBeforeTheMixOutPoint_NeverTheStart()
    {
        Assert.Equal(200 - 16 * Bar, PlayerViewModel.PreviousDuringMixSeconds(200, 16 * Bar, Bpm), 6);
        Assert.Equal(0, PlayerViewModel.PreviousDuringMixSeconds(5, 16 * Bar, Bpm));
    }
}
