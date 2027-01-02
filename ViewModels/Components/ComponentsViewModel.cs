using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using ReactiveUI;
using SLSKDONET.Services.Components;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Components;

/// <summary>One dependency in the Components list: what it is, its size and status, and download / cancel / remove.</summary>
public sealed class ComponentRowViewModel : ReactiveObject
{
    private readonly ComponentManager _manager;
    private readonly INotificationService? _notifications;
    private readonly Action<Action> _post;
    private readonly AsyncRelayCommand _installCommand;
    private readonly RelayCommand _removeCommand;
    private readonly RelayCommand _cancelCommand;
    private readonly RelayCommand _toggleDetailsCommand;
    private CancellationTokenSource? _cts;
    private ComponentState _state;
    private double _progress;
    private string? _message;
    private bool _isDetailsExpanded;

    public ComponentRowViewModel(ComponentDefinition definition, ComponentManager manager, INotificationService? notifications, Action<Action> post)
    {
        Definition = definition;
        _manager = manager;
        _notifications = notifications;
        _post = post;
        _installCommand = new AsyncRelayCommand(InstallAsync, () => CanStartInstall);
        _removeCommand = new RelayCommand(Remove, () => _state != ComponentState.Installing && Definition.CanRemove);
        _cancelCommand = new RelayCommand(Cancel, () => _state == ComponentState.Installing);
        _toggleDetailsCommand = new RelayCommand(() => IsDetailsExpanded = !IsDetailsExpanded);
        Refresh();
    }

    public ComponentDefinition Definition { get; }
    public string Id => Definition.Id;
    public string Name => Definition.Name;
    public string Purpose => Definition.Purpose;
    public string Unlocks => Definition.Unlocks;
    public string Source => Definition.Source;
    public string? Estimate => Definition.Estimate;
    public bool HasEstimate => !string.IsNullOrEmpty(Definition.Estimate);
    public bool IsBundled => Definition.Kind == ComponentKind.Bundled;
    public bool IsRecommended => Definition.IsRecommended;
    public long DownloadBytes => Definition.DownloadBytes;
    public string Summary => string.IsNullOrWhiteSpace(Definition.Unlocks)
        ? Definition.Purpose
        : Definition.Unlocks.TrimEnd().EndsWith('.') ? Definition.Unlocks.TrimEnd() : Definition.Unlocks.TrimEnd() + ".";
    public bool HasChecksums => Definition.Downloads.Count > 0;
    public string ChecksumSummary => Definition.Downloads.Count == 0
        ? string.Empty
        : string.Join(Environment.NewLine, Definition.Downloads.Select(d => $"{d.TargetFileName}: SHA-256 {d.Sha256}"));

    public bool IsDetailsExpanded
    {
        get => _isDetailsExpanded;
        set
        {
            if (_isDetailsExpanded == value) return;
            this.RaiseAndSetIfChanged(ref _isDetailsExpanded, value);
            this.RaisePropertyChanged(nameof(DetailsLabel));
        }
    }

    public string DetailsLabel => _isDetailsExpanded ? "Hide details" : "Details";
    public ICommand ToggleDetailsCommand => _toggleDetailsCommand;

    /// <summary>"316 MB" for downloads; empty for bundled components.</summary>
    public string SizeText => Definition.CanDownload ? FormatBytes(Definition.DownloadBytes) : string.Empty;

    public ComponentState State => _state;
    public bool IsInstalling => _state == ComponentState.Installing;
    public bool IsReady => _state is ComponentState.Installed or ComponentState.Included;
    /// <summary>Not installed yet, or a bundled file that went missing and can be downloaded again.</summary>
    private bool CanStartInstall => _state == ComponentState.NotInstalled || (_state == ComponentState.Missing && Definition.CanDownload);
    public bool ShowInstall => CanStartInstall;
    public bool ShowRemove => _state == ComponentState.Installed && Definition.CanRemove;
    public bool ShowManualHint => _state is ComponentState.Unsupported or ComponentState.Missing && !string.IsNullOrEmpty(Definition.ManualHint);
    public string? ManualHint => Definition.ManualHint;

    public string StatusText => _state switch
    {
        ComponentState.Installed => "Installed",
        ComponentState.Included => "Included",
        ComponentState.Installing => $"Downloading {(int)Math.Round(_progress * 100)}%",
        ComponentState.Missing => "Missing",
        ComponentState.Unsupported => "Not available here",
        _ => "Not installed",
    };

    /// <summary>0–100 while downloading.</summary>
    public double ProgressPercent => _progress * 100;

    /// <summary>The last install/remove outcome, e.g. why a download failed.</summary>
    public string? Message { get => _message; private set { this.RaiseAndSetIfChanged(ref _message, value); this.RaisePropertyChanged(nameof(HasMessage)); } }
    public bool HasMessage => !string.IsNullOrEmpty(_message);

    public ICommand InstallCommand => _installCommand;
    public ICommand RemoveCommand => _removeCommand;
    public ICommand CancelCommand => _cancelCommand;

    public void Refresh()
    {
        _state = _manager.StateOf(Definition);
        foreach (var name in new[] { nameof(State), nameof(IsInstalling), nameof(IsReady), nameof(ShowInstall), nameof(ShowRemove), nameof(ShowManualHint), nameof(StatusText) })
            this.RaisePropertyChanged(name);
        _installCommand.RaiseCanExecuteChanged();
        _removeCommand.RaiseCanExecuteChanged();
        _cancelCommand.RaiseCanExecuteChanged();
    }

    internal void Cancel()
    {
        var cts = Volatile.Read(ref _cts);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* intentional: download finished right as Cancel was pressed */ }
    }

    internal async Task InstallAsync()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _cts, cts)?.Dispose();
        Message = null;
        _progress = 0;
        var progress = new Progress<double>(p => _post(() =>
        {
            if (Volatile.Read(ref _cts) != cts) return;
            _progress = p;
            this.RaisePropertyChanged(nameof(ProgressPercent));
            this.RaisePropertyChanged(nameof(StatusText));
        }));

        ComponentResult? result = null;
        try
        {
            var task = _manager.InstallAsync(Definition, progress, cts.Token);
            Refresh(); // Installing
            result = await task;
        }
        finally
        {
            Interlocked.CompareExchange(ref _cts, null, cts);
            cts.Dispose();
            Refresh();
        }

        if (result is null) return;
        Message = result.Success ? null : result.Message;
        _notifications?.Show(result.Success ? "Component installed" : "Download failed", result.Message,
            result.Success ? NotificationType.Success : NotificationType.Error);
    }

    private void Remove()
    {
        var result = _manager.Remove(Definition);
        Refresh();
        Message = result.Success ? null : result.Message;
        if (!result.Success) _notifications?.Show("Couldn't remove", result.Message, NotificationType.Warning);
    }

    internal static string FormatBytes(long bytes) =>
        bytes >= 1_000_000_000 ? FormattableString.Invariant($"{bytes / 1_000_000_000.0:0.##} GB")
        : bytes >= 1_000_000 ? FormattableString.Invariant($"{bytes / 1_000_000.0:0} MB")
        : FormattableString.Invariant($"{Math.Max(1, bytes / 1000)} KB");
}

/// <summary>
/// Every dependency ORBIT uses (Settings → Advanced → Components and the setup wizard's Downloads step): download what
/// you want, when you want, with checksum-verified files in ORBIT's own folder.
/// </summary>
public sealed class ComponentsViewModel : ReactiveObject, IDisposable
{
    private readonly ComponentManager _manager;
    private readonly Action<Action> _post;
    private readonly AsyncRelayCommand _downloadRecommendedCommand;

    public ComponentsViewModel(ComponentManager manager, INotificationService? notifications = null, Action<Action>? postToUi = null)
    {
        _manager = manager;
        _post = postToUi ?? (a =>
        {
            if (Avalonia.Application.Current == null) a();
            else Avalonia.Threading.Dispatcher.UIThread.Post(a);
        });
        Rows = new ObservableCollection<ComponentRowViewModel>(manager.Components.Select(c => new ComponentRowViewModel(c, manager, notifications, _post)));
        Downloadable = Rows.Where(r => !r.IsBundled).ToList();
        Recommended = Downloadable.Where(r => r.IsRecommended).ToList();
        Optional = Downloadable.Where(r => !r.IsRecommended).ToList();
        Included = Rows.Where(r => r.IsBundled).ToList();
        _downloadRecommendedCommand = new AsyncRelayCommand(DownloadRecommendedAsync, () => HasRecommendedPending);
        _manager.Changed += OnChanged;
    }

    public ObservableCollection<ComponentRowViewModel> Rows { get; }
    public System.Collections.Generic.IReadOnlyList<ComponentRowViewModel> Downloadable { get; }
    public System.Collections.Generic.IReadOnlyList<ComponentRowViewModel> Recommended { get; }
    public System.Collections.Generic.IReadOnlyList<ComponentRowViewModel> Optional { get; }
    public System.Collections.Generic.IReadOnlyList<ComponentRowViewModel> Included { get; }
    public bool HasRecommended => Recommended.Count > 0;
    public bool HasOptional => Optional.Count > 0;
    public bool HasIncluded => Included.Count > 0;
    public bool HasRecommendedPending => Recommended.Any(r => r.ShowInstall);
    public long RecommendedPendingBytes => Recommended.Where(r => r.ShowInstall).Sum(r => r.DownloadBytes);
    public string DownloadRecommendedLabel => RecommendedPendingBytes > 0
        ? $"Download recommended ({ComponentRowViewModel.FormatBytes(RecommendedPendingBytes)})"
        : "Download recommended";
    public ICommand DownloadRecommendedCommand => _downloadRecommendedCommand;

    /// <summary>"3 of 7 ready" for headers and the wizard summary.</summary>
    public string Summary => $"{Rows.Count(r => r.IsReady)} of {Rows.Count} ready";

    /// <summary>Re-checks every row (e.g. after FFmpeg was found on PATH).</summary>
    public void RefreshAll()
    {
        foreach (var row in Rows) row.Refresh();
        RaiseCollectionSummariesChanged();
    }

    internal async Task DownloadRecommendedAsync()
    {
        var pending = Recommended.Where(r => r.ShowInstall).ToList();
        if (pending.Count == 0) return;

        // Run each component independently so cancelling or failing one does not stop the others.
        try
        {
            await Task.WhenAll(pending.Select(r => r.InstallAsync()));
        }
        finally
        {
            RaiseCollectionSummariesChanged();
        }
    }

    private void OnChanged(string id) => _post(() =>
    {
        Rows.FirstOrDefault(r => r.Id == id)?.Refresh();
        RaiseCollectionSummariesChanged();
    });

    private void RaiseCollectionSummariesChanged()
    {
        this.RaisePropertyChanged(nameof(Summary));
        this.RaisePropertyChanged(nameof(HasRecommendedPending));
        this.RaisePropertyChanged(nameof(RecommendedPendingBytes));
        this.RaisePropertyChanged(nameof(DownloadRecommendedLabel));
        _downloadRecommendedCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        _manager.Changed -= OnChanged;
        foreach (var row in Rows) row.Cancel();
    }
}
