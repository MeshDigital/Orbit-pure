using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services.Components;
using SLSKDONET.Services.Similarity;
using Xunit;

namespace SLSKDONET.Tests.Services.Similarity;

public sealed class SimilarityIndexTests
{
    private static float[] UnitVector(int dim, int hotIndex, float secondaryWeight = 0f, int secondaryIndex = 1)
    {
        var v = new float[dim];
        v[hotIndex] = 1f;
        if (secondaryWeight != 0f && secondaryIndex < dim)
            v[secondaryIndex] = secondaryWeight;
        double norm = Math.Sqrt(v.Sum(x => (double)x * x));
        for (int i = 0; i < dim; i++) v[i] = (float)(v[i] / norm);
        return v;
    }

    [Fact]
    public async Task MixedDimensions_Clap512AndLegacy1280_SearchOwnBucketWithoutDroppingMinority()
    {
        using var index = new SimilarityIndex(NullLogger<SimilarityIndex>.Instance);

        // 4 legacy 1280-D tracks outnumber 3 newly analysed 512-D CLAP tracks.
        // Previously SimilarityIndex dropped the minority dimension completely, causing
        // GetSimilarTracksAsync("clap-query") to return empty until >50% were re-analysed.
        await index.SeedIndexAsync(new[]
        {
            ("effnet-1", UnitVector(1280, 0)),
            ("effnet-2", UnitVector(1280, 0, 0.2f, 1)),
            ("effnet-3", UnitVector(1280, 0, 1.5f, 1)),
            ("effnet-4", UnitVector(1280, 2)),
            ("clap-query", UnitVector(512, 0)),
            ("clap-close", UnitVector(512, 0, 0.1f, 1)),
            ("clap-far", UnitVector(512, 5)),
        });

        Assert.Equal(7, index.IndexSize);

        var clapMatches = await index.GetSimilarTracksAsync("clap-query", topN: 5);
        Assert.Equal(2, clapMatches.Count);
        Assert.Equal("clap-close", clapMatches[0].TrackHash);
        Assert.Equal("clap-far", clapMatches[1].TrackHash);
        Assert.True(clapMatches[0].Score > 0.99);
        Assert.True(clapMatches[1].Score < 0.01);

        var effnetMatches = await index.GetSimilarTracksAsync("effnet-1", topN: 5);
        Assert.Equal(3, effnetMatches.Count);
        Assert.Equal("effnet-2", effnetMatches[0].TrackHash);
        Assert.Equal("effnet-3", effnetMatches[1].TrackHash);
        Assert.Equal("effnet-4", effnetMatches[2].TrackHash);
    }

    [Fact]
    public async Task ExcludeHashes_FiltersOutAlreadyPresentPlaylistTracks()
    {
        using var index = new SimilarityIndex(NullLogger<SimilarityIndex>.Instance);
        await index.SeedIndexAsync(new[]
        {
            ("q", UnitVector(512, 0)),
            ("a", UnitVector(512, 0, 0.1f, 1)),
            ("b", UnitVector(512, 0, 0.5f, 1)),
        });

        var matches = await index.GetSimilarTracksAsync("q", topN: 5, excludeHashes: new[] { "a" });
        Assert.Single(matches);
        Assert.Equal("b", matches[0].TrackHash);
    }

    [Fact]
    public void ModelFiles_SearchesToolsModels_ThenLegacyEssentia_ThenDownloads()
    {
        var root = Path.Combine(Path.GetTempPath(), $"orbit-modelfiles-{Guid.NewGuid():N}");
        var downloads = Path.Combine(root, "downloads");
        try
        {
            Directory.CreateDirectory(downloads);
            const string file = "clap_htsat_audio_fp16.onnx";

            Assert.False(ModelFiles.Exists(file, root, downloads));

            // 1. Download directory fallback
            var dlPath = Path.Combine(downloads, file);
            File.WriteAllText(dlPath, "dl");
            Assert.Equal(dlPath, ModelFiles.Find(file, root, downloads));

            // 2. Legacy Tools/Essentia/models overrides downloads
            var legacyDir = Directory.CreateDirectory(ModelFiles.LegacyEssentiaModelsDirectory(root)).FullName;
            var legacyPath = Path.Combine(legacyDir, file);
            File.WriteAllText(legacyPath, "legacy");
            Assert.Equal(legacyPath, ModelFiles.Find(file, root, downloads));

            // 3. Neutral Tools/Models overrides legacy
            var bundledDir = Directory.CreateDirectory(ModelFiles.BundledDirectory(root)).FullName;
            var bundledPath = Path.Combine(bundledDir, file);
            File.WriteAllText(bundledPath, "bundled");
            Assert.Equal(bundledPath, ModelFiles.Find(file, root, downloads));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
