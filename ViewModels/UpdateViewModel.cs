using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Reactive;
using System.Threading.Tasks;
using ReactiveUI;
using SLSKDONET.Services.Update;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Auto-update surface: channel selection (Stable/Beta/Any), check-for-updates, and a one-click
/// download-and-run of the newest installer.
/// </summary>
public sealed class UpdateViewModel : ReactiveObject
{
    private readonly GitHubUpdateService _updater;
    private readonly IHttpClientFactory _httpClientFactory;

    public IReadOnlyList<UpdateChannel> ChannelOptions { get; } = new[]
    {
        UpdateChannel.Stable, UpdateChannel.Beta, UpdateChannel.Any,
    };

    private UpdateChannel _selectedChannel = UpdateChannel.Stable;
    public UpdateChannel SelectedChannel
    {
        get => _selectedChannel;
        set => this.RaiseAndSetIfChanged(ref _selectedChannel, value);
    }

    private string _statusText = "Not checked yet";
    public string StatusText { get => _statusText; private set => this.RaiseAndSetIfChanged(ref _statusText, value); }

    private GitHubRelease? _latestUpdate;
    public GitHubRelease? LatestUpdate
    {
        get => _latestUpdate;
        private set
        {
            this.RaiseAndSetIfChanged(ref _latestUpdate, value);
            this.RaisePropertyChanged(nameof(UpdateAvailable));
        }
    }

    public bool UpdateAvailable => LatestUpdate is not null;

    public ReactiveCommand<Unit, Unit> CheckForUpdatesCommand { get; }
    public ReactiveCommand<Unit, Unit> DownloadUpdateCommand { get; }

    public UpdateViewModel(GitHubUpdateService updater, IHttpClientFactory httpClientFactory)
    {
        _updater = updater;
        _httpClientFactory = httpClientFactory;
        CheckForUpdatesCommand = ReactiveCommand.CreateFromTask(CheckForUpdatesAsync);
        DownloadUpdateCommand = ReactiveCommand.CreateFromTask(DownloadUpdateAsync);
    }

    private async Task CheckForUpdatesAsync()
    {
        StatusText = "Checking…";
        try
        {
            LatestUpdate = await _updater.CheckForUpdatesAsync(SelectedChannel).ConfigureAwait(true);
            StatusText = LatestUpdate is null
                ? "You're on the latest version."
                : $"Update available: {LatestUpdate.TagName}";
        }
        catch (Exception ex)
        {
            StatusText = "Check failed: " + ex.Message;
        }
    }

    private async Task DownloadUpdateAsync()
    {
        if (LatestUpdate is null)
            return;

        try
        {
            // No installer for this computer, or none that can be checked: the release page instead.
            if (LatestUpdate.Installer is not { } installer || !UpdateDownloader.CanVerify(installer))
            {
                StatusText = "Opened the release page to download from.";
                Open(LatestUpdate.HtmlUrl);
                return;
            }

            StatusText = "Downloading update…";
            using var http = _httpClientFactory.CreateClient();
            var installerPath = await UpdateDownloader.DownloadVerifiedAsync(http, installer).ConfigureAwait(true);

            StatusText = $"Checked. Starting {installer.Name}…";
            Open(installerPath);
        }
        catch (Exception ex)
        {
            StatusText = "Update not started: " + ex.Message;
        }
    }

    /// <summary>Starts a file or opens a page. Replaced in tests.</summary>
    internal Action<string> Open { get; set; } = target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
