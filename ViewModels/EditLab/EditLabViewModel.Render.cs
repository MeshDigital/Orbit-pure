using System;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services.EditLab;
using SLSKDONET.Views;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels.EditLab;

/// <summary>Render: offline render of the project (or its loop region) to a new library track.</summary>
public sealed partial class EditLabViewModel
{
    private readonly EditLabRenderService? _renderService;
    private CancellationTokenSource? _renderCts;

    public bool CanRenderAtAll => _renderService != null;

    private EditRenderFormat _renderFormat = EditRenderFormat.Wav;
    public EditRenderFormat RenderFormat
    {
        get => _renderFormat;
        set
        {
            this.RaiseAndSetIfChanged(ref _renderFormat, value);
            foreach (var name in new[] { nameof(RenderAsWav), nameof(RenderAsFlac), nameof(RenderAsAiff), nameof(RenderAsMp3) }) this.RaisePropertyChanged(name);
        }
    }

    // Radio chips: only the one being checked sets the format.
    public bool RenderAsWav { get => RenderFormat == EditRenderFormat.Wav; set { if (value) RenderFormat = EditRenderFormat.Wav; } }
    public bool RenderAsFlac { get => RenderFormat == EditRenderFormat.Flac; set { if (value) RenderFormat = EditRenderFormat.Flac; } }
    public bool RenderAsAiff { get => RenderFormat == EditRenderFormat.Aiff; set { if (value) RenderFormat = EditRenderFormat.Aiff; } }
    public bool RenderAsMp3 { get => RenderFormat == EditRenderFormat.Mp3; set { if (value) RenderFormat = EditRenderFormat.Mp3; } }

    private bool _renderLoopOnly;
    public bool RenderLoopOnly { get => _renderLoopOnly; set => this.RaiseAndSetIfChanged(ref _renderLoopOnly, value); }

    private bool _renderWriteCues = true;
    public bool RenderWriteCues { get => _renderWriteCues; set => this.RaiseAndSetIfChanged(ref _renderWriteCues, value); }

    private bool _isRendering;
    public bool IsRendering
    {
        get => _isRendering;
        private set { this.RaiseAndSetIfChanged(ref _isRendering, value); this.RaisePropertyChanged(nameof(IsNotRendering)); }
    }
    public bool IsNotRendering => !IsRendering;

    private double _renderProgress;
    public double RenderProgress { get => _renderProgress; private set => this.RaiseAndSetIfChanged(ref _renderProgress, value); }

    public string RenderOutputFolder => _renderService?.OutputDirectory ?? "";

    public string RenderSummary =>
        Editor.Project.BaseSource is { } b
            ? NumFormat.Ui($"\"{EditLabRenderService.BaseTitle(Editor.Project)} ({(EditLabRenderService.BlendTitle(Editor.Project) == null ? "ORBIT Edit" : "ORBIT Blend")})\" by {(string.IsNullOrWhiteSpace(b.Artist) ? "ORBIT Edit Lab" : b.Artist)}, {Editor.Project.Bpm:0.##} BPM{(Editor.Project.Key is { } k ? ", " + k : "")}")
            : "Add a base track first.";

    public ReactiveCommand<Unit, Unit> RenderCommand { get; private set; } = null!;
    public ReactiveCommand<Unit, Unit> CancelRenderCommand { get; private set; } = null!;

    private void InitializeRender()
    {
        var canRender = this.WhenAnyValue(x => x.HasProject, x => x.IsRendering, (p, r) => p && !r && _renderService != null);
        RenderCommand = ReactiveCommand.CreateFromTask(RenderAsync, canRender);
        CancelRenderCommand = ReactiveCommand.Create(() => _renderCts?.Cancel(), this.WhenAnyValue(x => x.IsRendering));
    }

    private void RaiseRenderProperties()
    {
        this.RaisePropertyChanged(nameof(RenderSummary));
        if (RenderLoopOnly && !HasLoop) RenderLoopOnly = false;
    }

    public async Task RenderAsync()
    {
        if (_renderService == null || !HasProject || IsRendering) return;
        if (RenderLoopOnly && !HasLoop)
        {
            Status = "Set a loop region first (drag across the bar ruler), or turn off \"Loop region only\".";
            return;
        }

        StopPreview();
        var cts = _renderCts = new CancellationTokenSource();
        IsRendering = true;
        RenderProgress = 0;
        Status = "Rendering…";
        var project = EditProjectStore.Deserialize(EditProjectStore.Serialize(Editor.Project));
        try
        {
            var progress = new Progress<double>(p => RenderProgress = p);
            var request = new EditRenderRequest(project, RenderFormat, RenderLoopOnly, RenderWriteCues);
            var outcome = await Task.Run(() => _renderService.RenderToLibraryAsync(request, progress, cts.Token), cts.Token);

            await _ui(() =>
            {
                // Provenance on the project side: which tracks this edit produced.
                Editor.Project.Renders.Add(new EditRenderRecord { TrackHash = outcome.TrackHash, FilePath = outcome.FilePath, LoopRegionOnly = RenderLoopOnly });
                var extra = outcome.Warnings.Count > 0 ? " " + string.Join(" ", outcome.Warnings) : "";
                var cues = outcome.CuesWritten > 0 ? $", {outcome.CuesWritten} cues" : "";
                Status = $"Rendered \"{outcome.Title}\" ({CueForgeGrid.FormatTime(outcome.Result.DurationSeconds)}{cues}). It's in the library and queued for analysis.{extra}";
                _notifications?.Show("Edit rendered",
                    $"\"{outcome.Title}\" was added to the library and queued for analysis.{extra}",
                    outcome.Warnings.Count > 0 ? NotificationType.Warning : NotificationType.Success);
            });
            await SaveNowAsync();
        }
        catch (OperationCanceledException)
        {
            Status = "Render cancelled. No file was added.";
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Edit Lab: render failed");
            Status = $"Render failed: {ex.Message}";
            _notifications?.Show("Render failed", ex.Message, NotificationType.Error);
        }
        finally
        {
            IsRendering = false;
            cts.Dispose();
            if (ReferenceEquals(_renderCts, cts)) _renderCts = null;
        }
    }
}
