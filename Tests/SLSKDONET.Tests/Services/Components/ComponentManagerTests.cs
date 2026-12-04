using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Services.Components;
using Xunit;

namespace SLSKDONET.Tests.Services.Components;

/// <summary>Downloads are checked against their pinned checksum and size before use, and failures leave nothing behind.</summary>
public sealed class ComponentManagerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetDirectoryName(SLSKDONET.Data.OrbitPaths.LibraryDbPath)!, "components-" + Guid.NewGuid().ToString("N"));

    public ComponentManagerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* intentional: best-effort cleanup of the isolated test folder */ }
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(Files.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private ComponentDefinition Component(params ComponentDownload[] downloads) => new()
    {
        Id = "test", Name = "Test component", Purpose = "p", Unlocks = "u", Source = "s",
        Kind = ComponentKind.Download, InstallDirectory = _dir, Downloads = downloads,
        IsPresent = () => downloads.All(d => File.Exists(Path.Combine(_dir, d.TargetFileName))),
    };

    [Fact]
    public async Task AVerifiedDownload_IsInstalled_AndCanBeRemoved()
    {
        var body = Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray();
        var server = new FakeServer { Files = { ["https://example.test/model.onnx"] = body } };
        var component = Component(new ComponentDownload("https://example.test/model.onnx", Sha(body), body.Length, "model.onnx"));
        var manager = new ComponentManager(new[] { component }, handler: server);
        Assert.Equal(ComponentState.NotInstalled, manager.StateOf(component));

        var reports = new List<double>();
        var result = await manager.InstallAsync(component, new SyncProgress(reports.Add));

        Assert.True(result.Success, result.Message);
        Assert.Equal(body, File.ReadAllBytes(Path.Combine(_dir, "model.onnx")));
        Assert.Equal(ComponentState.Installed, manager.StateOf(component));
        Assert.Equal(1.0, reports.Last());
        Assert.Empty(Directory.GetFiles(_dir, "*.partial"));

        Assert.True(manager.Remove(component).Success);
        Assert.False(File.Exists(Path.Combine(_dir, "model.onnx")));
    }

    [Fact]
    public async Task AFileThatIsntThePinnedOne_IsRefused_AndNothingIsLeft()
    {
        var server = new FakeServer { Files = { ["https://example.test/model.onnx"] = new byte[] { 6, 6, 6 } } };
        var component = Component(new ComponentDownload("https://example.test/model.onnx", Sha(new byte[] { 1, 2, 3 }), 3, "model.onnx"));
        var manager = new ComponentManager(new[] { component }, handler: server);

        var result = await manager.InstallAsync(component);

        Assert.False(result.Success);
        Assert.Contains("isn't the expected file", result.Message);
        Assert.Empty(Directory.GetFiles(_dir));
        Assert.Equal(ComponentState.NotInstalled, manager.StateOf(component));
    }

    [Fact]
    public async Task AServerError_IsAFailure_NotAnInstall()
    {
        var component = Component(new ComponentDownload("https://example.test/gone.onnx", Sha(new byte[] { 1 }), 1, "gone.onnx"));
        var result = await new ComponentManager(new[] { component }, handler: new FakeServer()).InstallAsync(component);

        Assert.False(result.Success);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task OneFileIsTakenOutOfAZip()
    {
        var exe = new byte[] { 77, 90, 1, 2, 3 };
        var zip = MakeZip(("pkg/fpcalc.exe", exe), ("pkg/README", new byte[] { 1 }));
        var server = new FakeServer { Files = { ["https://example.test/fpcalc.zip"] = zip } };
        var component = Component(new ComponentDownload("https://example.test/fpcalc.zip", Sha(zip), zip.Length, "fpcalc.exe", "pkg/fpcalc.exe"));

        var result = await new ComponentManager(new[] { component }, handler: server).InstallAsync(component);

        Assert.True(result.Success, result.Message);
        Assert.Equal(exe, File.ReadAllBytes(Path.Combine(_dir, "fpcalc.exe")));
        Assert.Single(Directory.GetFiles(_dir)); // the archive itself isn't kept
    }

    [Fact]
    public async Task OneFileIsTakenOutOfATarGz()
    {
        var bin = new byte[] { 127, 69, 76, 70, 9 };
        var tgz = MakeTarGz("pkg/fpcalc", bin);
        var server = new FakeServer { Files = { ["https://example.test/fpcalc.tar.gz"] = tgz } };
        var component = Component(new ComponentDownload("https://example.test/fpcalc.tar.gz", Sha(tgz), tgz.Length, "fpcalc", "pkg/fpcalc", Executable: true));

        var result = await new ComponentManager(new[] { component }, handler: server).InstallAsync(component);

        Assert.True(result.Success, result.Message);
        Assert.Equal(bin, File.ReadAllBytes(Path.Combine(_dir, "fpcalc")));
    }

    [Fact]
    public async Task FilesAlreadyThereAndCorrect_AreNotDownloadedAgain()
    {
        byte[] a = { 1, 1, 1 }, b = { 2, 2, 2 };
        var server = new FakeServer { Files = { ["https://example.test/a"] = a, ["https://example.test/b"] = b } };
        var component = Component(
            new ComponentDownload("https://example.test/a", Sha(a), 3, "a.onnx"),
            new ComponentDownload("https://example.test/b", Sha(b), 3, "b.onnx"));
        File.WriteAllBytes(Path.Combine(_dir, "a.onnx"), a); // the first file of an interrupted set

        var result = await new ComponentManager(new[] { component }, handler: server).InstallAsync(component);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void TheCatalogPinsEveryDownload()
    {
        var tools = new SLSKDONET.Services.Platform.DefaultToolLocator(baseDirectory: _dir, rid: "win-x64", isWindows: true, isMacOS: false, pathEnv: "", fileExists: _ => false);
        var catalog = ComponentCatalog.Build(tools, ffmpeg: null, baseDirectory: _dir);

        foreach (var download in catalog.SelectMany(c => c.Downloads))
        {
            Assert.StartsWith("https://", download.Url);
            Assert.Matches(new Regex("^[0-9a-f]{64}$"), download.Sha256);
            Assert.True(download.SizeBytes > 0);
        }
        Assert.Equal(4, catalog.Single(c => c.Id == "stems-hq").Downloads.Count);
        foreach (var rid in new[] { "win-x64", "osx-arm64", "osx-x64", "linux-x64", "linux-arm64" })
            Assert.True(ComponentCatalog.Fpcalc.ContainsKey(rid), rid);
        // Every dependency is listed, bundled ones included, so none is invisible.
        Assert.Equal(new[] { "ffmpeg", "stems-standard", "stems-hq", "fpcalc", "essentia", "genre-models", "cue-detr" }, catalog.Select(c => c.Id));
    }

    [Fact]
    public void ADownloadedFpcalc_IsFoundByTheToolLocator()
    {
        var tools = new SLSKDONET.Services.Platform.DefaultToolLocator(baseDirectory: _dir, rid: "win-x64", isWindows: true, isMacOS: false, pathEnv: "", managedToolsDirectory: Path.Combine(_dir, "tools"));
        Assert.False(tools.IsAvailable(SLSKDONET.Services.Platform.ExternalTool.Fpcalc));

        Directory.CreateDirectory(Path.Combine(_dir, "tools", "chromaprint"));
        File.WriteAllBytes(Path.Combine(_dir, "tools", "chromaprint", "fpcalc.exe"), new byte[] { 1 });

        Assert.True(tools.IsAvailable(SLSKDONET.Services.Platform.ExternalTool.Fpcalc));
    }

    [Fact]
    public async Task ArchivedFile_IsReinstalledWhenExistingFileIsEmptyOrDamaged()
    {
        var goodBin = new byte[] { 77, 90, 9, 8, 7 };
        var zip = MakeZip(("pkg/fpcalc.exe", goodBin));
        var server = new FakeServer { Files = { ["https://example.test/fpcalc.zip?v=1"] = zip } };
        var component = Component(new ComponentDownload("https://example.test/fpcalc.zip?v=1", Sha(zip), zip.Length, "fpcalc.exe", "pkg/fpcalc.exe"));

        // Pre-seed a 0-byte broken file — IsVerified must NOT treat it as valid.
        File.WriteAllBytes(Path.Combine(_dir, "fpcalc.exe"), Array.Empty<byte>());

        using var manager = new ComponentManager(new[] { component }, handler: server);
        var result = await manager.InstallAsync(component);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, server.Requests);
        Assert.Equal(goodBin, File.ReadAllBytes(Path.Combine(_dir, "fpcalc.exe")));
    }

    [Fact]
    public void EnsureFreeSpace_DoesNotThrowOnUncPath()
    {
        using var manager = new ComponentManager(Array.Empty<ComponentDefinition>());
        var ex = Record.Exception(() => manager.EnsureFreeSpace(@"\\nonexistent-server\share\orbit-components", 1024));
        Assert.Null(ex);
    }

    [Fact]
    public async Task ExtractEntryAsync_HonoursCancellation()
    {
        var zipPath = Path.Combine(_dir, "sample.zip");
        var destPath = Path.Combine(_dir, "out.bin");
        File.WriteAllBytes(zipPath, MakeZip(("pkg/tool.bin", new byte[64 * 1024])));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ComponentManager.ExtractEntryAsync(zipPath, "https://example.test/sample.zip", "pkg/tool.bin", destPath, cts.Token));
    }

    [Fact]
    public async Task ComponentRowViewModel_CancelRaceAndDispose_DoNotThrowObjectDisposed()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var component = new ComponentDefinition
        {
            Id = "slow", Name = "Slow", Purpose = "p", Unlocks = "u", Source = "s",
            Kind = ComponentKind.Download,
            CustomInstall = async (_, ct) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return (true, "ok");
            },
            IsPresent = () => false,
        };

        using var manager = new ComponentManager(new[] { component });
        using var vm = new SLSKDONET.ViewModels.Components.ComponentsViewModel(manager, postToUi: a => a());
        var row = Assert.Single(vm.Rows);

        var installTask = row.InstallAsync();
        await started.Task;

        // Release and cancel concurrently; neither path may throw ObjectDisposedException.
        release.TrySetResult();
        row.Cancel();
        await installTask;
        row.Cancel(); // post-completion cancel is also a safe no-op
    }

    [Fact]
    public async Task ComponentRowViewModel_DisposeCancelsActiveInstall()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var component = new ComponentDefinition
        {
            Id = "slow", Name = "Slow", Purpose = "p", Unlocks = "u", Source = "s",
            Kind = ComponentKind.Download,
            CustomInstall = async (_, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return (true, "ok");
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            },
            IsPresent = () => false,
        };

        using var manager = new ComponentManager(new[] { component });
        var vm = new SLSKDONET.ViewModels.Components.ComponentsViewModel(manager, postToUi: a => a());
        var row = Assert.Single(vm.Rows);

        var installTask = row.InstallAsync();
        await started.Task;
        vm.Dispose();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await installTask;
    }

    [Fact]
    public async Task SettingsAudioSetupGateway_RoutesFfmpegThroughComponentManager()
    {
        var installed = false;
        var ffmpegDef = new ComponentDefinition
        {
            Id = "ffmpeg", Name = "FFmpeg", Purpose = "p", Unlocks = "u", Source = "s",
            Kind = ComponentKind.Download,
            CustomInstall = (_, _) => { installed = true; return Task.FromResult((true, "FFmpeg installed.")); },
            IsPresent = () => installed,
        };
        using var manager = new ComponentManager(new[] { ffmpegDef });
        var gateway = new SLSKDONET.ViewModels.Setup.SettingsAudioSetupGateway(
            settings: null!,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<SLSKDONET.ViewModels.Setup.SettingsAudioSetupGateway>.Instance,
            ffmpegInstaller: null,
            components: manager);

        Assert.True(gateway.CanInstallFfmpeg);
        var result = await gateway.InstallFfmpegAsync(null);
        Assert.True(result.Success, result.Message);
        Assert.True(installed);
    }

    private static byte[] MakeZip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in entries)
                using (var s = zip.CreateEntry(name).Open()) s.Write(data);
        return ms.ToArray();
    }

    private static byte[] MakeTarGz(string name, byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
        return ms.ToArray();
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; posts to the thread pool and would race the asserts).</summary>
    private sealed class SyncProgress : IProgress<double>
    {
        private readonly Action<double> _report;
        public SyncProgress(Action<double> report) => _report = report;
        public void Report(double value) => _report(value);
    }
}
