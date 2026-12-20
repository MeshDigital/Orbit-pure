using System;
using System.Collections.Generic;
using System.Reactive.Threading.Tasks;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// #216 — the "Scan library integrity" flow must never delete files without an explicit
/// confirmation. These tests prove the scan surfaces fatal issues and only calls remediation
/// after the user accepts the confirmation.
/// </summary>
[Collection(NonParallelCollection.Name)]
public class AnalysisPageIntegrityScanConfirmationTests : IDisposable
{
    private readonly EventBusService _bus = new();
    private readonly Mock<ILibraryCorruptionScanService> _scan;
    private readonly Mock<ICorruptFileRemediationService> _remediation;
    private readonly Mock<IDialogService> _dialog;
    private readonly AnalysisPageViewModel _vm;
    private readonly List<ToastRequestedEvent> _toasts = new();

    public AnalysisPageIntegrityScanConfirmationTests()
    {
        _scan = new Mock<ILibraryCorruptionScanService>();
        _remediation = new Mock<ICorruptFileRemediationService>();
        _dialog = new Mock<IDialogService>();

        var projectionService = new LifecycleProjectionService(new Mock<ILibraryService>().Object);
        _vm = new AnalysisPageViewModel(
            _bus,
            lifecycleProjectionService: projectionService,
            corruptionScanService: _scan.Object,
            remediationService: _remediation.Object,
            dialogService: _dialog.Object);

        _bus.GetEvent<ToastRequestedEvent>().Subscribe(_toasts.Add);
    }

    public void Dispose()
    {
        _bus.Dispose();
        _vm.Dispose();
    }

    private static LibraryCorruptionScanResult ScanResultWith(params CorruptFileScanEntry[] issues) =>
        new(
            Total: issues.Length,
            Clean: 0,
            Warned: 0,
            Fatal: issues.Length,
            Missing: issues.Count(i => i.IsMissing),
            Issues: issues,
            CompletedAt: DateTime.UtcNow);

    private static CorruptFileScanEntry FatalIssue(string path = @"C:\music\bad.flac") =>
        new("h1", path, "Artist", "Title", CorruptionStatus.Fatal, "FFmpeg: decode failure");

    private void SetupScan(CorruptFileScanEntry[] issues)
    {
        _scan.Setup(s => s.ScanLibraryAsync(
                It.IsAny<IProgress<(int, int, string)>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ScanResultWith(issues));
    }

    [Fact]
    public async Task Scan_DeclinedConfirmation_DoesNotRemediate_AndKeepsResultsVisible()
    {
        _dialog.Setup(d => d.ConfirmListAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(false);
        SetupScan(new[] { FatalIssue() });

        await _vm.ScanLibraryIntegrityCommand.Execute().ToTask();

        _remediation.Verify(r => r.RemediateAsync(
            It.IsAny<IReadOnlyList<CorruptFileScanEntry>>(),
            It.IsAny<IProgress<(int, int, string)>>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // Results stay visible in the integrity panel for manual review.
        Assert.Single(_vm.ScanIssues);
        Assert.Contains(_toasts, t => t.Title == "Files kept");
    }

    [Fact]
    public async Task Scan_AcceptedConfirmation_RemediatesExactlyOnce()
    {
        _dialog.Setup(d => d.ConfirmListAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(true);
        SetupScan(new[] { FatalIssue() });

        _remediation.Setup(r => r.RemediateAsync(
                It.IsAny<IReadOnlyList<CorruptFileScanEntry>>(),
                It.IsAny<IProgress<(int, int, string)>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemediationResult(1, 1, 1, 1, 1, Array.Empty<string>()));

        await _vm.ScanLibraryIntegrityCommand.Execute().ToTask();

        _remediation.Verify(r => r.RemediateAsync(
            It.IsAny<IReadOnlyList<CorruptFileScanEntry>>(),
            It.IsAny<IProgress<(int, int, string)>>(),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains(_toasts, t => t.Title == "Integrity remediation" && t.Type == SLSKDONET.Views.NotificationType.Success);
    }

    [Fact]
    public async Task Scan_NoDialogService_FailsSafe_AndNeverDeletes()
    {
        // A VM without a dialog service (headless/tests) cannot get a confirmation, so it must not delete.
        var projectionService = new LifecycleProjectionService(new Mock<ILibraryService>().Object);
        var vm = new AnalysisPageViewModel(
            _bus,
            lifecycleProjectionService: projectionService,
            corruptionScanService: _scan.Object,
            remediationService: _remediation.Object,
            dialogService: null);
        SetupScan(new[] { FatalIssue() });

        await vm.ScanLibraryIntegrityCommand.Execute().ToTask();

        _remediation.Verify(r => r.RemediateAsync(
            It.IsAny<IReadOnlyList<CorruptFileScanEntry>>(),
            It.IsAny<IProgress<(int, int, string)>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.Single(vm.ScanIssues);
        vm.Dispose();
    }

    [Fact]
    public async Task FixButtons_AskFirst_AndNeverIncludePlayableFiles()
    {
        // The buttons used to delete straight away, and counted files with a small glitch as corrupt.
        var corrupt = FatalIssue();
        var glitch = new CorruptFileScanEntry("h2", @"C:\music\ok.flac", "Artist", "Plays", CorruptionStatus.Warning, "FFmpeg: one bad frame");
        var asked = new List<IReadOnlyList<string>>();
        var answer = false;
        _dialog.Setup(d => d.ConfirmListAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string _, string _, IReadOnlyList<string> items, string _, string _) => { asked.Add(items); return answer; });
        var remediated = new List<CorruptFileScanEntry>();
        _remediation.Setup(r => r.RemediateAsync(
                It.IsAny<IReadOnlyList<CorruptFileScanEntry>>(), It.IsAny<IProgress<(int, int, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<CorruptFileScanEntry> e, IProgress<(int, int, string)> _, CancellationToken _) =>
            {
                remediated.AddRange(e);
                return new RemediationResult(e.Count, e.Count, 0, 0, 0, Array.Empty<string>(), e.Count);
            });
        SetupScan(new[] { corrupt, glitch });
        await _vm.ScanLibraryIntegrityCommand.Execute().ToTask();
        Assert.Equal((1, 1), (_vm.CorruptIssueCount, _vm.GlitchIssueCount));
        asked.Clear();

        await _vm.FixCorruptCommand.Execute().ToTask();
        await _vm.FixCorruptCommand.Execute().ToTask();
        Assert.Equal(2, asked.Count);
        Assert.All(asked, items => Assert.Single(items));
        Assert.Empty(remediated); // declined

        answer = true;
        await _vm.FixCorruptCommand.Execute().ToTask();
        Assert.Equal(new[] { corrupt }, remediated);
        Assert.Equal(new[] { glitch }, _vm.ScanIssues);

        await _vm.RedownloadIssueCommand.Execute(glitch).ToTask(); // one by one is fine
        Assert.Equal(new[] { corrupt, glitch }, remediated);
    }

    [Fact]
    public async Task Keep_takes_a_glitch_off_the_list_but_never_a_damaged_file()
    {
        var corrupt = FatalIssue();
        var glitch = new CorruptFileScanEntry("h2", @"C:\music\ok.flac", "Artist", "Plays", CorruptionStatus.Warning, "FFmpeg: one bad frame");
        SetupScan(new[] { corrupt, glitch });
        await _vm.ScanLibraryIntegrityCommand.Execute().ToTask();
        Assert.Equal(1, _vm.GlitchIssueCount);
        Assert.True(_vm.ShowGlitchToDo);

        await _vm.KeepIssueCommand.Execute(corrupt).ToTask();
        await _vm.KeepIssueCommand.Execute(glitch).ToTask();

        _scan.Verify(s => s.KeepAsync("h2", It.IsAny<CancellationToken>()), Times.Once);
        _scan.Verify(s => s.KeepAsync(corrupt.Hash, It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(new[] { corrupt }, _vm.ScanIssues);
        Assert.False(_vm.ShowGlitchToDo);
    }

    [Fact]
    public async Task Replace_all_glitches_asks_first_and_takes_only_the_glitches()
    {
        var corrupt = FatalIssue();
        var glitch = new CorruptFileScanEntry("h2", @"C:\music\ok.flac", "Artist", "Plays", CorruptionStatus.Warning, "FFmpeg: one bad frame");
        string? message = null;
        var asked = new List<IReadOnlyList<string>>();
        var answer = false;
        _dialog.Setup(d => d.ConfirmListAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string _, string m, IReadOnlyList<string> items, string _, string _) => { message = m; asked.Add(items); return answer; });
        var remediated = new List<CorruptFileScanEntry>();
        _remediation.Setup(r => r.RemediateAsync(
                It.IsAny<IReadOnlyList<CorruptFileScanEntry>>(), It.IsAny<IProgress<(int, int, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<CorruptFileScanEntry> e, IProgress<(int, int, string)> _, CancellationToken _) =>
            {
                remediated.AddRange(e);
                return new RemediationResult(e.Count, e.Count, 0, 0, 0, Array.Empty<string>(), e.Count);
            });
        SetupScan(new[] { corrupt, glitch });
        await _vm.ScanLibraryIntegrityCommand.Execute().ToTask();
        asked.Clear();

        await _vm.FixGlitchesCommand.Execute().ToTask();
        Assert.Single(Assert.Single(asked));
        Assert.Contains("1 file with glitches", message);
        Assert.Empty(remediated); // declined

        answer = true;
        await _vm.FixGlitchesCommand.Execute().ToTask();
        Assert.Equal(new[] { glitch }, remediated);
    }

    [Fact]
    public async Task Keep_that_fails_leaves_the_file_listed_and_says_so()
    {
        var glitch = new CorruptFileScanEntry("h2", @"C:\music\ok.flac", "Artist", "Plays", CorruptionStatus.Warning, "FFmpeg: one bad frame");
        SetupScan(new[] { glitch });
        await _vm.ScanLibraryIntegrityCommand.Execute().ToTask();
        _scan.Setup(s => s.KeepAsync("h2", It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("database is locked"));

        await _vm.KeepIssueCommand.Execute(glitch).ToTask();

        Assert.Equal(new[] { glitch }, _vm.ScanIssues);
        Assert.Contains("database is locked", _vm.RemediationStatusText);
    }

    [Fact]
    public async Task Play_sends_a_glitch_to_the_player_but_not_a_damaged_file()
    {
        var corrupt = FatalIssue();
        var glitch = new CorruptFileScanEntry("h2", @"C:\music\ok.flac", "Artist", "Plays", CorruptionStatus.Warning, "FFmpeg: one bad frame");
        var played = new List<PlayTrackRequestEvent>();
        using var sub = _bus.GetEvent<PlayTrackRequestEvent>().Subscribe(played.Add);

        await _vm.PlayIssueCommand.Execute(corrupt).ToTask();
        await _vm.PlayIssueCommand.Execute(glitch).ToTask();

        var request = Assert.Single(played);
        Assert.Equal(@"C:\music\ok.flac", request.Track.Model.ResolvedFilePath);
        Assert.Equal("h2", request.Track.Model.TrackUniqueHash);
    }
}
