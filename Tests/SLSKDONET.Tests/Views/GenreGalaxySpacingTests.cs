using System;
using System.Linq;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.Tests.Views;

/// <summary>Home's Genre Galaxy: the House planet sat on top of Drum and Bass whenever their orbits crossed.</summary>
public class GenreGalaxySpacingTests
{
    private static float Overlap((string Key, float X, float Y, float Radius)[] p) =>
        (from i in Enumerable.Range(0, p.Length) from j in Enumerable.Range(i + 1, p.Length - i - 1)
         select p[i].Radius + p[j].Radius - MathF.Sqrt(MathF.Pow(p[i].X - p[j].X, 2) + MathF.Pow(p[i].Y - p[j].Y, 2))).Max();

    /// <summary>The canvas' own orbits at the size of Home's card, for a few minutes of frames.</summary>
    [Theory]
    [InlineData(6, 1310)]
    [InlineData(8, 1310)]
    [InlineData(8, 900)]
    public void OrbitingPlanets_NeverCoverEachOther_AndNeverJump(int count, int width)
    {
        const float height = 240;
        var spacing = new GenreGalaxySpacing();
        (string Key, float X, float Y, float Radius)[]? last = null;
        float worstJump = 0, worstOverlap = float.MinValue;
        for (int frame = 0; frame < 8000; frame++)
        {
            float t = frame * 0.005f;
            var planets = Enumerable.Range(0, count).Select(i =>
            {
                float rx = width / 2f - 70, ry = height / 2f - 60;
                float angle = i * MathF.Tau / count + t * 1.5f / (i + 1) * (i % 2 == 0 ? 1 : -1);
                return (Key: "g" + i, X: width / 2f + MathF.Cos(angle) * rx * (0.22f + (float)i / count),
                    Y: height / 2f + MathF.Sin(angle) * ry * (0.22f + (float)i / count), Radius: i < 3 ? 40f : 24f);
            }).ToArray();
            spacing.Apply(planets, width, height);

            worstOverlap = Math.Max(worstOverlap, Overlap(planets));
            Assert.All(planets, p => Assert.True(p.X >= p.Radius - 0.1f && p.X <= width - p.Radius + 0.1f && p.Y >= p.Radius - 0.1f && p.Y <= height - p.Radius + 0.1f, $"{p} left the canvas"));
            if (last != null) worstJump = Math.Max(worstJump, planets.Zip(last, (a, b) => MathF.Sqrt(MathF.Pow(a.X - b.X, 2) + MathF.Pow(a.Y - b.Y, 2))).Max());
            last = planets;
        }
        Assert.True(worstOverlap <= 0, $"overlap {worstOverlap}");
        Assert.True(worstJump < 14, $"a planet moved {worstJump} px in one frame");
    }

    [Fact]
    public void PlanetsOnTheSameSpot_AreSeparated()
    {
        var planets = new[] { ("a", 200f, 120f, 40f), ("b", 200f, 120f, 40f) };
        new GenreGalaxySpacing().Apply(planets, 600, 240);
        Assert.True(Overlap(planets) <= 0);
    }

    [Fact]
    public void TooLittleRoom_StaysInsideAndFinite()
    {
        var planets = Enumerable.Range(0, 8).Select(i => ("g" + i, 50f, 40f, 40f)).ToArray();
        new GenreGalaxySpacing().Apply(planets, 100, 60);
        Assert.All(planets, p => Assert.True(float.IsFinite(p.Item2) && p.Item2 is >= 0 and <= 100 && p.Item3 is >= 0 and <= 60));
    }
}
