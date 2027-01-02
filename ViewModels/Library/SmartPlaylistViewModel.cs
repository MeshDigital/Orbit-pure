using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Reactive;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Helpers;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Library;

/// <summary>
/// The Library sidebar's SMART PLAYLISTS: "Most played", the user's smart playlists (rules on tempo, energy,
/// rating and so on) and smart crates (genre / mood rules). Lists, creates, edits and deletes them and works out
/// which tracks fit; LibraryViewModel shows those tracks when <see cref="OpenRequested"/> fires.
/// </summary>
public class SmartPlaylistViewModel : INotifyPropertyChanged
{
    private static readonly Guid MostPlayedId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly ILogger<SmartPlaylistViewModel> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly DatabaseService _db;
    private readonly ISmartPlaylistService _smartPlaylistService;
    private readonly SmartCrateService _smartCrateService;
    private readonly IDialogService _dialogService;
    private readonly INotificationService? _notifications;
    private int _loadVersion;

    public ObservableCollection<SmartPlaylist> SmartPlaylists { get; } = new();

    private SmartPlaylist? _selectedSmartPlaylist;
    /// <summary>The list that is open in the Library, or null. Setting it only moves the highlight.</summary>
    public SmartPlaylist? SelectedSmartPlaylist
    {
        get => _selectedSmartPlaylist;
        set
        {
            if (ReferenceEquals(_selectedSmartPlaylist, value)) return;
            if (_selectedSmartPlaylist != null) _selectedSmartPlaylist.IsSelected = false;
            _selectedSmartPlaylist = value;
            if (value != null) value.IsSelected = true;
            OnPropertyChanged();
        }
    }

    /// <summary>Show this list's tracks (a click, or right after it was made or changed).</summary>
    public event EventHandler<SmartPlaylist>? OpenRequested;
    /// <summary>Send this list's tracks to Rekordbox.</summary>
    public event EventHandler<SmartPlaylist>? SendRequested;
    /// <summary>The list that was open is gone.</summary>
    public event EventHandler? OpenListDeleted;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ReactiveCommand<Unit, Unit> CreateCrateCommand { get; }

    /// <summary>Creates a criteria-based smart playlist (BPM/Energy/Valence/Danceability/
    /// Rating/Liked) — distinct from CreateCrateCommand's genre/mood "Smart Crates".</summary>
    public ReactiveCommand<Unit, Unit> CreateCustomSmartPlaylistCommand { get; }

    public SmartPlaylistViewModel(
        ILogger<SmartPlaylistViewModel> logger,
        ILoggerFactory loggerFactory,
        DatabaseService db,
        ISmartPlaylistService smartPlaylistService,
        SmartCrateService smartCrateService,
        IDialogService dialogService,
        INotificationService? notifications = null)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _db = db;
        _smartPlaylistService = smartPlaylistService;
        _smartCrateService = smartCrateService;
        _dialogService = dialogService;
        _notifications = notifications;

        CreateCrateCommand = ReactiveCommand.CreateFromTask(() => EditCrateAsync(null));
        CreateCustomSmartPlaylistCommand = ReactiveCommand.CreateFromTask(() => EditCustomAsync(null));

        // #389: constructors can't await, so observe the init task explicitly — an unobserved
        // exception here would otherwise be swallowed silently.
        InitializeSmartPlaylists().FireAndForgetSafe(_logger, "SmartPlaylistViewModel.InitializeSmartPlaylists");
    }

    /// <summary>Reads the lists again. The open list stays open.</summary>
    public async Task InitializeSmartPlaylists()
    {
        var version = System.Threading.Interlocked.Increment(ref _loadVersion);
        var lists = await LoadAsync();

        void Apply()
        {
            if (version != _loadVersion) return; // a newer read is on its way
            var openId = SelectedSmartPlaylist?.Id;
            SmartPlaylists.Clear();
            foreach (var list in lists) SmartPlaylists.Add(list);
            SelectedSmartPlaylist = openId is { } id ? SmartPlaylists.FirstOrDefault(l => l.Id == id) : null;
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else await Dispatcher.UIThread.InvokeAsync(Apply);
    }

    internal async Task<List<SmartPlaylist>> LoadAsync()
    {
        var lists = new List<SmartPlaylist>
        {
            Wire(new SmartPlaylist
            {
                Id = MostPlayedId, Name = "Most played", Sort = TrackSortColumn.PlayCount,
                EmptyText = "Listen to some music first: a track counts once you have heard 30 seconds of it.",
            })
        };

        try
        {
            foreach (var job in (await _db.LoadPlaylistHeadersAsync()).Where(j => j.IsSmartPlaylist && j.SourceType == PlaylistJob.SmartSourceType))
            {
                try
                {
                    if (JsonSerializer.Deserialize<SmartPlaylistCriteria>(job.SmartCriteriaJson ?? "{}") is { } criteria)
                        lists.Add(Wire(new SmartPlaylist { Id = job.Id, Name = job.SourceTitle, Criteria = criteria }));
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "The rules of smart playlist {Id} can't be read", job.Id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load user smart playlists");
        }

        try
        {
            lists.AddRange((await _smartCrateService.GetAllCratesAsync())
                .Select(c => Wire(new SmartPlaylist { Id = c.Id, Name = c.Name, Definition = c })));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load smart crates");
        }

        return lists;
    }

    private SmartPlaylist Wire(SmartPlaylist list)
    {
        list.OpenCommand = new RelayCommand(() => OpenRequested?.Invoke(this, list));
        list.SendToRekordboxCommand = new RelayCommand(() => SendRequested?.Invoke(this, list));
        list.EditCommand = new AsyncRelayCommand(() => list.Definition != null ? EditCrateAsync(list) : EditCustomAsync(list));
        list.DeleteCommand = new AsyncRelayCommand(() => DeleteAsync(list));
        return list;
    }

    /// <summary>The tracks that fit the list now. Throws when they can't be read.</summary>
    public Task<List<string>> FindTracksAsync(SmartPlaylist list) => Task.Run(() =>
        list.Definition != null ? _smartCrateService.GetMatchingTrackIdsAsync(list.Definition)
        : list.Criteria != null ? _smartPlaylistService.FindMatchesAsync(list.Criteria)
        : MostPlayedQuery.GetHashesAsync());

    /// <summary>The tracks that fit now and have a file, in the order the Library lists them.</summary>
    public async Task<List<PlaylistTrack>> LoadTracksAsync(SmartPlaylist list, ILibraryService library)
    {
        var hashes = await FindTracksAsync(list);
        if (hashes.Count == 0) return new List<PlaylistTrack>();
        var tracks = await library.GetOrderedPlaylistTracksAsync(Guid.Empty, downloadedOnly: true, hashFilter: hashes,
            sortColumn: list.Sort, sortDescending: true);
        if (tracks.Count == 0 && library.LastTrackQueryError is { } error) throw new InvalidOperationException(error);
        return tracks;
    }

    private async Task EditCrateAsync(SmartPlaylist? existing)
    {
        try
        {
            var editor = new SmartCrateEditorViewModel(_smartCrateService, _loggerFactory.CreateLogger<SmartCrateEditorViewModel>(), existing?.Definition);
            if (await _dialogService.ShowSmartCrateEditorAsync(editor) is { } saved) await ReloadAndOpenAsync(saved.Id);
        }
        catch (Exception ex)
        {
            Report(ex, "Couldn't save the smart crate");
        }
    }

    private async Task EditCustomAsync(SmartPlaylist? existing)
    {
        try
        {
            if (await _dialogService.ShowCreateSmartPlaylistAsync(existing?.Name, existing?.Criteria) is not { } result
                || string.IsNullOrWhiteSpace(result.Name)) return;

            var id = existing?.Id ?? Guid.NewGuid();
            await _db.SaveSmartPlaylistAsync(id, result.Name.Trim(), JsonSerializer.Serialize(result.Criteria));
            await ReloadAndOpenAsync(id);
        }
        catch (Exception ex)
        {
            Report(ex, "Couldn't save the smart playlist");
        }
    }

    private async Task ReloadAndOpenAsync(Guid id)
    {
        await InitializeSmartPlaylists();
        if (SmartPlaylists.FirstOrDefault(l => l.Id == id) is { } list) OpenRequested?.Invoke(this, list);
    }

    private async Task DeleteAsync(SmartPlaylist list)
    {
        try
        {
            if (!list.IsYours || !await _dialogService.ConfirmAsync("Delete smart playlist?",
                    $"\"{list.Name}\" and its rules will be gone for good. Your tracks stay in the library.", "Delete", "Cancel")) return;

            if (list.Definition != null) await _smartCrateService.DeleteCrateAsync(list.Id);
            else await _db.DeletePlaylistJobAsync(list.Id);

            var wasOpen = SelectedSmartPlaylist?.Id == list.Id;
            await InitializeSmartPlaylists();
            if (wasOpen) OpenListDeleted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Report(ex, "Couldn't delete the smart playlist");
        }
    }

    private void Report(Exception ex, string what)
    {
        _logger.LogError(ex, "{What}", what);
        _notifications?.Show(what, ex.Message, NotificationType.Error);
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>One smart list: rules on the track (<see cref="Criteria"/>), a crate (<see cref="Definition"/>), or built in (neither).</summary>
public class SmartPlaylist : INotifyPropertyChanged
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public SmartPlaylistCriteria? Criteria { get; init; }
    public Data.Entities.SmartCrateDefinitionEntity? Definition { get; init; }

    /// <summary>The list's own order, until the user sorts a column.</summary>
    public TrackSortColumn Sort { get; init; } = TrackSortColumn.Default;
    public string EmptyText { get; init; } = "No track fits these rules yet. Tracks appear here by themselves once they do.";

    /// <summary>Made by the user, so it can be changed and deleted.</summary>
    public bool IsYours => Criteria != null || Definition != null;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public ICommand? OpenCommand { get; internal set; }
    public ICommand? SendToRekordboxCommand { get; internal set; }
    public ICommand? EditCommand { get; internal set; }
    public ICommand? DeleteCommand { get; internal set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}
