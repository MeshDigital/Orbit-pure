using System.Linq;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Transitions;
using Xunit;

namespace SLSKDONET.Tests.Engine;

public class EnhancedMixPlannerTests
{
    private const double Bpm = 174;
    private static readonly double Bar = 240.0 / Bpm;
    private const double Downbeat = 0.5;
    private static double AtBar(int bars) => Downbeat + bars * Bar;

    private static TrackStructure Dnb(double energy = 0.8) => new()
    {
        DurationSeconds = 300, Bpm = Bpm, FirstDownbeat = Downbeat,
        Drop1 = AtBar(32), Drop2 = AtBar(96), OutroCue = 295, LastSound = 298, Energy = energy,
    };

    [Fact]
    public void OptInPlanner_ChoosesDoubleDrop_AndHandsBassToIncomingOnTheDrop()
    {
        var a = Dnb();
        var b = Dnb();

        var plan = EnhancedMixPlanner.Plan(a, b);

        Assert.NotNull(plan);
        Assert.Equal(PlannedTransitionKind.DropSync, plan!.Primary.Kind);
        Assert.NotNull(plan.Primary.RunUpBars);
        Assert.Equal(EnhancedMixDeck.Current, plan.BassSpans[0].Owner);
        Assert.Equal(EnhancedMixDeck.Incoming, plan.BassSpans[1].Owner);
        double drop = plan.Primary.RunUpBars!.Value * Bar;
        Assert.Equal(drop, plan.BassSpans[1].StartSeconds, 6);
        Assert.Contains(plan.Automation, e => e.Deck == EnhancedMixDeck.Incoming
            && e.Band == MixAutomationBand.LowEq && e.Value == 1 && e.TimeSeconds == drop);
    }

    [Fact]
    public void AutomaticBassOff_LeavesBassAutomationEmpty()
    {
        var plan = EnhancedMixPlanner.Plan(Dnb(), Dnb(),
            options: new EnhancedMixOptions { AutomaticBassOwnership = false });

        Assert.NotNull(plan);
        Assert.DoesNotContain(plan!.Automation, e => e.Band == MixAutomationBand.LowEq);
        Assert.Single(plan.BassSpans);
        Assert.Null(plan.BassSpans[0].Owner);
    }

    [Fact]
    public void MeasuredOutgoingVocal_DucksTheIncomingMidAndHighInsteadOfLeavingTheClash()
    {
        var probe = EnhancedMixPlanner.Plan(Dnb(), Dnb())!;
        double source = probe.Primary.SourceTriggerSeconds;
        var a = Dnb() with { VocalSections = new[] { new VocalSection(source + 1, source + 3) } };
        var b = Dnb() with { VocalSections = System.Array.Empty<VocalSection>() };

        var plan = EnhancedMixPlanner.Plan(a, b);

        Assert.NotNull(plan);
        Assert.Contains(plan!.VocalDucks, d => d.DuckedDeck == EnhancedMixDeck.Incoming && d.DepthDb == -12);
        Assert.Contains(plan.Automation, e => e.Deck == EnhancedMixDeck.Incoming
            && e.Band == MixAutomationBand.MidEq && e.Value < 0.3);
        Assert.Contains(plan.Automation, e => e.Deck == EnhancedMixDeck.Incoming
            && e.Band == MixAutomationBand.HighEq && e.Value == 1);
    }

    [Fact]
    public void ThreeTrackLookAhead_KeepsAFeasibleFollowingHandover()
    {
        var plan = EnhancedMixPlanner.Plan(Dnb(), Dnb(), Dnb());

        Assert.NotNull(plan);
        Assert.NotNull(plan!.Following);
        Assert.Contains("next:", plan.Summary);
        Assert.DoesNotContain(plan.Conflicts, c => c.Contains("runway"));
    }

    [Fact]
    public void PlannedBassRampAndVocalDuck_AreReadableByTheLiveAutomationExecutor()
    {
        var probe = EnhancedMixPlanner.Plan(Dnb(), Dnb())!;
        double source = probe.Primary.SourceTriggerSeconds;
        var a = Dnb() with { VocalSections = new[] { new VocalSection(source + 1, source + 3) } };
        var b = Dnb() with { VocalSections = System.Array.Empty<VocalSection>() };
        var plan = EnhancedMixPlanner.Plan(a, b)!;
        double drop = plan.Primary.RunUpBars!.Value * Bar;
        double lowRamp = plan.BassSpans[1].CrossfadeSeconds;

        Assert.Equal(0, SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.LowEq, drop, 1));
        Assert.Equal(1, SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.LowEq, drop + lowRamp + 0.001, 0));
        Assert.True(SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.MidEq, 2, 1) < 0.3);
        Assert.Equal(1, SLSKDONET.Services.Audio.AutoMixBusSampleProvider.ValueAt(
            plan.Automation, EnhancedMixDeck.Incoming, MixAutomationBand.MidEq, 4, 1));
    }
}
