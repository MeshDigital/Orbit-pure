using System;
using System.IO;
using System.Linq;
using SLSKDONET.Services.Downloads;
using Xunit;

namespace SLSKDONET.Tests.Services.Downloads;

/// <summary>LF3 (#345): the staging path convention for in-flight .part files.</summary>
public class DownloadStagingPathTests
{
    [Fact]
    public void GetStagingDirectory_IsHiddenFolderUnderDownloadDir()
    {
        var dir = DownloadStagingPath.GetStagingDirectory(Path.Combine("C:", "music"));

        Assert.Equal(Path.Combine("C:", "music", ".orbit-staging"), dir);
    }

    [Fact]
    public void GetPartPath_IsHashKeyedInsideStaging()
    {
        var part = DownloadStagingPath.GetPartPath(Path.Combine("C:", "music"), "abc123");

        Assert.Equal(Path.Combine("C:", "music", ".orbit-staging", "abc123.part"), part);
    }

    [Theory]
    [InlineData("*nsync-it'sgonnabeme")] // these four never downloaded, December 2026
    [InlineData("eltonjohn-canyoufeelthelovetonight?")]
    [InlineData("superflu-superflu<3isaac")]
    [InlineData("célinedion-myheartwillgoon-lovethemefrom\"titanic\"")]
    [InlineData("artist-3:00am")]   // would go into a hidden stream of a file called "artist-3"
    [InlineData("ac/dc-tnt")]
    [InlineData("..\\..\\up-title")]
    public void GetPartPath_IsAFileThatCanBeMade_WhateverTheTitle(string hash)
    {
        var dir = Path.Combine(Path.GetTempPath(), "orbit-staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            var part = DownloadStagingPath.GetPartPath(dir, hash);
            Assert.Equal(part, DownloadStagingPath.GetPartPath(dir, hash)); // found again after a restart
            Directory.CreateDirectory(DownloadStagingPath.GetStagingDirectory(dir));
            File.WriteAllText(part, "x");
            Assert.Equal(new[] { part }, Directory.GetFiles(dir, "*.part", SearchOption.AllDirectories));
            Assert.Equal(DownloadStagingPath.GetStagingDirectory(dir), Path.GetDirectoryName(part));
            File.Move(part, part + ".flac");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GetPartPath_NeverGivesTwoTracksOneFile_AndStaysShort()
    {
        string Name(string hash) => Path.GetFileName(DownloadStagingPath.GetPartPath("music", hash));
        Assert.Equal(3, new[] { Name("a-why?"), Name("a-why*"), Name("a-why_") }.Distinct().Count());
        Assert.NotEqual(Name(new string('a', 400) + "1"), Name(new string('a', 400) + "2"));
        Assert.True(Name(new string('a', 400)).Length <= 155);
        Assert.Equal("&me-therapturept.iii.part", Name("&me-therapturept.iii")); // as before: a half-finished one goes on
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GetStagingDirectory_BlankDownloadDir_Throws(string? dir)
    {
        Assert.Throws<ArgumentException>(() => DownloadStagingPath.GetStagingDirectory(dir!));
    }
}
