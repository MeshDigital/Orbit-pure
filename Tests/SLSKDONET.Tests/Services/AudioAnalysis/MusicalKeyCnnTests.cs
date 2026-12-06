using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Services.AudioAnalysis;
using Xunit;
using Xunit.Abstractions;

namespace SLSKDONET.Tests.Services.AudioAnalysis;

/// <summary>
/// MusicalKeyCNN (#698) against the reference Tools/export_musicalkeycnn_onnx.py writes: librosa's
/// CQT of a fixed test signal (an A minor chord) and the PyTorch logits for it.
/// </summary>
public class MusicalKeyCnnTests
{
    private static readonly string FixturePath =
        Path.Combine(AppContext.BaseDirectory, "TestData", "MusicalKeyCnn", "cqt_fixture.json");

    private readonly ITestOutputHelper _out;

    public MusicalKeyCnnTests(ITestOutputHelper output) => _out = output;

    private sealed record Fixture(int Bins, int Frames, double[][] Tones, float[] Cqt, float[] Logits, int Predicted);

    private static Fixture LoadFixture()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(FixturePath));
        var root = doc.RootElement;
        return new Fixture(
            root.GetProperty("bins").GetInt32(),
            root.GetProperty("frames").GetInt32(),
            root.GetProperty("tones").EnumerateArray().Select(t => t.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray(),
            root.GetProperty("cqt").EnumerateArray().Select(v => v.GetSingle()).ToArray(),
            root.GetProperty("logits").EnumerateArray().Select(v => v.GetSingle()).ToArray(),
            root.GetProperty("predicted").GetInt32());
    }

    /// <summary>The script's test_signal(): 20 s of the tones, summed in double, stored as float.</summary>
    private static float[] TestSignal(Fixture fixture)
    {
        var y = new float[MusicalKeyCqt.SampleRate * 20];
        for (int n = 0; n < y.Length; n++)
        {
            double t = (double)n / MusicalKeyCqt.SampleRate;
            double sum = 0;
            foreach (var tone in fixture.Tones) sum += tone[1] * Math.Sin(2 * Math.PI * tone[0] * t);
            y[n] = (float)sum;
        }
        return y;
    }

    /// <summary>
    /// True when the real ~1.9 MB ONNX model is present in the output directory rather than a
    /// 132-byte Git LFS pointer (CI does not pull LFS; release builds and local checkouts do).
    /// </summary>
    private static bool HasBundledModel()
        => File.Exists(MusicalKeyCnn.DefaultModelPath)
           && new FileInfo(MusicalKeyCnn.DefaultModelPath).Length > 1024;

    private static MusicalKeyCnn BundledModel()
    {
        var model = new MusicalKeyCnn();
        Assert.True(model.IsAvailable, $"The bundled model should be at {MusicalKeyCnn.DefaultModelPath}");
        return model;
    }

    [Fact]
    public void Cqt_MatchesLibrosa()
    {
        var fixture = LoadFixture();
        var spec = MusicalKeyCqt.Compute(TestSignal(fixture), out int frames);

        Assert.NotNull(spec);
        Assert.Equal(MusicalKeyCqt.Bins, fixture.Bins);
        Assert.Equal(fixture.Frames, frames);

        double sumDiff = 0, maxDiff = 0;
        for (int i = 0; i < spec!.Length; i++)
        {
            double d = Math.Abs(spec[i] - fixture.Cqt[i]);
            sumDiff += d;
            maxDiff = Math.Max(maxDiff, d);
        }
        double meanDiff = sumDiff / spec.Length;
        _out.WriteLine($"mean |C# - librosa| = {meanDiff:F5}, max = {maxDiff:F5} (values up to {fixture.Cqt.Max():F2})");
        Assert.True(meanDiff < 0.01, $"mean difference {meanDiff}");
        Assert.True(maxDiff < 0.15, $"max difference {maxDiff}");
    }

    [Fact]
    public void Onnx_MatchesPyTorchLogits()
    {
        if (!HasBundledModel())
        {
            _out.WriteLine($"Skipping ONNX parity test: {MusicalKeyCnn.DefaultModelPath} is missing or a Git LFS pointer.");
            return;
        }
        var fixture = LoadFixture();
        using var model = BundledModel();

        var logits = model.Run(fixture.Cqt, fixture.Frames);

        Assert.NotNull(logits);
        Assert.Equal(24, logits!.Length);
        for (int i = 0; i < 24; i++)
            Assert.True(Math.Abs(logits[i] - fixture.Logits[i]) < 1e-3, $"class {i}: {logits[i]} vs {fixture.Logits[i]}");
    }

    [Fact]
    public void Detect_AMinorChord_IsEightA()
    {
        if (!HasBundledModel())
        {
            _out.WriteLine($"Skipping ONNX detect test: {MusicalKeyCnn.DefaultModelPath} is missing or a Git LFS pointer.");
            return;
        }
        var fixture = LoadFixture();
        using var model = BundledModel();

        var estimate = model.Detect(TestSignal(fixture));

        Assert.NotNull(estimate);
        Assert.Equal(MusicalKeyCnn.KeyOf(fixture.Predicted), estimate!.Key);
        Assert.Equal("8A", estimate.Key.Camelot);
        Assert.Equal("A", estimate.Tonic);
        Assert.Equal("minor", estimate.Scale);
        Assert.InRange(estimate.Probability, estimate.RunnerUpProbability, 1f);
    }

    [Theory]
    [InlineData(0, "1A", "G#m")]
    [InlineData(7, "8A", "Am")]
    [InlineData(11, "12A", "C#m")]
    [InlineData(12, "1B", "B")]
    [InlineData(19, "8B", "C")]
    [InlineData(23, "12B", "E")]
    public void KeyOf_MapsClassesToCamelot(int cls, string camelot, string musical)
    {
        var key = MusicalKeyCnn.KeyOf(cls);
        Assert.Equal(camelot, key.Camelot);
        Assert.Equal(musical, key.Musical);
    }

    [Fact]
    public void TonicAndScale_RoundTripThroughTheCamelotTable()
    {
        // AudioAnalysisService stores Tonic/Scale in Key/Scale; everything else maps them back.
        for (int cls = 0; cls < 24; cls++)
        {
            var logits = new float[24];
            logits[cls] = 5f;
            var estimate = MusicalKeyCnn.Estimate(logits);
            Assert.Equal(estimate.Key.Camelot, KeyDetectionService.ToCamelotKey(estimate.Tonic, estimate.Scale));
        }
    }

    [Fact]
    public void ResolvesFromDependencyInjection()
    {
        using var provider = new ServiceCollection().AddLogging().AddSingleton<MusicalKeyCnn>().BuildServiceProvider();

        var model = provider.GetRequiredService<MusicalKeyCnn>();

        Assert.NotNull(model);
        if (HasBundledModel())
            Assert.True(model.IsAvailable);
    }

    [Fact]
    public void Estimate_IsSoftmaxOfTopTwo()
    {
        var logits = new float[24];
        logits[3] = 2f;
        logits[15] = 1f;

        var estimate = MusicalKeyCnn.Estimate(logits);

        double denominator = Math.Exp(2) + Math.Exp(1) + 22;
        Assert.Equal("4A", estimate.Key.Camelot);
        Assert.Equal("4B", estimate.RunnerUp.Camelot);
        Assert.Equal(Math.Exp(2) / denominator, estimate.Probability, 5);
        Assert.Equal(Math.Exp(1) / denominator, estimate.RunnerUpProbability, 5);
    }

    [Fact]
    public void MissingModel_IsUnavailable_AndDetectReturnsNull()
    {
        using var model = new MusicalKeyCnn(modelPath: Path.Combine(Path.GetTempPath(), $"no-model-{Guid.NewGuid():N}.onnx"));

        Assert.False(model.IsAvailable);
        Assert.Null(model.Detect(new float[MusicalKeyCqt.SampleRate * 10]));
    }

    [Fact]
    public void ShortAudio_GivesNoInput()
    {
        Assert.Null(MusicalKeyCqt.Compute(new float[MusicalKeyCqt.HopLength * 10], out int frames));
        Assert.Equal(0, frames);
    }
}
