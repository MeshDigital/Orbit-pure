using System;
using System.IO;
using System.Linq;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services.Audio.Separation;
using Xunit;

namespace SLSKDONET.Tests.Services.Audio;

/// <summary>
/// The htdemucs ONNX exports (one combined "stems" output; the htdemucs_ft bag as four specialists) and the
/// 44.1 kHz the networks need. Before this, a combined output was skipped without a word (silent stems) and
/// 48 kHz audio went into the model unconverted.
/// </summary>
public sealed class DemucsModelSetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetDirectoryName(SLSKDONET.Data.OrbitPaths.LibraryDbPath)!, "demucs-set-" + Guid.NewGuid().ToString("N"));

    public DemucsModelSetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* intentional: best-effort cleanup of the isolated test folder */ }
    }

    [Fact]
    public void CombinedOutput_GivesAllFourStems_InDemucsOrder()
    {
        var slots = DemucsOnnxSeparator.MapOutputs(new[] { ("stems", new[] { 1, 4, 2, 343980 }) }, specialist: null);

        Assert.Equal(new[] { StemType.Drums, StemType.Bass, StemType.Other, StemType.Vocals }, slots.Select(s => s.Stem));
        Assert.Equal(new[] { 0, 1, 2, 3 }, slots.Select(s => s.Row));
    }

    [Fact]
    public void Specialist_KeepsOnlyItsOwnStem()
    {
        var slots = DemucsOnnxSeparator.MapOutputs(new[] { ("stems", new[] { 1, 4, 2, 343980 }) }, StemType.Vocals);

        var only = Assert.Single(slots);
        Assert.Equal(StemType.Vocals, only.Stem);
        Assert.Equal(3, only.Row);
    }

    [Fact]
    public void NamedOutputs_StillWork_AndSixStemsSkipGuitar()
    {
        var named = DemucsOnnxSeparator.MapOutputs(new[] { ("vocals", new[] { 1, 2, -1 }), ("drums", new[] { 1, 2, -1 }) }, null);
        Assert.Equal(new[] { StemType.Vocals, StemType.Drums }, named.Select(s => s.Stem));
        Assert.All(named, s => Assert.Equal(-1, s.Row));

        var six = DemucsOnnxSeparator.MapOutputs(new[] { ("stems", new[] { 1, 6, 2, 343980 }) }, null);
        Assert.Equal(5, six.Count);
        Assert.Equal(5, six.Single(s => s.Stem == StemType.Piano).Row);
    }

    [Fact]
    public void UnrecognisedOutputs_Throw_InsteadOfWritingSilence()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            DemucsOnnxSeparator.MapOutputs(new[] { ("output_0", new[] { 1, 8, 2 }) }, null));
        Assert.Contains("output_0", error.Message);
    }

    [Fact]
    public void Resampling_48kTo44k_KeepsDurationAndPitch()
    {
        const int from = 48_000, to = DemucsOnnxSeparator.ModelSampleRate;
        var tone = new float[from * 2 * 2]; // 2 s stereo, 1 kHz
        for (int i = 0; i < from * 2; i++)
            tone[i * 2] = tone[i * 2 + 1] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / from));

        var resampled = DemucsOnnxSeparator.ResampleInterleavedStereo(tone, from, to);

        Assert.Equal(to * 2 * 2, resampled.Length);
        // Pitch: count rising zero crossings of the left channel over the middle second.
        int crossings = 0;
        for (int i = to / 2 + 1; i < to / 2 + to; i++)
            if (resampled[(i - 1) * 2] < 0 && resampled[i * 2] >= 0) crossings++;
        Assert.InRange(crossings, 998, 1002);

        var back = DemucsOnnxSeparator.ResampleInterleavedStereo(resampled, to, from);
        Assert.Equal(tone.Length, back.Length);
    }

    [Fact]
    public void ResolveSet_PrefersTheFullFtBag_ThenHtDemucs_ThenTheLegacyFile()
    {
        var bundled = Directory.CreateDirectory(Path.Combine(_dir, "bundled")).FullName;
        var user = Directory.CreateDirectory(Path.Combine(_dir, "user")).FullName;
        var folders = new[] { bundled, user };

        var none = DemucsModelManager.ResolveSet(folders);
        Assert.Equal(Path.Combine(user, DemucsModelManager.ModelFileName), Assert.Single(none).Path);

        File.WriteAllBytes(Path.Combine(user, DemucsModelManager.HtDemucsFileName), new byte[] { 1 });
        Assert.Equal(DemucsModelManager.HtDemucsFileName, Path.GetFileName(Assert.Single(DemucsModelManager.ResolveSet(folders)).Path));

        // Three of the four specialists isn't a bag: still htdemucs.
        foreach (var (_, name) in DemucsModelManager.HtDemucsFtFiles.Take(3))
            File.WriteAllBytes(Path.Combine(user, name), new byte[] { 2 });
        Assert.Single(DemucsModelManager.ResolveSet(folders));

        File.WriteAllBytes(Path.Combine(user, DemucsModelManager.HtDemucsFtFiles[3].FileName), new byte[] { 3 });
        var bag = DemucsModelManager.ResolveSet(folders);
        Assert.Equal(4, bag.Count);
        Assert.Equal(new StemType?[] { StemType.Drums, StemType.Bass, StemType.Other, StemType.Vocals }, bag.Select(f => f.Specialist));
        Assert.Equal("htdemucs_ft", new DemucsModelManager(bag).SetName);

        // #677: external-STFT GPU-accelerated models take priority over legacy 316 MB exports when present.
        File.WriteAllBytes(Path.Combine(user, DemucsModelManager.HtDemucsExtStftFileName), new byte[] { 4 });
        var extSingle = DemucsModelManager.ResolveSet(folders);
        Assert.Equal(DemucsModelManager.HtDemucsExtStftFileName, Path.GetFileName(Assert.Single(extSingle).Path));
        Assert.Equal("htdemucs_ext_stft", new DemucsModelManager(extSingle).SetName);

        foreach (var (_, name) in DemucsModelManager.HtDemucsFtExtStftFiles)
            File.WriteAllBytes(Path.Combine(user, name), new byte[] { 5 });
        var extBag = DemucsModelManager.ResolveSet(folders);
        Assert.Equal(4, extBag.Count);
        Assert.Equal("htdemucs_ft_ext_stft", new DemucsModelManager(extBag).SetName);
    }

    [Fact]
    public void AFileUnderAPublishedName_ThatIsntThePublishedFile_IsRefused()
    {
        var path = Path.Combine(_dir, DemucsModelManager.HtDemucsFileName);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

        var manager = new DemucsModelManager(new[] { new DemucsModelFile(path) });

        Assert.Equal(DemucsModelIntegrity.Mismatch, manager.CheckIntegrity());
        Assert.False(manager.IsUsable);
    }

    [Fact]
    public void ReplacingAnyBagFile_ChangesTheCacheTag()
    {
        var files = DemucsModelManager.HtDemucsFtFiles
            .Select(f => { var p = Path.Combine(_dir, f.FileName); File.WriteAllBytes(p, new byte[] { (byte)f.Stem }); return new DemucsModelFile(p, f.Stem); })
            .ToList();
        var manager = new DemucsModelManager(files);
        var before = manager.ModelTag;
        Assert.StartsWith("htdemucs_ft-", before);

        File.WriteAllBytes(files[2].Path, new byte[] { 99 });
        File.SetLastWriteTimeUtc(files[2].Path, DateTime.UtcNow.AddMinutes(1));

        Assert.NotEqual(before, manager.ModelTag);
    }
}
