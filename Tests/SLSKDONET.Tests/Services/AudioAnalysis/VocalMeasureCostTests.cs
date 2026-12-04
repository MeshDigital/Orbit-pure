using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Audio.Separation;
using SLSKDONET.Services.AudioAnalysis;
using Xunit;

namespace SLSKDONET.Tests.Services.AudioAnalysis;

/// <summary>
/// Measuring vocals with the high-quality model set ran all four networks (about 4 minutes a track), and a track
/// that hit the time limit counted as "cancelled", which ended a whole Prep for Mix run.
/// </summary>
[Collection(NonParallelCollection.Name)]
public sealed class VocalMeasureCostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetDirectoryName(OrbitPaths.LibraryDbPath)!, "vocal-cost-" + Guid.NewGuid().ToString("N"));
    private readonly string? _profile = Environment.GetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable);

    public VocalMeasureCostTests()
    {
        Directory.CreateDirectory(_dir);
        // The stem cache lives in the app's data folder: keep it inside the test folder.
        Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _dir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _profile);
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* intentional: best-effort cleanup of the isolated test folder */ }
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new();
    }

    private sealed class StuckSeparator : IStemSeparator
    {
        public int FullRuns, VocalRuns;
        public string Name => "stuck";
        public bool IsAvailable => true;
        public string ModelTag => "stuck-1";
        public bool CanSeparateVocalsAlone => true;

        public async Task<Dictionary<StemType, string>> SeparateAsync(string input, string output, CancellationToken ct = default)
        {
            FullRuns++;
            await Task.Delay(Timeout.Infinite, ct);
            return new();
        }

        public async Task<Dictionary<StemType, string>> SeparateVocalsAsync(string input, string output, CancellationToken ct = default)
        {
            VocalRuns++;
            await Task.Delay(Timeout.Infinite, ct);
            return new();
        }
    }

    private (VocalActivityService Service, StuckSeparator Separator) Create()
    {
        var file = Path.Combine(_dir, "track.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(file, new NAudio.Wave.WaveFormat(44100, 2)))
            writer.WriteSamples(new float[44100], 0, 44100);
        using (var db = new AppDbContext())
        {
            db.Database.EnsureCreated();
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = "slow", Artist = "A", Title = "Slow", FilePath = file, Format = "wav" });
            db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = "slow", TrackDuration = 200 });
            db.SaveChanges();
        }
        var separator = new StuckSeparator();
        var service = new VocalActivityService(new Factory(),
            new CachedStemSeparator(separator, new StemCacheService(NullLogger<StemCacheService>.Instance), NullLogger<CachedStemSeparator>.Instance),
            NullLogger<VocalActivityService>.Instance, new EventBusService());
        return (service, separator);
    }

    [Fact]
    public async Task ATrackThatTakesTooLong_FailsAlone_InsteadOfCancellingTheRun()
    {
        using var scope = new FreshDatabaseScope();
        var (service, separator) = Create();
        service.TimeoutFor = _ => TimeSpan.FromMilliseconds(50);

        await service.EnsureVocalDataAsync(new[] { "slow" }); // used to throw OperationCanceledException

        Assert.Equal(1, separator.VocalRuns);   // only the vocals…
        Assert.Equal(0, separator.FullRuns);    // …never all four stems
        using var db = new AppDbContext();
        Assert.Null(db.AudioFeatures.Single(f => f.TrackUniqueHash == "slow").VocalSectionsJson); // still unmeasured
    }

    [Fact]
    public async Task TheUsersOwnCancel_StillCancels()
    {
        using var scope = new FreshDatabaseScope();
        var (service, _) = Create();
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EnsureVocalDataAsync(new[] { "slow" }, cts.Token));
    }

    [Fact]
    public void TheHighQualitySet_NeedsOneNetworkForVocals_AndASingleModelNeedsItself()
    {
        var bag = DemucsModelManager.HtDemucsFtFiles.Select(f => new DemucsModelFile(f.FileName, f.Stem)).ToList();

        Assert.Equal("htdemucs_ft_vocals.onnx", Assert.Single(DemucsOnnxSeparator.VocalFiles(bag)).Path);
        Assert.Equal("htdemucs.onnx", Assert.Single(DemucsOnnxSeparator.VocalFiles(new[] { new DemucsModelFile("htdemucs.onnx") })).Path);
    }

    [Fact]
    public void AModelDownloadedWhileOrbitRuns_IsFoundWithoutARestart()
    {
        var manager = DemucsModelManager.InFolders(_dir);
        Assert.False(manager.IsAvailable);

        File.WriteAllBytes(Path.Combine(_dir, DemucsModelManager.HtDemucsFileName), new byte[] { 1 });

        Assert.True(manager.IsAvailable);
        Assert.Equal("htdemucs", manager.SetName);
    }
}
