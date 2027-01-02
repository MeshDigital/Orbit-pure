using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.Playlist;
using Xunit;

namespace SLSKDONET.Tests.Services.Playlist;

/// <summary>AC5: the order a mix plays in, and the tempo check when Mix starts.</summary>
public class FlowOrderTests
{
    private static AudioFeaturesEntity Track(string hash, float bpm, string key = "8A", int energy = 5) =>
        new() { TrackUniqueHash = hash, Bpm = bpm, CamelotKey = key, EnergyScore = energy };

    private static double[,] Line(params double[] at)
    {
        var cost = new double[at.Length, at.Length];
        for (int i = 0; i < at.Length; i++)
            for (int j = 0; j < at.Length; j++)
                cost[i, j] = Math.Abs(at[i] - at[j]);
        return cost;
    }

    [Fact]
    public void Order_WalksALineOfTracks_InsteadOfJumpingBackAtTheEnd()
    {
        // Greedy from the middle goes one way and then has to jump over everything.
        var cost = Line(5, 0, 9, 3, 1, 7, 4, 2);
        var order = FlowOrder.Order(cost);
        Assert.Equal(9, FlowOrder.Total(order, cost), 6);
        Assert.Equal(Enumerable.Range(0, 8), order.OrderBy(i => i));
    }

    [Fact]
    public void Order_KeepsTheChosenFirstTrack()
    {
        var cost = Line(5, 0, 9, 3, 1, 7, 4, 2);
        var order = FlowOrder.Order(cost, start: 0);
        Assert.Equal(0, order[0]);
        Assert.Equal(13, FlowOrder.Total(order, cost), 6); // 5 → 9 → 0
    }

    [Fact]
    public void Order_IsNeverWorseThanTheListItGot_AndHoldsEveryTrackOnce()
    {
        var random = new Random(7);
        for (int run = 0; run < 20; run++)
        {
            int n = random.Next(2, 40);
            var cost = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    cost[i, j] = random.NextDouble() * 10; // different per direction
            var places = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    places[i, j] = random.NextDouble();

            foreach (var place in new[] { null, places })
            {
                var order = FlowOrder.Order(cost, -1, place);
                Assert.Equal(Enumerable.Range(0, n), order.OrderBy(i => i));
                Assert.True(FlowOrder.Total(order, cost, place) <= FlowOrder.Total(Enumerable.Range(0, n).ToArray(), cost, place) + 1e-9);
            }
        }
    }

    [Fact]
    public void HalfAndDoubleTime_AreTheSameTempo()
    {
        var options = new PlaylistOptimizerOptions();
        Assert.Equal(0, PlaylistOptimizer.EdgeCost(Track("a", 87), Track("b", 174), options), 6);
        Assert.True(PlaylistOptimizer.EdgeCost(Track("a", 128), Track("b", 174), options) > options.BpmJumpPenalty);
    }

    [Fact]
    public void AnUnknownTempo_IsNotAFreeBridge()
    {
        var options = new PlaylistOptimizerOptions();
        double unknown = PlaylistOptimizer.EdgeCost(Track("a", 128), Track("b", 0), options);
        Assert.InRange(unknown, 1, options.BpmJumpPenalty - 1);
    }

    [Fact]
    public void AnEnergyStepOverTheLimit_CostsExtra()
    {
        var limited = new PlaylistOptimizerOptions { MaxEnergyJump = 3 };
        double small = PlaylistOptimizer.EdgeCost(Track("a", 128, energy: 3), Track("b", 128, energy: 6), limited);
        double large = PlaylistOptimizer.EdgeCost(Track("a", 128, energy: 3), Track("b", 128, energy: 7), limited);
        Assert.True(large > small + limited.EnergyJumpPenalty);
    }

    [Fact]
    public void AWave_GoesUpAndDown_AndKeepsMatchingKeysTogether()
    {
        // Two keys far apart, each with every energy.
        var energy = new double[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var options = new PlaylistOptimizerOptions { EnergyCurve = EnergyCurvePattern.Wave };
        var place = PlaylistOptimizer.EnergyCurveCost(energy, options)!;
        var order = FlowOrder.Order(new double[8, 8], -1, place).Select(i => energy[i]).ToArray();
        int peak = Array.IndexOf(order, 8);
        Assert.InRange(peak, 3, 4);
        Assert.Equal(order.Take(peak + 1).OrderBy(e => e), order.Take(peak + 1));
        Assert.Equal(order.Skip(peak).OrderByDescending(e => e), order.Skip(peak));
        Assert.Null(PlaylistOptimizer.EnergyCurveCost(energy, new PlaylistOptimizerOptions()));
    }

    private static async Task<List<PlaylistTrack>> SeedAsync(params float[] bpms)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var tracks = bpms.Select((bpm, i) => new PlaylistTrack
        {
            Id = Guid.NewGuid(), TrackUniqueHash = $"flow-{i}-{tag}", Title = $"{bpm}", Artist = "A", BPM = bpm,
        }).ToList();
        await using var db = new AppDbContext();
        db.AudioFeatures.AddRange(tracks.Select(t => Track(t.TrackUniqueHash, (float)t.BPM!.Value)));
        await db.SaveChangesAsync();
        return tracks;
    }

    private static MixFlowPlanner Planner() => new(new PlaylistOptimizer(NullLogger<PlaylistOptimizer>.Instance));

    [Fact]
    public async Task StartingAMix_FindsTheTempoJumps_AndAnOrderWithFewer()
    {
        var tracks = await SeedAsync(174, 126, 87, 128, 175, 125);
        var plan = await Planner().PlanAsync(tracks);

        Assert.NotNull(plan);
        Assert.True(plan!.IsWorthwhile);
        Assert.Equal(5, plan.Changes);
        Assert.Equal(5, plan.JumpsBefore);
        Assert.Equal(1, plan.JumpsAfter); // one step between the house and the drum & bass
        Assert.Equal(tracks.Select(t => t.Id).OrderBy(i => i), plan.Ordered.Select(t => t.Id).OrderBy(i => i));
    }

    [Fact]
    public async Task StartingHalfway_OnlyOrdersWhatStillHasToPlay()
    {
        var tracks = await SeedAsync(174, 126, 128, 175, 125, 87);
        var plan = await Planner().PlanAsync(tracks, tracks[2].Id);
        Assert.Equal(tracks.Take(3).Select(t => t.Id), plan!.Ordered.Take(3).Select(t => t.Id));
        Assert.Equal(6, plan.Ordered.Count);
        Assert.Equal((3, 3, 1), (plan.Changes, plan.JumpsBefore, plan.JumpsAfter));
    }

    [Fact]
    public async Task AListThatFlowsAlready_IsLeftAlone()
    {
        Assert.Null(await Planner().PlanAsync(await SeedAsync(172, 174, 87, 175)));
    }

    [Fact]
    public async Task ATrackThatIsInTheListTwice_KeepsBothPlays_NotBackToBack()
    {
        var tracks = await SeedAsync(174, 126, 87, 128, 175, 125);
        tracks.Add(new PlaylistTrack { Id = Guid.NewGuid(), TrackUniqueHash = tracks[0].TrackUniqueHash, BPM = 174 });
        var plan = await Planner().PlanAsync(tracks);
        Assert.Equal(7, plan!.Ordered.Count);
        Assert.Equal(7, plan.Ordered.Select(t => t.Id).Distinct().Count());
    }

    [Theory]
    [InlineData(40, 3, 2, false)] // one less in a long set: not worth a question
    [InlineData(40, 3, 1, true)]
    [InlineData(5, 1, 0, true)]
    public void OnlyARealGain_IsWorthAQuestion(int changes, int before, int after, bool expected) =>
        Assert.Equal(expected, new MixFlowPlan(Array.Empty<PlaylistTrack>(), changes, before, after, 0, 0).IsWorthwhile);
}
