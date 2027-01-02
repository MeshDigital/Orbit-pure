using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Services.Diagnostics;
using SLSKDONET.ViewModels.Diagnostics;
using Xunit;

namespace SLSKDONET.Tests.Services.Diagnostics;

public sealed class FeedbackReportServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 25, 14, 30, 0);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"orbit-feedback-{Guid.NewGuid():N}");
    private readonly string _logs;
    private readonly string _out;

    public FeedbackReportServiceTests()
    {
        _logs = Directory.CreateDirectory(Path.Combine(_root, "logs")).FullName;
        _out = Path.Combine(_root, "feedback");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* intentional: temp cleanup is best-effort */ }
    }

    private FeedbackReportService CreateService() => new(NullLogger<FeedbackReportService>.Instance, new AppConfig())
    {
        LogDirectory = _logs,
        OutputDirectory = _out,
        Now = () => Now,
    };

    private static string Line(DateTime at, string message) => $"[{at:yyyy-MM-dd HH:mm:ss.fff} INF] Test: {message}";

    [Fact]
    public void ReadRecentLines_KeepsOnlyTheWindow_WithContinuationLines()
    {
        var path = Path.Combine(_logs, "run_20261025_140000_000.txt");
        File.WriteAllLines(path, new[]
        {
            Line(Now.AddMinutes(-30), "too old"),
            "   at Old.StackFrame()",
            Line(Now.AddMinutes(-5), "recent error"),
            "   at Recent.StackFrame()",
            Line(Now.AddMinutes(-1), "latest"),
        });

        var lines = FeedbackReportService.ReadRecentLines(path, Now - FeedbackReportService.LogWindow);

        Assert.Equal(3, lines.Count);
        Assert.Contains("recent error", lines[0]);
        Assert.Equal("   at Recent.StackFrame()", lines[1]);
        Assert.Contains("latest", lines[2]);
    }

    [Theory]
    [InlineData("Login with password=hunter2 ok", "hunter2")]
    [InlineData("GET http://127.0.0.1:5000/callback?code=AQDsecret123&state=x", "AQDsecret123")]
    [InlineData("Header Authorization: Bearer abc.def-ghi", "abc.def-ghi")]
    [InlineData("{\"refresh_token\":\"tok-999\"}", "tok-999")]
    public void Redact_RemovesSecrets(string line, string secret)
    {
        var redacted = FeedbackReportService.Redact(line);

        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("***", redacted);
    }

    [Fact]
    public void Redact_KeepsUsefulDiagnostics_AndHidesUserFolder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var redacted = FeedbackReportService.Redact($"Spotify returned status code: 403 for {profile}\\Music\\a.flac");

        Assert.Contains("status code: 403", redacted);
        Assert.Contains("%USERPROFILE%\\Music\\a.flac", redacted);
        Assert.DoesNotContain(profile, redacted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateReport_ZipsLogScreenshotNoteAndSystemInfo_WhileLogIsOpenForWriting()
    {
        var previousRun = Path.Combine(_logs, "run_20261025_140500_000.txt");
        File.WriteAllLines(previousRun, new[] { Line(Now.AddMinutes(-10), "crashed here password=secret1") });

        // Serilog holds the current run's file open for writing.
        var currentRun = Path.Combine(_logs, "run_20261025_142000_000.txt");
        await using (var writer = new FileStream(currentRun, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            var bytes = Encoding.UTF8.GetBytes(Line(Now.AddMinutes(-2), "Spotify refused access") + Environment.NewLine);
            writer.Write(bytes);
            writer.Flush();

            var report = await CreateService().CreateReportAsync(new FeedbackReportRequest("Import kept failing", new byte[] { 1, 2, 3 }));

            Assert.True(File.Exists(report.ZipPath));
            Assert.True(report.IncludesScreenshot);
            using var zip = ZipFile.OpenRead(report.ZipPath);
            var names = zip.Entries.Select(e => e.FullName).ToHashSet();
            Assert.Equal(new HashSet<string> { "system.txt", "log-last-15-min.txt", "errors.txt", "note.txt", "screenshot.png" }, names);

            var log = Read(zip, "log-last-15-min.txt");
            Assert.Contains("crashed here", log);
            Assert.Contains("Spotify refused access", log);
            Assert.DoesNotContain("secret1", log);
            Assert.Equal("Import kept failing", Read(zip, "note.txt"));
            Assert.Contains("Spotify Client ID", Read(zip, "system.txt"));
        }
    }

    [Fact]
    public async Task CreateReport_LeavesOutPeerNamesAndTheirFilePaths()
    {
        // Plan S13: the zip gets counts and reasons, not peers' names or file paths. The structured run log
        // next to the text log says which logged values were peer names and shared files.
        const string remote = @"@@kx3d\Music\DNB\Artist - Title.flac";
        File.WriteAllLines(Path.Combine(_logs, "run_20261025_142000_000.txt"), new[]
        {
            Line(Now.AddMinutes(-3), $"Requesting chosen file directly from dnb_hoarder99 for Title"),
            Line(Now.AddMinutes(-2), $"Left the queue of dnb_hoarder99 for {remote}: 12 peers answered, but only with other formats (31 files)."),
            Line(Now.AddMinutes(-1), @"Moved C:\Music\Library\Artist - Title.flac into the library"),
        });
        File.WriteAllLines(Path.Combine(_logs, "run_20261025_142000_000.json"), new[]
        {
            "{\"@t\":\"2026-10-25T14:27:00Z\",\"@mt\":\"Requesting chosen file directly from {User} for {Title}\",\"User\":\"dnb_hoarder99\",\"Title\":\"Title\"}",
            "{\"@t\":\"2026-10-25T14:28:00Z\",\"@mt\":\"Left the queue of {Peer} for {Filename}\",\"Peer\":\"dnb_hoarder99\",\"Filename\":\"" + remote.Replace(@"\", @"\\") + "\"}",
            "{\"@t\":\"2026-10-25T14:29:00Z\",\"@mt\":\"Moved {Path} into the library\",\"Path\":\"C:\\\\Music\\\\Library\\\\Artist - Title.flac\"}",
            "{\"@t\":\"2026-10-25T14:29:30Z\",\"@mt\":\"cut off while writi",
        });

        var report = await CreateService().CreateReportAsync(new FeedbackReportRequest(null, null));

        using var zip = ZipFile.OpenRead(report.ZipPath);
        var log = Read(zip, "log-last-15-min.txt");
        Assert.DoesNotContain("dnb_hoarder99", log);
        Assert.DoesNotContain("kx3d", log);
        Assert.Contains("Requesting chosen file directly from <peer> for Title", log);
        Assert.Contains("Left the queue of <peer> for <peer file>: 12 peers answered", log);
        Assert.Contains(@"C:\Music\Library\Artist - Title.flac", log); // the user's own library stays readable
    }

    [Fact]
    public async Task CreateReport_WithoutScreenshotOrNote_LeavesThemOut()
    {
        var report = await CreateService().CreateReportAsync(new FeedbackReportRequest("  ", null));

        Assert.False(report.IncludesScreenshot);
        using var zip = ZipFile.OpenRead(report.ZipPath);
        Assert.Equal(new[] { "errors.txt", "log-last-15-min.txt", "system.txt" }, zip.Entries.Select(e => e.FullName).OrderBy(n => n));
    }

    [Fact]
    public async Task CreateReport_HasEarlierErrors_AndTheLogAroundThisSessions()
    {
        var atNight = Now.AddHours(-14);
        static string Error(DateTime at, string message) => $"[{at:yyyy-MM-dd HH:mm:ss.fff} ERR] Test: {message}";
        File.WriteAllLines(Path.Combine(_logs, "run_20261010_100000_000.txt"), new[] { Error(Now.AddDays(-15), "weeks ago") });
        File.WriteAllLines(Path.Combine(_logs, "run_20261024_220000_000.txt"), new[]
        {
            Line(atNight.AddMinutes(-20), "long before"),
            Line(atNight.AddMinutes(-1), "woke up"),
            Error(atNight, "Failed to connect to 185.98.169.23:43056 for djme"),
            "   at The.Place()",
            Line(atNight.AddMinutes(5), "after"),
            Error(Now.AddHours(-3), "same"), Error(Now.AddHours(-2), "same"),
            Line(Now.AddMinutes(-1), "just now"),
        });
        var service = new FeedbackReportService(NullLogger<FeedbackReportService>.Instance, new AppConfig { Username = "DJme" }) { LogDirectory = _logs, OutputDirectory = _out, Now = () => Now };

        var report = await service.CreateReportAsync(new FeedbackReportRequest(null, null, new[] { atNight }));

        using var zip = ZipFile.OpenRead(report.ZipPath);
        var errors = Read(zip, "errors.txt");
        Assert.Contains("Failed to connect to <address> for <me>", errors.Replace(":43056", ""));
        Assert.Contains("at The.Place()", errors);
        Assert.Contains("2 times since", errors);
        Assert.DoesNotContain("weeks ago", errors);
        Assert.DoesNotContain("woke up", errors);
        Assert.True(errors.IndexOf("same", StringComparison.Ordinal) < errors.IndexOf("Failed", StringComparison.Ordinal)); // newest first
        var log = Read(zip, "log-last-15-min.txt");
        Assert.Contains("woke up", log);
        Assert.Contains("just now", log);
        Assert.Contains("(...)", log);
        Assert.DoesNotContain("long before", log);
        Assert.DoesNotContain("185.98", log);
    }

    [Theory]
    [InlineData("Listening on 127.0.0.1:5000", "Listening on 127.0.0.1:5000")]
    [InlineData("Starting v0.7.0.1", "Starting v0.7.0.1")]
    [InlineData("Version: 11.3.0.0", "Version: 11.3.0.0")]
    [InlineData("from 80.170.189.31, again", "from <address>, again")]
    public void Redact_HidesAddresses_NotVersions(string line, string expected) => Assert.Equal(expected, FeedbackReportService.Redact(line));

    [Fact]
    public async Task Dialog_GitHub_OpensAFilledInIssue_AndSaysItIsPublic()
    {
        var opened = new List<string>();
        var errors = new ErrorLog();
        errors.Add(new InvalidOperationException("x"), "s", out _);
        var vm = new FeedbackDialogViewModel(CreateService(), NullLogger.Instance, screenshotPng: null, errors)
        {
            Note = "Import fails\nEvery time", CopyFileToClipboard = _ => Task.FromResult(true), OpenUri = uri => { opened.Add(uri); return true; },
        };
        Assert.Equal((true, 0), (vm.HasErrors, errors.Unseen));
        Assert.StartsWith("1 error since", vm.ErrorsText);
        await vm.CreateReportAsync();
        await vm.ShareViaGitHubAsync();
        Assert.StartsWith("https://github.com/MeshDigital/ORBIT/issues/new?title=Import%20fails&body=", Assert.Single(opened));
        Assert.Contains("Everyone can see", vm.StatusText);
    }

    [Fact]
    public async Task Dialog_Email_CopiesZipAndOpensMailApp()
    {
        var opened = new List<string>();
        var vm = new FeedbackDialogViewModel(CreateService(), NullLogger.Instance, screenshotPng: null)
        {
            Note = "Spotify connect loop",
            CopyFileToClipboard = _ => Task.FromResult(true),
            OpenUri = uri => { opened.Add(uri); return true; },
            RevealInFolder = _ => throw new InvalidOperationException("should not need the folder"),
        };

        await vm.CreateReportAsync();
        Assert.True(vm.IsReportReady);

        await vm.ShareViaEmailAsync();

        var mailto = Assert.Single(opened);
        Assert.StartsWith("mailto:?subject=", mailto);
        Assert.Contains(Uri.EscapeDataString("Spotify connect loop"), mailto);
        Assert.Contains("clipboard", vm.StatusText);
        Assert.False(vm.StatusIsError);
    }

    [Fact]
    public async Task Dialog_WhatsApp_FallsBackToWebAndFolder_WhenNothingWorks()
    {
        var opened = new List<string>();
        var revealed = new List<string>();
        var vm = new FeedbackDialogViewModel(CreateService(), NullLogger.Instance, screenshotPng: null)
        {
            CopyFileToClipboard = _ => Task.FromResult(false),
            OpenUri = uri => { opened.Add(uri); return uri.StartsWith("https://", StringComparison.Ordinal); },
            RevealInFolder = revealed.Add,
        };
        await vm.CreateReportAsync();

        await vm.ShareViaWhatsAppAsync();

        Assert.Equal(2, opened.Count);
        Assert.StartsWith("whatsapp://send", opened[0]);
        Assert.StartsWith("https://web.whatsapp.com/send", opened[1]);
        // Clipboard failed, so the user is pointed at the file instead of told to paste.
        Assert.Equal(vm.Report!.ZipPath, Assert.Single(revealed));
        Assert.Contains("Drag the zip", vm.StatusText);
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }
}
