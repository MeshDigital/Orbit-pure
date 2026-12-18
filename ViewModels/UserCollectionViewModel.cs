using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels;

public class UserCollectionViewModel : ReactiveObject
{
    private static IReadOnlySet<string> MusicExtensions => SLSKDONET.Services.Audio.AudioFormats.AllTokens; // bare tokens ("aiff"), Soulseek shares

    private readonly List<Track> _allShares = new();

    private readonly ILogger<UserCollectionViewModel> _logger;
    private readonly ISoulseekAdapter _soulseek;
    private readonly DownloadManager _downloadManager;
    private readonly DatabaseService? _databaseService;

    // Provenance: normalized full remote paths (and raw history rows) of tracks already downloaded
    // from the currently-open peer, hydrated once per LoadUserAsync. Path-aware — matched against
    // the share tree's full virtual path, never the bare filename (which would collide across albums).
    private readonly HashSet<string> _acquiredPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DownloadHistoryEntity> _acquiredHistory = new();

    public ObservableCollection<UserCollectionNodeViewModel> RootNodes { get; } = new();

    private string _currentUsername = string.Empty;
    public string CurrentUsername
    {
        get => _currentUsername;
        private set => this.RaiseAndSetIfChanged(ref _currentUsername, value);
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set => this.RaiseAndSetIfChanged(ref _isLoading, value);
    }

    private string _statusText = "Ready";
    public string StatusText
    {
        get => _statusText;
        private set => this.RaiseAndSetIfChanged(ref _statusText, value);
    }

    private string _filterText = string.Empty;
    public string FilterText
    {
        get => _filterText;
        set
        {
            this.RaiseAndSetIfChanged(ref _filterText, value);
            ApplyCurrentView();
            this.RaisePropertyChanged(nameof(HasActiveFilter));
            this.RaisePropertyChanged(nameof(FilterSummary));
        }
    }

    private bool _showMusicOnly;
    public bool ShowMusicOnly
    {
        get => _showMusicOnly;
        set
        {
            this.RaiseAndSetIfChanged(ref _showMusicOnly, value);
            ApplyCurrentView();
            this.RaisePropertyChanged(nameof(HasActiveFilter));
            this.RaisePropertyChanged(nameof(FilterSummary));
        }
    }

    private bool _showOnlyAcquired;
    /// <summary>Switches the browser from the peer's live share tree to a local-only "Downloaded
    /// from [user]" view, grouped by origin remote folder — usable when the peer is offline or
    /// before their (possibly huge) share tree has been requested.</summary>
    public bool ShowOnlyAcquired
    {
        get => _showOnlyAcquired;
        set
        {
            this.RaiseAndSetIfChanged(ref _showOnlyAcquired, value);
            ApplyCurrentView();
            this.RaisePropertyChanged(nameof(HasActiveFilter));
            this.RaisePropertyChanged(nameof(FilterSummary));
        }
    }

    private string _selectedSortOption = "Name";
    public string SelectedSortOption
    {
        get => _selectedSortOption;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "Name" : value;
            this.RaiseAndSetIfChanged(ref _selectedSortOption, normalized);
            ApplyCurrentView();
            this.RaisePropertyChanged(nameof(HasActiveFilter));
            this.RaisePropertyChanged(nameof(FilterSummary));
        }
    }

    public IReadOnlyList<string> SortOptions { get; } = new[] { "Name", "Format", "Bitrate" };

    private UserCollectionNodeViewModel? _selectedNode;
    public UserCollectionNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedNode, value);
            this.RaisePropertyChanged(nameof(SelectedNodeTitle));
            this.RaisePropertyChanged(nameof(SelectedNodeSubtitle));
            this.RaisePropertyChanged(nameof(SelectedNodeWarning));
            this.RaisePropertyChanged(nameof(HasSelectedNodeWarning));
        }
    }

    public string SelectedNodeTitle => SelectedNode?.DisplayName ?? "No selection";
    public string SelectedNodeSubtitle => SelectedNode?.SecondaryText ?? "Select a folder or track to queue it.";
    public string SelectedNodeWarning => SelectedNode?.WarningText ?? string.Empty;
    public bool HasSelectedNodeWarning => SelectedNode?.HasWarning == true;
    public bool HasVisibleNodes => RootNodes.Count > 0;
    public bool HasActiveFilter => ShowOnlyAcquired || ShowMusicOnly || !string.IsNullOrWhiteSpace(FilterText) || !string.Equals(SelectedSortOption, "Name", StringComparison.OrdinalIgnoreCase);
    public string FilterSummary
    {
        get
        {
            var parts = new List<string>();
            if (ShowOnlyAcquired) parts.Add("downloaded only");
            if (ShowMusicOnly) parts.Add("music only");
            if (!string.IsNullOrWhiteSpace(FilterText)) parts.Add($"filter: {FilterText.Trim()}");
            if (!string.Equals(SelectedSortOption, "Name", StringComparison.OrdinalIgnoreCase)) parts.Add($"sort: {SelectedSortOption.ToLowerInvariant()}");
            return parts.Count == 0 ? "Showing all visible shares" : string.Join(" • ", parts);
        }
    }

    public int TotalFiles => RootNodes.SelectMany(n => n.EnumerateAllFiles()).Count();
    public int MusicFileCount => RootNodes.SelectMany(n => n.EnumerateFiles()).Count(f => f.IsMusicFile);
    public int SuspiciousLosslessCount => RootNodes.SelectMany(n => n.EnumerateAllFiles()).Count(f => f.IsSuspiciousLossless);
    public bool HasSuspiciousLossless => SuspiciousLosslessCount > 0;

    public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> QueueSelectedCommand { get; }
    public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> QueueAllCommand { get; }
    public ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> QueueMissingCommand { get; }

    public UserCollectionViewModel(
        ILogger<UserCollectionViewModel> logger,
        ISoulseekAdapter soulseek,
        DownloadManager downloadManager,
        DatabaseService? databaseService = null)
    {
        _logger = logger;
        _soulseek = soulseek;
        _downloadManager = downloadManager;
        _databaseService = databaseService;

        var canQueueSelected = this.WhenAnyValue(x => x.SelectedNode)
            .Select(node => node?.QueueableFileCount > 0);

        var canQueueAny = this.WhenAnyValue(x => x.MusicFileCount)
            .Select(count => count > 0);

        var canQueueMissing = this.WhenAnyValue(x => x.SelectedNode)
            .Select(node => node?.EnumerateFiles().Any(f => f.IsMusicFile && !f.IsAcquired) == true);

        QueueSelectedCommand = ReactiveCommand.CreateFromTask(QueueSelectedAsync, canQueueSelected);
        QueueAllCommand = ReactiveCommand.CreateFromTask(QueueAllAsync, canQueueAny);
        QueueMissingCommand = ReactiveCommand.CreateFromTask(QueueMissingAsync, canQueueMissing);
    }

    public async Task LoadUserAsync(string username)
    {
        CurrentUsername = username;
        SelectedNode = null;
        _allShares.Clear();
        _acquiredPaths.Clear();
        _acquiredHistory.Clear();
        RootNodes.Clear();
        NotifyTreeChanged();

        if (string.IsNullOrWhiteSpace(username))
        {
            StatusText = "Missing username.";
            return;
        }

        IsLoading = true;
        StatusText = $"Loading {username}'s collection...";

        try
        {
            // Local-only provenance first (works even when the peer is offline): the tracks you've
            // already downloaded from this username, keyed by their full remote path for path-aware
            // "already acquired" matching against the share tree below.
            if (_databaseService != null)
            {
                var history = await _databaseService.GetDownloadHistoryForUserAsync(username).ConfigureAwait(true);
                foreach (var entry in history.Where(h => h.FinalState == "Completed" && !string.IsNullOrWhiteSpace(h.DownloadedFilename)))
                {
                    _acquiredHistory.Add(entry);
                    _acquiredPaths.Add(NormalizeRemotePath(entry.DownloadedFilename));
                }
            }

            var shares = (await _soulseek.GetUserSharesAsync(username)).ToList();
            _allShares.AddRange(shares);

            if (!shares.Any())
            {
                StatusText = $"No visible shares for {username}.";
                return;
            }

            ApplyCurrentView();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load user collection for {Username}", username);
            StatusText = $"Failed to load {username}'s collection: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyCurrentView()
    {
        RootNodes.Clear();

        if (ShowOnlyAcquired)
        {
            BuildAcquiredTree();
            SortNodes(RootNodes, SelectedSortOption);
            NotifyTreeChanged();
            StatusText = _acquiredHistory.Count == 0
                ? $"Nothing downloaded from {CurrentUsername} yet."
                : $"Showing {SLSKDONET.Utils.CountFormat.Of(_acquiredHistory.Count, "track")} downloaded from {CurrentUsername}, grouped by origin folder.";
            return;
        }

        IEnumerable<Track> filteredShares = _allShares;

        if (ShowMusicOnly)
        {
            filteredShares = filteredShares.Where(IsMusicExtension);
        }

        if (!string.IsNullOrWhiteSpace(FilterText))
        {
            var filter = FilterText.Trim();
            filteredShares = filteredShares.Where(track => MatchesFilter(track, filter));
        }

        var materializedShares = filteredShares.ToList();
        if (materializedShares.Count > 0)
        {
            BuildTree(materializedShares);
            SortNodes(RootNodes, SelectedSortOption);
            ComputeFolderAcquisitionStates(RootNodes);
        }

        NotifyTreeChanged();

        if (_allShares.Count == 0)
        {
            StatusText = string.IsNullOrWhiteSpace(CurrentUsername)
                ? "Ready"
                : $"No visible shares for {CurrentUsername}.";
            return;
        }

        if (materializedShares.Count == 0)
        {
            StatusText = "No items match the current browser filters.";
            return;
        }

        StatusText = $"Showing {SLSKDONET.Utils.CountFormat.Of(TotalFiles, "visible file", "visible files")}, {SLSKDONET.Utils.CountFormat.Of(MusicFileCount, "music file", "music files")}, {SLSKDONET.Utils.CountFormat.N(SuspiciousLosslessCount)} suspicious lossless.";
    }

    private static bool MatchesFilter(Track track, string filter)
    {
        return (track.Filename?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            || (track.Artist?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            || (track.Title?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            || (track.Album?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            || (track.Username?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true);
    }

    private void BuildTree(IEnumerable<Track> shares)
    {
        foreach (var share in shares)
        {
            var segments = (share.Filename ?? string.Empty)
                .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0)
            {
                continue;
            }

            var nodes = RootNodes;
            UserCollectionFolderNodeViewModel? currentFolder = null;

            for (int i = 0; i < segments.Length - 1; i++)
            {
                currentFolder = GetOrCreateFolder(nodes, segments[i]);
                nodes = currentFolder.ChildNodes;
            }

            var fileNode = new UserCollectionFileNodeViewModel(share, segments[^1], IsMusicExtension(share), _acquiredPaths.Contains(NormalizeRemotePath(share.Filename)));
            if (currentFolder == null)
            {
                RootNodes.Add(fileNode);
            }
            else
            {
                currentFolder.ChildNodes.Add(fileNode);
            }
        }
    }

    private UserCollectionFolderNodeViewModel GetOrCreateFolder(ObservableCollection<UserCollectionNodeViewModel> nodes, string name)
    {
        var existing = nodes.OfType<UserCollectionFolderNodeViewModel>()
            .FirstOrDefault(folder => string.Equals(folder.Name, name, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            return existing;
        }

        var created = new UserCollectionFolderNodeViewModel(name);
        nodes.Add(created);
        return created;
    }

    private static void SortNodes(ObservableCollection<UserCollectionNodeViewModel> nodes, string sortOption)
    {
        var ordered = nodes
            .OrderByDescending(n => n is UserCollectionFolderNodeViewModel)
            .ThenBy(n => GetSortGroup(n, sortOption), StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(n => GetSortBitrate(n, sortOption))
            .ThenBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        nodes.Clear();
        foreach (var node in ordered)
        {
            if (node is UserCollectionFolderNodeViewModel folder)
            {
                SortNodes(folder.ChildNodes, sortOption);
            }

            nodes.Add(node);
        }
    }

    private static string GetSortGroup(UserCollectionNodeViewModel node, string sortOption)
    {
        if (node is not UserCollectionFileNodeViewModel file)
        {
            return string.Empty;
        }

        return sortOption switch
        {
            "Format" => file.Extension,
            "Bitrate" => string.Empty, // Bitrate sort uses ThenByDescending(Bitrate) as the primary key
            _ => file.DisplayName
        };
    }

    private static int GetSortBitrate(UserCollectionNodeViewModel node, string sortOption)
    {
        if (!string.Equals(sortOption, "Bitrate", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return node is UserCollectionFileNodeViewModel file ? file.Bitrate : 0;
    }

    private async Task QueueSelectedAsync()
    {
        if (SelectedNode == null)
        {
            return;
        }

        await QueueFilesAsync(SelectedNode.EnumerateFiles().Where(f => f.IsMusicFile));
    }

    private async Task QueueAllAsync()
    {
        await QueueFilesAsync(RootNodes.SelectMany(n => n.EnumerateFiles()).Where(f => f.IsMusicFile));
    }

    /// <summary>Queues only the unacquired music files under the selected folder/track — "Download
    /// Missing from Folder", the companion to <see cref="QueueSelectedCommand"/>'s full-folder download.</summary>
    private async Task QueueMissingAsync()
    {
        if (SelectedNode == null)
            return;

        await QueueFilesAsync(SelectedNode.EnumerateFiles().Where(f => f.IsMusicFile && !f.IsAcquired));
    }

    private Task QueueFilesAsync(IEnumerable<UserCollectionFileNodeViewModel> files)
    {
        var queued = 0;
        var attempted = 0;

        foreach (var file in files)
        {
            attempted++;
            if (string.IsNullOrWhiteSpace(file.Track.Username) && !string.IsNullOrWhiteSpace(CurrentUsername))
            {
                file.Track.Username = CurrentUsername;
            }
            if (_downloadManager.EnqueueTrack(file.Track))
            {
                queued++;
            }
        }

        StatusText = queued == 0
            ? "No files were queued. Existing filters or duplicates blocked the selection."
            : $"Queued {SLSKDONET.Utils.CountFormat.N(queued)} of {SLSKDONET.Utils.CountFormat.Of(attempted, "selected file", "selected files")}.";

        return Task.CompletedTask;
    }

    /// <summary>Normalizes a remote path for case-insensitive, separator-insensitive comparison —
    /// the share tree reports full virtual paths with '\' separators while history may store '/' or
    /// a bare basename, so both sides are lowercased and canonicalised to '\' before matching.</summary>
    private static string NormalizeRemotePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        return path.Replace('/', '\\').Trim().TrimStart('\\');
    }

    /// <summary>Builds a local-only tree from the peer's download history, grouped by origin remote
    /// folder — the "Downloaded from [user]" view, independent of the live share tree.</summary>
    private void BuildAcquiredTree()
    {
        foreach (var group in _acquiredHistory
            .GroupBy(h => NormalizeRemotePath(Path.GetDirectoryName(h.DownloadedFilename)), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var folderName = string.IsNullOrWhiteSpace(group.Key) ? "(root)" : group.Key;
            var folderNode = new UserCollectionFolderNodeViewModel(folderName);
            foreach (var entry in group.OrderBy(e => e.DownloadedFilename, StringComparer.OrdinalIgnoreCase))
            {
                var fileName = Path.GetFileName(entry.DownloadedFilename);
                var track = new Track
                {
                    Filename = entry.DownloadedFilename,
                    Artist = entry.Artist,
                    Title = entry.Title,
                    Username = CurrentUsername,
                    Format = entry.DownloadedFormat,
                    Bitrate = entry.DownloadedBitrateKbps ?? 0,
                };
                folderNode.ChildNodes.Add(new UserCollectionFileNodeViewModel(
                    track,
                    string.IsNullOrWhiteSpace(fileName) ? entry.DownloadedFilename! : fileName,
                    isMusicFile: true,
                    isAcquired: true));
            }
            RootNodes.Add(folderNode);
        }
    }

    /// <summary>Post-pass over the share tree: stamps each folder with Complete/Partial/None based
    /// on how many of its music files are already in the library.</summary>
    private void ComputeFolderAcquisitionStates(ObservableCollection<UserCollectionNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is not UserCollectionFolderNodeViewModel folder)
                continue;

            ComputeFolderAcquisitionStates(folder.ChildNodes);

            var musicFiles = folder.EnumerateFiles().Where(f => f.IsMusicFile).ToList();
            if (musicFiles.Count == 0)
                folder.AcquisitionState = FolderAcquisitionState.None;
            else if (musicFiles.All(f => f.IsAcquired))
                folder.AcquisitionState = FolderAcquisitionState.Complete;
            else if (musicFiles.Any(f => f.IsAcquired))
                folder.AcquisitionState = FolderAcquisitionState.Partial;
            else
                folder.AcquisitionState = FolderAcquisitionState.None;
        }
    }

    private static bool IsMusicExtension(Track track)
    {
        var extension = (track.Format ?? track.GetExtension())?.Trim().TrimStart('.');
        return !string.IsNullOrWhiteSpace(extension) && MusicExtensions.Contains(extension);
    }

    private void NotifyTreeChanged()
    {
        this.RaisePropertyChanged(nameof(HasVisibleNodes));
        this.RaisePropertyChanged(nameof(FilterSummary));
        this.RaisePropertyChanged(nameof(TotalFiles));
        this.RaisePropertyChanged(nameof(MusicFileCount));
        this.RaisePropertyChanged(nameof(SuspiciousLosslessCount));
        this.RaisePropertyChanged(nameof(HasSuspiciousLossless));
    }
}

/// <summary>How much of a remote folder has already been downloaded into the local library.</summary>
public enum FolderAcquisitionState
{
    None,
    Partial,
    Complete
}

public abstract class UserCollectionNodeViewModel : ReactiveObject
{
    protected UserCollectionNodeViewModel(string name)
    {
        Name = name;
    }

    public string Name { get; }
    public virtual string DisplayName => Name;
    // Node kind for the share tree's PathIcon (folder / music file / other file).
    public virtual bool IsFolder => false;
    public virtual bool IsMusic => false;
    public bool IsPlainFile => !IsFolder && !IsMusic;
    public virtual string SecondaryText => string.Empty;
    public virtual string WarningText => string.Empty;
    public virtual bool HasWarning => !string.IsNullOrWhiteSpace(WarningText);
    /// <summary>Provenance badge text (e.g. "complete", "partial", "in library"); empty when none.</summary>
    public virtual string ProvenanceLabel => string.Empty;
    public virtual bool HasProvenance => !string.IsNullOrWhiteSpace(ProvenanceLabel);
    public virtual IEnumerable<UserCollectionNodeViewModel> Children => Enumerable.Empty<UserCollectionNodeViewModel>();
    public virtual IEnumerable<UserCollectionFileNodeViewModel> EnumerateAllFiles() => Enumerable.Empty<UserCollectionFileNodeViewModel>();
    public virtual IEnumerable<UserCollectionFileNodeViewModel> EnumerateFiles() => Enumerable.Empty<UserCollectionFileNodeViewModel>();
    public int QueueableFileCount => EnumerateFiles().Count(f => f.IsMusicFile);
}

public sealed class UserCollectionFolderNodeViewModel : UserCollectionNodeViewModel
{
    public UserCollectionFolderNodeViewModel(string name) : base(name)
    {
    }

    public ObservableCollection<UserCollectionNodeViewModel> ChildNodes { get; } = new();
    public override IEnumerable<UserCollectionNodeViewModel> Children => ChildNodes;
    public override bool IsFolder => true;
    public override string SecondaryText => QueueableFileCount > 0 ? SLSKDONET.Utils.CountFormat.Of(QueueableFileCount, "track") : "Folder";

    private FolderAcquisitionState _acquisitionState;
    /// <summary>Complete/Partial/None, computed once the share tree is built from the peer's download history.</summary>
    public FolderAcquisitionState AcquisitionState
    {
        get => _acquisitionState;
        set => this.RaiseAndSetIfChanged(ref _acquisitionState, value);
    }
    public override bool HasProvenance => AcquisitionState != FolderAcquisitionState.None;
    public override string ProvenanceLabel => AcquisitionState switch
    {
        FolderAcquisitionState.Complete => "complete",
        FolderAcquisitionState.Partial => "partial",
        _ => string.Empty
    };

    public override IEnumerable<UserCollectionFileNodeViewModel> EnumerateAllFiles()
        => ChildNodes.SelectMany(child => child.EnumerateAllFiles());

    public override IEnumerable<UserCollectionFileNodeViewModel> EnumerateFiles()
        => ChildNodes.SelectMany(child => child.EnumerateFiles());
}

public sealed class UserCollectionFileNodeViewModel : UserCollectionNodeViewModel
{
    public UserCollectionFileNodeViewModel(Track track, string displayName, bool isMusicFile, bool isAcquired = false) : base(displayName)
    {
        Track = track;
        IsMusicFile = isMusicFile;
        IsAcquired = isAcquired;
    }

    public Track Track { get; }
    public bool IsMusicFile { get; }
    /// <summary>True when this exact remote path is already in the local library (path-aware match).</summary>
    public bool IsAcquired { get; }
    public override string ProvenanceLabel => IsAcquired ? "in library" : string.Empty;
    public override bool HasProvenance => IsAcquired;
    public string Extension => (Track.Format ?? Track.GetExtension())?.Trim().TrimStart('.').ToUpperInvariant() ?? "—";
    public int Bitrate => Track.Bitrate;
    public bool IsSuspiciousLossless => false;

    public override bool IsMusic => IsMusicFile;
    public override string SecondaryText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Extension)) parts.Add(Extension);
            if (Bitrate > 0) parts.Add($"{Bitrate} kbps");
            if (Track.SampleRate.HasValue) parts.Add(NumFormat.Ui($"{Track.SampleRate.Value / 1000.0:F1} kHz"));
            return string.Join(" • ", parts);
        }
    }

    public override string WarningText => string.Empty;

    public override IEnumerable<UserCollectionFileNodeViewModel> EnumerateAllFiles()
    {
        yield return this;
    }

    public override IEnumerable<UserCollectionFileNodeViewModel> EnumerateFiles()
    {
        if (IsMusicFile)
        {
            yield return this;
        }
    }
}
