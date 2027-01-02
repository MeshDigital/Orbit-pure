using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Sets;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Sets;

/// <summary>A set in the Sets rail.</summary>
public sealed class SetListItemViewModel : ReactiveObject
{
    public Guid Id { get; }

    private string _name;
    public string Name { get => _name; set => this.RaiseAndSetIfChanged(ref _name, value); }

    public SetProjectStatus Status { get; }
    public int SlotCount { get; }

    /// <summary>The set's event preset key (#207), or null.</summary>
    public string? EventPresetKey { get; set; }

    /// <summary>"12 tracks · Draft".</summary>
    public string Summary => $"{CountFormat.Of(SlotCount, "track")} · {Status}";

    public SetListItemViewModel(SetSummary summary)
    {
        Id = summary.Id;
        _name = summary.Name;
        Status = summary.Status;
        SlotCount = summary.SlotCount;
        EventPresetKey = summary.EventPresetKey;
    }
}

/// <summary>
/// The Sets page (rebuild plan Phase 2): a rail of every SetProject with create / rename /
/// duplicate / delete, and the selected set as a lane of slot cards joined by transition chips.
/// Every edit is persisted at once through <see cref="ISetProjectService"/> and recorded in a
/// Sets-local undo history; failures are logged, toasted and shown inline, never swallowed.
/// </summary>
public sealed partial class SetsViewModel : ReactiveObject, IDisposable
{
    private readonly ISetProjectService _sets;
    private readonly IDialogService _dialogs;
    private readonly INotificationService? _notifications;
    private readonly ILogger<SetsViewModel>? _logger;
    private readonly ILibraryService? _library;
    private readonly SetTransitionRepository? _setTransitions;
    private readonly IServiceProvider? _services;
    private readonly SLSKDONET.Services.Similarity.SectionVectorService? _sectionVectors;
    private readonly IVocalActivityService? _vocalActivity;
    private readonly SetEditHistory _history = new();

    /// <summary>The track pool drawer (P2.5).</summary>
    public SetPoolViewModel Pool { get; }
    private int _slotLoadGeneration;
    private Guid? _pendingOpen;
    private bool _rebuildingRail;

    public ObservableCollection<SetListItemViewModel> Sets { get; } = new();

    /// <summary>The selected set's slots in spine order.</summary>
    public ObservableCollection<SlotCardViewModel> Slots { get; } = new();

    /// <summary>Slot cards interleaved with the transition chips between them, for the lane.</summary>
    public ObservableCollection<object> LaneItems { get; } = new();

    private SetListItemViewModel? _selectedSet;
    public SetListItemViewModel? SelectedSet
    {
        get => _selectedSet;
        set
        {
            if (ReferenceEquals(_selectedSet, value))
                return;
            // Rebuilding the rail clears the list, and the ListBox's TwoWay binding then pushes
            // null; that isn't the user leaving the set (it would wipe undo history on every edit).
            if (_rebuildingRail && value is null)
                return;
            var switchedSet = _selectedSet?.Id != value?.Id;
            this.RaiseAndSetIfChanged(ref _selectedSet, value);
            this.RaisePropertyChanged(nameof(HasSelection));
            this.RaisePropertyChanged(nameof(ShowNoSelection));
            if (switchedSet)
            {
                _history.Clear(); // edits are per set
                _selectedSlotId = null;
                _selectedTransitionKey = null;
                RaiseUndoStateChanged();
            }
            SyncEventPreset(value);
            PendingSlotLoad = LoadSlotsAsync();
        }
    }

    /// <summary>The slot load started by the last selection change (awaited by tests).</summary>
    internal Task PendingSlotLoad { get; private set; } = Task.CompletedTask;

    public bool HasSelection => SelectedSet is not null;

    private Guid? _selectedSlotId;
    /// <summary>The selected slot card, if any.</summary>
    public SlotCardViewModel? SelectedSlot => Slots.FirstOrDefault(s => s.SlotId == _selectedSlotId);
    public bool HasSelectedSlot => SelectedSlot is not null;

    private bool _isLoadingSets;
    public bool IsLoadingSets { get => _isLoadingSets; private set => this.RaiseAndSetIfChanged(ref _isLoadingSets, value); }

    private bool _setsLoaded;
    private bool _isLoadingSlots;
    public bool IsLoadingSlots
    {
        get => _isLoadingSlots;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isLoadingSlots, value);
            this.RaisePropertyChanged(nameof(IsSetEmpty));
            this.RaisePropertyChanged(nameof(HasSlots));
        }
    }

    private string? _errorMessage;
    /// <summary>Set when loading or an edit failed; shown inline instead of an empty page.</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            this.RaiseAndSetIfChanged(ref _errorMessage, value);
            this.RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => ErrorMessage is not null;

    /// <summary>No sets exist at all (rail + page empty state).</summary>
    public bool HasNoSets => _setsLoaded && Sets.Count == 0;

    /// <summary>Sets exist but none is selected.</summary>
    public bool ShowNoSelection => _setsLoaded && Sets.Count > 0 && SelectedSet is null;

    /// <summary>The selected set has no slots yet.</summary>
    public bool IsSetEmpty => HasSelection && !IsLoadingSlots && !HasError && Slots.Count == 0;

    public bool HasSlots => HasSelection && !IsLoadingSlots && Slots.Count > 0;

    /// <summary>"12 tracks · Draft" for the selected set's header.</summary>
    public string SelectedSummary => SelectedSet is { } set ? $"{CountFormat.Of(Slots.Count, "track")} · {set.Status}" : string.Empty;

    public bool CanUndo => _history.CanUndo;
    public bool CanRedo => _history.CanRedo;

    public ReactiveCommand<Unit, Unit> NewSetCommand { get; }
    public ReactiveCommand<Unit, Unit> RenameSetCommand { get; }
    public ReactiveCommand<Unit, Unit> DuplicateSetCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteSetCommand { get; }
    public ReactiveCommand<Unit, Unit> RetryCommand { get; }

    public ReactiveCommand<Unit, Unit> SelectPreviousSlotCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectNextSlotCommand { get; }
    public ReactiveCommand<Unit, Unit> MoveSlotLeftCommand { get; }
    public ReactiveCommand<Unit, Unit> MoveSlotRightCommand { get; }
    public ReactiveCommand<Unit, Unit> RemoveSlotCommand { get; }
    public ReactiveCommand<Unit, Unit> UndoCommand { get; }
    public ReactiveCommand<Unit, Unit> RedoCommand { get; }

    public SetsViewModel(
        ISetProjectService sets,
        IDialogService dialogs,
        INotificationService? notifications = null,
        ILogger<SetsViewModel>? logger = null,
        ILibraryService? library = null,
        SetTransitionRepository? setTransitions = null,
        IServiceProvider? services = null,
        SLSKDONET.Services.Similarity.SectionVectorService? sectionVectors = null,
        SLSKDONET.Services.Copilot.IOrbitCopilot? copilot = null,
        IVocalActivityService? vocalActivity = null)
    {
        _copilot = copilot;
        _sets = sets;
        _setTransitions = setTransitions;
        _services = services;
        _sectionVectors = sectionVectors;
        _vocalActivity = vocalActivity;
        _dialogs = dialogs;
        _notifications = notifications;
        _logger = logger;
        _library = library;
        Pool = new SetPoolViewModel(sets);

        var hasSelection = this.WhenAnyValue(x => x.SelectedSet).Select(s => s is not null);
        var hasSlot = this.WhenAnyValue(x => x.HasSelectedSlot);
        NewSetCommand = ReactiveCommand.CreateFromTask(NewSetAsync);
        RenameSetCommand = ReactiveCommand.CreateFromTask(RenameSetAsync, hasSelection);
        DuplicateSetCommand = ReactiveCommand.CreateFromTask(DuplicateSetAsync, hasSelection);
        DeleteSetCommand = ReactiveCommand.CreateFromTask(DeleteSetAsync, hasSelection);
        RetryCommand = ReactiveCommand.CreateFromTask(() => LoadAsync());

        SelectPreviousSlotCommand = ReactiveCommand.Create(() => SelectRelative(-1));
        SelectNextSlotCommand = ReactiveCommand.Create(() => SelectRelative(+1));
        MoveSlotLeftCommand = ReactiveCommand.CreateFromTask(() => MoveSelectedAsync(-1), hasSlot);
        MoveSlotRightCommand = ReactiveCommand.CreateFromTask(() => MoveSelectedAsync(+1), hasSlot);
        RemoveSlotCommand = ReactiveCommand.CreateFromTask(RemoveSelectedAsync, hasSlot);
        UndoCommand = ReactiveCommand.CreateFromTask(UndoAsync, this.WhenAnyValue(x => x.CanUndo));
        RedoCommand = ReactiveCommand.CreateFromTask(RedoAsync, this.WhenAnyValue(x => x.CanRedo));
        StartFromPlaylistCommand = ReactiveCommand.CreateFromTask(StartFromPlaylistAsync, hasSelection);
        ClearPoolFiltersCommand = ReactiveCommand.Create(() => Pool.ClearFilters());
        ExportXmlCommand = ReactiveCommand.CreateFromTask(() => ExportAsync(SLSKDONET.Services.Export.ExportMode.XmlOnly), hasSelection);
        ExportToFolderCommand = ReactiveCommand.CreateFromTask(() => ExportAsync(SLSKDONET.Services.Export.ExportMode.FilesAndXml), hasSelection);
    }

    // ── Event preset (rebuild plan P6, #207) ──────────────────────────────────

    /// <summary>"No event" plus the presets, for the header picker.</summary>
    public IReadOnlyList<EventPresetOption> EventPresetOptions { get; } =
        new[] { EventPresetOption.None }.Concat(EventPresets.All.Select(p => new EventPresetOption(p))).ToList();

    private EventPresetOption _selectedEventPreset = EventPresetOption.None;
    private bool _syncingPreset;
    /// <summary>The selected set's event; changing it saves and re-scores Set Health's energy flow.</summary>
    public EventPresetOption SelectedEventPreset
    {
        get => _selectedEventPreset;
        set
        {
            value ??= EventPresetOption.None;
            if (ReferenceEquals(_selectedEventPreset, value)) return;
            this.RaiseAndSetIfChanged(ref _selectedEventPreset, value);
            if (!_syncingPreset) PendingPresetSave = SaveEventPresetAsync(value);
        }
    }

    /// <summary>The save started by the last preset change (awaited by tests).</summary>
    internal Task PendingPresetSave { get; private set; } = Task.CompletedTask;

    /// <summary>Shows the selected set's stored preset without saving it again.</summary>
    private void SyncEventPreset(SetListItemViewModel? set)
    {
        _syncingPreset = true;
        try
        {
            SelectedEventPreset = EventPresetOptions.FirstOrDefault(o => o.Preset?.Key == set?.EventPresetKey) ?? EventPresetOption.None;
        }
        finally
        {
            _syncingPreset = false;
        }
    }

    private async Task SaveEventPresetAsync(EventPresetOption option)
    {
        if (SelectedSet is not { } set) return;
        try
        {
            if (!await _sets.SetEventPresetAsync(set.Id, option.Preset?.Key))
            {
                _notifications?.Show("Sets", $"\"{set.Name}\" no longer exists.", NotificationType.Warning);
                return;
            }
            set.EventPresetKey = option.Preset?.Key;
            Health = BuildHealth();
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't save the event", ex);
        }
    }

    // ── Export (rebuild plan P5, #206) ────────────────────────────────────────

    /// <summary>Export the set as a Rekordbox playlist into an XML file (merged if it exists).</summary>
    public ReactiveCommand<Unit, Unit> ExportXmlCommand { get; }

    /// <summary>Copy the set's audio to a USB stick / folder plus PIONEER/rekordbox.xml.</summary>
    public ReactiveCommand<Unit, Unit> ExportToFolderCommand { get; }

    private bool _includeTransitionNotes;
    /// <summary>Opt-in: append each transition's notes to the track's Rekordbox comment.</summary>
    public bool IncludeTransitionNotes
    {
        get => _includeTransitionNotes;
        set => this.RaiseAndSetIfChanged(ref _includeTransitionNotes, value);
    }

    private async Task ExportAsync(SLSKDONET.Services.Export.ExportMode mode)
    {
        if (SelectedSet is not { } set) return;
        if (_services?.GetService(typeof(SetExportService)) is not SetExportService exporter)
        {
            _notifications?.Show("Export", "Set export isn't available right now.", NotificationType.Error);
            return;
        }

        try
        {
            var destination = mode == SLSKDONET.Services.Export.ExportMode.XmlOnly
                ? await _dialogs.SaveFileAsync("Export set to Rekordbox XML", "rekordbox.xml", "xml")
                : await _dialogs.OpenFolderDialogAsync("Export set to a USB stick or folder");
            if (string.IsNullOrWhiteSpace(destination)) return;

            var result = await exporter.ExportAsync(set.Id, destination, mode, IncludeTransitionNotes);
            var missing = result.MissingFiles > 0 ? $" {CountFormat.Of(result.MissingFiles, "track")} left out (file not on disk)." : string.Empty;
            _notifications?.Show("Set exported",
                $"\"{result.SetName}\": {CountFormat.Of(result.TrackCount, "track")} → {result.Destination}.{missing} " +
                SLSKDONET.Services.Export.RekordboxImportHelp.Short,
                result.MissingFiles > 0 ? NotificationType.Warning : NotificationType.Success, TimeSpan.FromSeconds(12));
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't export the set", ex);
        }
    }

    public ReactiveCommand<Unit, Unit> StartFromPlaylistCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearPoolFiltersCommand { get; }

    /// <summary>
    /// Asks the next <see cref="LoadAsync"/> to select <paramref name="setId"/>. Used when another
    /// surface routes here: the page's own load-on-attach then opens the right set.
    /// </summary>
    public void RequestOpen(Guid setId) => _pendingOpen = setId;

    /// <summary>Reloads the rail, keeping (or switching to) a selection when it still exists.</summary>
    public async Task LoadAsync(Guid? select = null)
    {
        var keep = select ?? _pendingOpen ?? SelectedSet?.Id;
        _pendingOpen = null;
        IsLoadingSets = true;
        ErrorMessage = null;
        try
        {
            var sets = await _sets.GetSetsAsync();

            _rebuildingRail = true;
            try
            {
                Sets.Clear();
                foreach (var summary in sets)
                    Sets.Add(new SetListItemViewModel(summary));
            }
            finally
            {
                _rebuildingRail = false;
            }

            _setsLoaded = true;
            if (Sets.Count == 0) await LoadStartPlaylistsAsync();
            var target = Sets.FirstOrDefault(s => s.Id == keep);
            if (target is not null && !ReferenceEquals(target, SelectedSet))
                SelectedSet = target;
            else if (target is null)
                SelectedSet = null;
            else
                PendingSlotLoad = LoadSlotsAsync(); // same set re-selected: refresh its slots
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't load your sets", ex);
        }
        finally
        {
            IsLoadingSets = false;
            RaiseStateChanged();
        }
    }

    /// <summary>Opens the page on a specific set.</summary>
    public Task OpenSetAsync(Guid setId) => LoadAsync(setId);

    /// <summary>Selects a slot card (clicked or keyboard-navigated).</summary>
    public void SelectSlot(SlotCardViewModel? card)
    {
        _selectedSlotId = card?.SlotId;
        if (card is not null)
            _selectedTransitionKey = null; // slot and transition selection are exclusive
        foreach (var slot in Slots)
            slot.IsSelected = slot.SlotId == _selectedSlotId;
        RaiseSlotSelectionChanged();
    }

    /// <summary>Adds a pool track right after the selected slot, or at the end.</summary>
    public Task AddFromPoolAsync(PoolTrackViewModel track)
        => InsertTrackAsync(track.TrackUniqueHash, SelectedSlot is { } selected ? selected.Index + 1 : Slots.Count);

    private async Task StartFromPlaylistAsync()
    {
        if (SelectedSet is not { } set)
            return;
        if (_library is null)
        {
            _notifications?.Show("Sets", "Playlists aren't available right now.", NotificationType.Error);
            return;
        }

        try
        {
            var playlists = await _library.LoadAllPlaylistJobsAsync();
            var picked = await _dialogs.ShowProjectPickerAsync(playlists,
                "Add a playlist", $"Its tracks are added to the end of \"{set.Name}\".", "Add to set");
            if (picked is null)
                return; // cancelled
            await AddPlaylistAsync(set.Id, set.Name, picked.Id, picked.SourceTitle);
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't add the playlist", ex);
        }
    }

    private Task AddPlaylistAsync(Guid setId, string setName, Guid playlistId, string playlist) =>
            RunEditAsync("Add playlist", async () =>
            {
                var result = await _sets.AppendPlaylistAsync(setId, playlistId)
                    ?? throw new InvalidOperationException($"\"{setName}\" no longer exists.");
                if (result.Added.Count > 0)
                {
                    var ids = result.Added.Select(s => s.Id).ToList();
                    var removed = new List<SetSlotSnapshot>();
                    _history.Push($"Add \"{playlist}\"",
                        undo: async () =>
                        {
                            removed.Clear();
                            foreach (var id in Enumerable.Reverse(ids))
                                if (await _sets.RemoveSlotAsync(id) is { } snapshot)
                                    removed.Add(snapshot);
                        },
                        redo: async () =>
                        {
                            foreach (var snapshot in Enumerable.Reverse(removed))
                                await _sets.RestoreSlotAsync(snapshot);
                        });
                }

                var message = $"Added {CountFormat.Of(result.Added.Count, "track")} from \"{playlist}\".";
                if (result.SkippedNotInLibrary > 0)
                    message += $" {CountFormat.Of(result.SkippedNotInLibrary, "track")} skipped: not in your library yet.";
                _notifications?.Show("Sets", message,
                    result.Added.Count > 0 ? NotificationType.Success : NotificationType.Warning);
            });

    /// <summary>Playlists to make the first set from, those with the most tracks in the library first.</summary>
    public StartSection StartPlaylists { get; } = new();

    private async Task LoadStartPlaylistsAsync()
    {
        if (_library is null) return;
        try
        {
            var playlists = await _library.LoadAllPlaylistJobsAsync() ?? new();
            StartPlaylists.Show(playlists.Where(p => p.SuccessfulCount > 0).OrderByDescending(p => p.SuccessfulCount)
                .Select(p => new StartOption(p.SourceTitle, $"{CountFormat.Of(p.SuccessfulCount, "track")} in your library",
                    ReactiveCommand.CreateFromTask(() => NewSetFromPlaylistAsync(p.Id, p.SourceTitle)))));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Sets: loading the playlists to start from failed"); // "New set" still works
        }
    }

    private async Task NewSetFromPlaylistAsync(Guid playlistId, string playlist)
    {
        try
        {
            var created = await _sets.CreateSetAsync(playlist);
            await LoadAsync(created.Id);
            await AddPlaylistAsync(created.Id, created.Name, playlistId, playlist);
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't create the set", ex);
        }
    }

    private void RaiseSlotSelectionChanged()
    {
        this.RaisePropertyChanged(nameof(SelectedSlot));
        this.RaisePropertyChanged(nameof(HasSelectedSlot));
        Pool.SetReference(SelectedSlot?.Slot);
        SyncInspector();
    }

    /// <summary>Moves a slot to a new index (drag-drop in the lane), with undo.</summary>
    public async Task MoveSlotAsync(Guid slotId, int newIndex)
    {
        var from = Slots.FirstOrDefault(s => s.SlotId == slotId)?.Index;
        if (from is not int oldIndex)
            return;
        newIndex = Math.Clamp(newIndex, 0, Math.Max(0, Slots.Count - 1));
        if (newIndex == oldIndex)
            return;

        await RunEditAsync("Move track", async () =>
        {
            if (!await _sets.MoveSlotAsync(slotId, newIndex))
                throw new InvalidOperationException("That track is no longer in the set.");
            _history.Push("Move track",
                undo: async () => await _sets.MoveSlotAsync(slotId, oldIndex),
                redo: async () => await _sets.MoveSlotAsync(slotId, newIndex));
            _selectedSlotId = slotId;
        });
    }

    /// <summary>Inserts a library track at <paramref name="index"/> (dropped or added from the pool), with undo.</summary>
    public async Task InsertTrackAsync(string trackUniqueHash, int index)
    {
        if (SelectedSet is not { } set)
            return;

        await RunEditAsync("Add track", async () =>
        {
            var slot = await _sets.InsertTrackAsync(set.Id, trackUniqueHash, index)
                ?? throw new InvalidOperationException($"\"{set.Name}\" no longer exists.");
            SetSlotSnapshot? removed = null;
            _history.Push("Add track",
                undo: async () => removed = await _sets.RemoveSlotAsync(slot.Id),
                redo: async () =>
                {
                    if (removed is not null)
                        await _sets.RestoreSlotAsync(removed);
                });
            _selectedSlotId = slot.Id;
        });
    }

    private async Task LoadSlotsAsync()
    {
        var generation = ++_slotLoadGeneration;
        ErrorMessage = null;

        if (SelectedSet is not { } set)
        {
            Slots.Clear();
            LaneItems.Clear();
            RaiseStateChanged();
            return;
        }

        IsLoadingSlots = true;
        try
        {
            var slots = await _sets.GetSlotsAsync(set.Id);
            var pairs = slots.Zip(slots.Skip(1), (a, b) => (a.TrackUniqueHash, b.TrackUniqueHash)).ToList();
            var knowledge = pairs.Count == 0
                ? Array.Empty<TransitionKnowledgeInfo>()
                : await _sets.GetKnowledgeAsync(pairs);
            var saved = _setTransitions is null || pairs.Count == 0
                ? new List<SLSKDONET.Models.Timeline.PlaylistTrackTransition>()
                : await _setTransitions.GetTransitionsForPlaylistAsync(set.Id);
            if (generation != _slotLoadGeneration)
                return; // the user picked another set meanwhile

            BuildLane(slots, knowledge, saved);
        }
        catch (Exception ex)
        {
            if (generation == _slotLoadGeneration)
                ReportFailure($"Couldn't open \"{set.Name}\"", ex);
        }
        finally
        {
            if (generation == _slotLoadGeneration)
            {
                IsLoadingSlots = false;
                RaiseStateChanged();
            }
        }
    }

    private void BuildLane(IReadOnlyList<SetSlotInfo> slots, IReadOnlyList<TransitionKnowledgeInfo> knowledge,
        IReadOnlyList<SLSKDONET.Models.Timeline.PlaylistTrackTransition> saved)
    {
        var byPair = knowledge.ToDictionary(k => (k.SourceTrackHash, k.TargetTrackHash));
        var savedBySlots = saved.ToDictionary(t => (t.OutgoingPlaylistTrackId, t.IncomingPlaylistTrackId));

        Slots.Clear();
        LaneItems.Clear();
        SlotCardViewModel? previous = null;
        foreach (var slot in slots)
        {
            var card = new SlotCardViewModel(slot) { IsSelected = slot.SlotId == _selectedSlotId };
            if (previous is not null)
            {
                byPair.TryGetValue((previous.Slot.TrackUniqueHash, slot.TrackUniqueHash), out var known);
                savedBySlots.TryGetValue((previous.SlotId, card.SlotId), out var savedTransition);
                LaneItems.Add(new TransitionChipViewModel(previous, card, known, savedTransition));
            }
            Slots.Add(card);
            LaneItems.Add(card);
            previous = card;
        }

        if (_selectedSlotId is Guid id && Slots.All(s => s.SlotId != id))
            _selectedSlotId = null;
        Health = BuildHealth();
        RaiseSlotSelectionChanged();
    }

    private SetHealthSummary _health = SetHealthSummary.Empty;
    /// <summary>Set Health for the strip under the lane (P2.7/P2.8).</summary>
    public SetHealthSummary Health { get => _health; private set => this.RaiseAndSetIfChanged(ref _health, value); }

    /// <summary>Selects the slot a Set Health issue points at.</summary>
    public void JumpToIssue(HealthIssue issue)
    {
        if (issue.SlotId is Guid id && Slots.FirstOrDefault(s => s.SlotId == id) is { } card)
            SelectSlot(card);
    }

    private void SelectRelative(int delta)
    {
        if (Slots.Count == 0)
            return;
        var index = SelectedSlot is { } current ? Slots.IndexOf(current) + delta : (delta > 0 ? 0 : Slots.Count - 1);
        SelectSlot(Slots[Math.Clamp(index, 0, Slots.Count - 1)]);
    }

    private Task MoveSelectedAsync(int delta)
        => SelectedSlot is { } card ? MoveSlotAsync(card.SlotId, card.Index + delta) : Task.CompletedTask;

    private async Task RemoveSelectedAsync()
    {
        if (SelectedSlot is not { } card)
            return;
        var neighbour = Slots.ElementAtOrDefault(card.Index + 1) ?? Slots.ElementAtOrDefault(card.Index - 1);

        await RunEditAsync("Remove track", async () =>
        {
            var snapshot = await _sets.RemoveSlotAsync(card.SlotId)
                ?? throw new InvalidOperationException("That track is no longer in the set.");
            _history.Push($"Remove \"{card.Title}\"",
                undo: async () => await _sets.RestoreSlotAsync(snapshot),
                redo: async () => await _sets.RemoveSlotAsync(snapshot.Slot.Id));
            _selectedSlotId = neighbour?.SlotId;
        });
    }

    private async Task UndoAsync()
    {
        await RunEditAsync("Undo", async () =>
        {
            var what = await _history.UndoAsync();
            if (what is not null)
                _notifications?.Show("Sets", $"Undid: {what}", NotificationType.Information, TimeSpan.FromSeconds(2));
        });
    }

    private async Task RedoAsync()
    {
        await RunEditAsync("Redo", async () =>
        {
            var what = await _history.RedoAsync();
            if (what is not null)
                _notifications?.Show("Sets", $"Redid: {what}", NotificationType.Information, TimeSpan.FromSeconds(2));
        });
    }

    /// <summary>Runs a persisted edit, then reloads the lane and rail counts; failures are reported.</summary>
    private async Task RunEditAsync(string what, Func<Task> edit)
    {
        string? failure = null;
        try
        {
            await edit();
        }
        catch (Exception ex)
        {
            ReportFailure($"{what} failed", ex);
            failure = ErrorMessage;
        }

        RaiseUndoStateChanged();
        await LoadAsync(); // refresh slots (positions, chips) and the rail's slot counts
        await PendingSlotLoad;
        if (failure is not null && ErrorMessage is null)
            ErrorMessage = failure; // the reload clears it; keep the failure visible
    }

    private async Task NewSetAsync()
    {
        try
        {
            var name = await _dialogs.ShowPromptAsync("New set", "Name the set", $"Set {DateTime.Now:MMM d}");
            if (name is null)
                return; // cancelled
            var created = await _sets.CreateSetAsync(name);
            await LoadAsync(created.Id);
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't create the set", ex);
        }
    }

    private async Task RenameSetAsync()
    {
        if (SelectedSet is not { } set)
            return;
        try
        {
            var name = await _dialogs.ShowPromptAsync("Rename set", "Set name", set.Name);
            if (string.IsNullOrWhiteSpace(name) || name.Trim() == set.Name)
                return;
            if (!await _sets.RenameSetAsync(set.Id, name))
            {
                _notifications?.Show("Sets", $"\"{set.Name}\" no longer exists.", NotificationType.Warning);
                await LoadAsync();
                return;
            }
            set.Name = name.Trim();
            await LoadAsync(set.Id); // re-sort: renaming bumps LastModifiedAt
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't rename the set", ex);
        }
    }

    private async Task DuplicateSetAsync()
    {
        if (SelectedSet is not { } set)
            return;
        try
        {
            var copy = await _sets.DuplicateSetAsync(set.Id);
            if (copy is null)
            {
                _notifications?.Show("Sets", $"\"{set.Name}\" no longer exists.", NotificationType.Warning);
                await LoadAsync();
                return;
            }
            await LoadAsync(copy.Id);
            _notifications?.Show("Sets", $"Duplicated as \"{copy.Name}\".", NotificationType.Success);
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't duplicate the set", ex);
        }
    }

    private async Task DeleteSetAsync()
    {
        if (SelectedSet is not { } set)
            return;
        try
        {
            var confirmed = await _dialogs.ConfirmAsync(
                "Delete set",
                $"Delete \"{set.Name}\" and its {CountFormat.Of(set.SlotCount, "slot")}? Tracks stay in your library. This can't be undone.",
                "Delete",
                "Cancel");
            if (!confirmed)
                return;

            if (!await _sets.DeleteSetAsync(set.Id))
                _notifications?.Show("Sets", $"\"{set.Name}\" was already deleted.", NotificationType.Warning);

            SelectedSet = null;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            ReportFailure("Couldn't delete the set", ex);
        }
    }

    private void ReportFailure(string message, Exception ex)
    {
        _logger?.LogError(ex, "[Sets] {Message}", message);
        ErrorMessage = $"{message}: {ex.Message}";
        _notifications?.Show("Sets", ErrorMessage, NotificationType.Error);
    }

    private void RaiseUndoStateChanged()
    {
        this.RaisePropertyChanged(nameof(CanUndo));
        this.RaisePropertyChanged(nameof(CanRedo));
    }

    private void RaiseStateChanged()
    {
        this.RaisePropertyChanged(nameof(HasNoSets));
        this.RaisePropertyChanged(nameof(ShowNoSelection));
        this.RaisePropertyChanged(nameof(IsSetEmpty));
        this.RaisePropertyChanged(nameof(HasSlots));
        this.RaisePropertyChanged(nameof(SelectedSummary));
        this.RaisePropertyChanged(nameof(ShowInspectorHint));
    }

    public void Dispose()
    {
        NewSetCommand.Dispose();
        RenameSetCommand.Dispose();
        ExportXmlCommand.Dispose();
        ExportToFolderCommand.Dispose();
        DuplicateSetCommand.Dispose();
        DeleteSetCommand.Dispose();
        RetryCommand.Dispose();
        SelectPreviousSlotCommand.Dispose();
        SelectNextSlotCommand.Dispose();
        MoveSlotLeftCommand.Dispose();
        MoveSlotRightCommand.Dispose();
        RemoveSlotCommand.Dispose();
        UndoCommand.Dispose();
        RedoCommand.Dispose();
        StartFromPlaylistCommand.Dispose();
        ClearPoolFiltersCommand.Dispose();
        Pool.Dispose();
    }
}

/// <summary>An entry of the Sets header's event picker (null preset = no event).</summary>
public sealed record EventPresetOption(SLSKDONET.Services.Sets.EventPreset? Preset)
{
    public static EventPresetOption None { get; } = new((SLSKDONET.Services.Sets.EventPreset?)null);
    public string Name => Preset?.Name ?? "No event";
    public string Description => Preset?.Description ?? "Set Health doesn't compare the energy with an event";
}
