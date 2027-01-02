using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReactiveUI;
using SLSKDONET.Configuration;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Cueing;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;

namespace SLSKDONET.ViewModels;

/// <summary>What a session needs to know about the track it edits.</summary>
/// <param name="Bpm">Precise (fractional) tempo the grid uses; 0 when unknown.</param>
/// <param name="Downbeat">Seconds of the first downbeat; the grid is anchored here.</param>
public sealed record CueTrackInfo(string Hash, string Title, string? FilePath, double Bpm, double Downbeat, double Duration, string? Genre = null);

/// <summary>A selectable hot-cue-slot option for an inspector (0-7 = A-H, -1 = memory cue).</summary>
public sealed record CueSlotOption(string Label, int Value)
{
    public override string ToString() => Label;
}

/// <summary>
/// The one cue-editing engine. Each instance edits one track's cues: the working set, selection,
/// add / move / rename / recolour / role / delete, hot cue pads A–H, loops, drops with their
/// build-in cues, snapping on the track's beat grid, undo / redo, dirty tracking and load / save
/// through <see cref="ICuePointService"/> (the CuePoints table the Rekordbox export, workstation
/// and Flow Builder all read).
///
/// Hosts: Cue Forge (<see cref="CueForgeViewModel"/>) and each Flow Builder / Mix sidepanel deck
/// (<see cref="TrackCueEditorViewModel"/>). A session has no player or view dependency; it plays
/// through the host's <see cref="ICueAudition"/>. Sessions on the same track are linked through
/// <see cref="CueSessionRegistry"/> (see its rule).
///
/// Nothing is written until <see cref="SaveAsync"/>. A failed save keeps the working set and the
/// dirty flag and reports the failure in <see cref="StatusText"/> (<see cref="IsStatusError"/>).
/// Any cue the user touches becomes a user cue, so auto-analysis never overwrites it.
/// </summary>
public sealed class CueEditorSession : ReactiveObject, IDisposable
{
    public const int MaxUndoHistory = 50;
    /// <summary>Fine nudge step (Ctrl+arrow): 10 ms, for lining a drop up exactly on the transient.</summary>
    public const double FineNudgeSeconds = 0.010;

    private readonly ICuePointService _cueService;
    private readonly ICueAudition _audition;
    private readonly CueSessionRegistry _registry;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly List<UndoEntry> _undoStack = new();
    private readonly Stack<UndoEntry> _redoStack = new();

    /// <summary>One undo step: a snapshot of the cue list, or an edit outside it (see <see cref="ExternalEdit"/>).</summary>
    private sealed record UndoEntry(OrbitCue[]? Cues, ExternalEdit? Edit);
    private readonly HashSet<OrbitCue> _trackedCues = new();

    // Each cue's position and source as of the last finished edit. The waveforms move a cue in
    // place while it is dragged; this is the "before" of that drag (undo step, CueMoved, auto→user).
    private Dictionary<OrbitCue, (double Time, double LoopEnd, CueSource Source)> _baseline = new();
    private OrbitCue? _dragStartedCue;
    private bool _disposed;

    public CueEditorSession(ICuePointService cueService, ICueAudition audition, CueSessionRegistry? registry = null, ILogger? logger = null)
    {
        _cueService = cueService;
        _audition = audition;
        _registry = registry ?? new CueSessionRegistry(new AppConfig());
        _logger = logger ?? NullLogger.Instance;
        _registry.Add(this);

        var canAct = this.WhenAnyValue(x => x.TrackHash, x => x.IsLocked, x => x.IsCueSetProtected,
            (h, locked, protected_) => !string.IsNullOrEmpty(h) && !locked && !protected_);
        var hasSelection = this.WhenAnyValue(x => x.SelectedCue).Select(c => c != null);
        var canActOnSelection = canAct.CombineLatest(hasSelection, (a, s) => a && s);
        var canSaveOrRevert = this.WhenAnyValue(x => x.IsDirty, x => x.TrackHash, x => x.HasExternalChanges,
            (dirty, hash, external) => hash != null && (dirty || external));

        AddCueAtPlayheadCommand = ReactiveCommand.Create(() => { AddCue(SnapTime(_audition.PositionSeconds), null); }, canAct);
        AddCueAtCommand = ReactiveCommand.Create<double>(t => { AddCue(SnapTime(t), null); }, canAct);
        DeleteCueCommand = ReactiveCommand.Create<OrbitCue>(DeleteCue, canAct);
        DeleteSelectedCueCommand = ReactiveCommand.Create(() => { if (SelectedCue != null) DeleteCue(SelectedCue); }, canActOnSelection);
        SelectCueCommand = ReactiveCommand.Create<OrbitCue>(cue => SelectedCue = cue);
        PrelistenCueCommand = ReactiveCommand.Create<OrbitCue>(PrelistenCue);
        // Cue Forge's waveform fires this the instant a drag starts moving, before the cue changes.
        CueDragStartedCommand = ReactiveCommand.Create<OrbitCue>(cue =>
        {
            if (TrackHash is null || !Cues.Contains(cue)) return;
            PushSnapshot();
            _dragStartedCue = cue;
        }, canAct);
        // Fired on release once a waveform moved a cue (or loop edge) in place.
        CueUpdatedCommand = ReactiveCommand.Create<OrbitCue>(OnCueDragged, canAct);
        // <string, Unit>: XAML literals like CommandParameter="-beat" arrive as strings.
        NudgeCueCommand = ReactiveCommand.Create<string>(NudgeCue, canActOnSelection);
        SetSelectedCueColorCommand = ReactiveCommand.Create<string>(SetSelectedCueColor, canAct);
        SetSelectedCueSlotCommand = ReactiveCommand.Create<int>(SetSelectedCueSlot, canAct);
        // Assigned pads remain playable on a protected track; only creating a cue on an empty pad
        // is an edit and is refused inside TriggerPad.
        TriggerPadCommand = ReactiveCommand.Create<HotCuePadInfo>(TriggerPad,
            this.WhenAnyValue(x => x.TrackHash, h => !string.IsNullOrEmpty(h)));
        ClearPadCommand = ReactiveCommand.Create<HotCuePadInfo>(ClearPad, canAct);

        SetLoopInCommand = ReactiveCommand.Create(SetLoopIn, canAct);
        SetLoopOutCommand = ReactiveCommand.Create(SetLoopOut, canAct);
        var hasLoop = this.WhenAnyValue(x => x.HasActiveLoop);
        LoopHalfCommand = ReactiveCommand.Create(() => ScaleLoop(0.5), hasLoop);
        LoopDoubleCommand = ReactiveCommand.Create(() => ScaleLoop(2.0), hasLoop);
        ClearLoopCommand = ReactiveCommand.Create(ClearLoop, hasLoop);
        // Parameter: bar count as an int (x:Int32) or a numeric string (XAML literal).
        SetQuickLoopCommand = ReactiveCommand.Create<object>(param =>
        {
            if (param is int i) SetQuickLoop(i);
            else if (int.TryParse(param?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bars)) SetQuickLoop(bars);
        }, canAct);

        SetDropAtPlayheadCommand = ReactiveCommand.Create(() => SetDropAt(_audition.PositionSeconds, null), canAct);
        SetNumberedDropAtPlayheadCommand = ReactiveCommand.Create<int>(n => SetDropAt(_audition.PositionSeconds, n), canAct);
        ResetGenreRuleCommand = ReactiveCommand.Create(ResetGenreRule, canAct);
        SetDrop1AtCommand = ReactiveCommand.Create<double>(t => SetNumberedDropAt(t, 1), canAct);
        SetDrop2AtCommand = ReactiveCommand.Create<double>(t => SetNumberedDropAt(t, 2), canAct);
        ToggleCountdownBarCommand = ReactiveCommand.Create<object>(param =>
        {
            if (param is int i) ToggleCountdownBar(i);
            else if (int.TryParse(param?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bars)) ToggleCountdownBar(bars);
        }, canAct);

        // Section markers: Intro end / Outro (see SectionMarkers).
        SetIntroEndAtPlayheadCommand = ReactiveCommand.Create(() => { SetSectionMarker(CueRole.IntroEnd, _audition.PositionSeconds); }, canAct);
        SetOutroStartAtPlayheadCommand = ReactiveCommand.Create(() => { SetSectionMarker(CueRole.OutroStart, _audition.PositionSeconds); }, canAct);
        SetIntroEndAtCommand = ReactiveCommand.Create<double>(t => { SetSectionMarker(CueRole.IntroEnd, t); }, canAct);
        SetOutroStartAtCommand = ReactiveCommand.Create<double>(t => { SetSectionMarker(CueRole.OutroStart, t); }, canAct);
        var hasSuggestion = this.WhenAnyValue(x => x.HasSectionSuggestion);
        UseSectionSuggestionCommand = ReactiveCommand.Create(UseSectionSuggestion, canAct.CombineLatest(hasSuggestion, (a, h) => a && h));

        var canUndo = this.WhenAnyValue(x => x.CanUndo).CombineLatest(this.WhenAnyValue(x => x.IsCueSetProtected),
            (undo, protected_) => undo && !protected_);
        var canRedo = this.WhenAnyValue(x => x.CanRedo).CombineLatest(this.WhenAnyValue(x => x.IsCueSetProtected),
            (redo, protected_) => redo && !protected_);
        UndoCommand = ReactiveCommand.Create(Undo, canUndo);
        RedoCommand = ReactiveCommand.Create(Redo, canRedo);
        SaveCommand = ReactiveCommand.CreateFromTask(async () => { await SaveAsync(); }, canSaveOrRevert);
        RevertCommand = ReactiveCommand.CreateFromTask(RevertAsync, canSaveOrRevert);

        var canChangeProtection = this.WhenAnyValue(x => x.TrackHash, x => x.IsLocked,
            (h, locked) => !string.IsNullOrEmpty(h) && !locked);
        LockCueSetCommand = ReactiveCommand.CreateFromTask(LockCueSetAsync,
            canChangeProtection.CombineLatest(this.WhenAnyValue(x => x.IsCueSetProtected), (can, p) => can && !p));
        UnlockCueSetCommand = ReactiveCommand.CreateFromTask(UnlockCueSetAsync,
            canChangeProtection.CombineLatest(this.WhenAnyValue(x => x.IsRegenerationBlocked), (can, p) => can && p));

        Cues.CollectionChanged += OnCuesCollectionChanged;
    }

    // ── Host options ───────────────────────────────────────────────────────

    /// <summary>Shown in the other editor's warnings, e.g. "Cue Forge", "Flow Builder".</summary>
    public string EditorName { get; init; } = "another editor";

    /// <summary>Play the track from a cue right after adding, dragging or dropping it (Flow Builder:
    /// you place cues by ear). Nudges always replay from the cue.</summary>
    public bool AuditionAfterEdits { get; set; }

    /// <summary>Snap a dragged cue on release. Off when the host's waveform already snaps live
    /// (Cue Forge's does, and lets Shift place freely).</summary>
    public bool SnapOnDragRelease { get; set; }

    /// <summary>Asked before Revert throws away unsaved edits; null = no confirmation.</summary>
    public Func<Task<bool>>? ConfirmRevert { get; set; }

    private bool _isLocked;
    /// <summary>Set by the host while it works on the cues itself (e.g. generating): edits are disabled.</summary>
    public bool IsLocked { get => _isLocked; set => this.RaiseAndSetIfChanged(ref _isLocked, value); }

    private bool _isCueSetProtected;
    /// <summary>The user locked this cue set: no edits and no regeneration. Unlike <see cref="IsLocked"/>
    /// this is persisted and survives restarts.</summary>
    public bool IsCueSetProtected
    {
        get => _isCueSetProtected;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isCueSetProtected, value);
            this.RaisePropertyChanged(nameof(CueSetProtectionText));
        }
    }

    private bool _isRegenerationBlocked;
    /// <summary>Generating may not replace the stored cues: a saved transition uses them, or the user locked them.</summary>
    public bool IsRegenerationBlocked
    {
        get => _isRegenerationBlocked;
        private set => this.RaiseAndSetIfChanged(ref _isRegenerationBlocked, value);
    }

    public string CueSetProtectionText
    {
        get
        {
            if (!IsRegenerationBlocked) return string.Empty;
            if (IsCueSetProtected) return "You locked these cues. Editing and regenerating are off until you unlock them.";
            var by = _cueSetProtectionReason == CueSetProtectionRules.SavedSetTransitionReason
                ? "A saved set transition" : "A saved playlist transition";
            return $"{by} uses these cues, so generating can't replace them. You can still edit them.";
        }
    }

    private int _cueSetProtectionRevision;
    private string _cueSetProtectionReason = string.Empty;
    /// <summary>Saves dirty edits, then explicitly locks the stored set. A locked set cannot be
    /// regenerated or saved over until <see cref="UnlockCueSetAsync"/> is called.</summary>
    public ReactiveCommand<Unit, Unit> LockCueSetCommand { get; }
    public ReactiveCommand<Unit, Unit> UnlockCueSetCommand { get; }

    // ── Events ─────────────────────────────────────────────────────────────

    /// <summary>A cue moved (drag or nudge) from one time to another; a host whose mix point sat on
    /// that cue moves it along.</summary>
    public event EventHandler<(double From, double To)>? CueMoved;

    /// <summary>This session wrote its cues to the store.</summary>
    public event EventHandler? Saved;

    /// <summary>The working set was replaced from the store (revert, reload, or another editor saved).</summary>
    public event EventHandler? Reloaded;

    /// <summary>The loop the loop tools were acting on was removed.</summary>
    public event EventHandler? ActiveLoopRemoved;

    /// <summary>Something asked for the selected cue's name box to take focus (F2, menu "Rename").</summary>
    public event EventHandler? RenameRequested;

    // ── Track ──────────────────────────────────────────────────────────────

    private string? _trackHash;
    public string? TrackHash
    {
        get => _trackHash;
        private set
        {
            this.RaiseAndSetIfChanged(ref _trackHash, value);
            this.RaisePropertyChanged(nameof(HasTrack));
            this.RaisePropertyChanged(nameof(IsSaved));
        }
    }

    public bool HasTrack => TrackHash != null;
    public string TrackTitle { get; private set; } = string.Empty;
    public string? FilePath { get; private set; }

    private string? _genre;
    /// <summary>Grid tempo (precise BPM); 0 when unknown.</summary>
    public double Bpm { get; private set; }
    /// <summary>Downbeat offset (seconds) the grid is anchored at.</summary>
    public double GridOffset { get; private set; }
    public double Duration { get; private set; } = 300.0;

    private double BeatSeconds => Bpm > 0 ? 60.0 / Bpm : 0.5;
    private double BarSeconds => BeatSeconds * 4;

    /// <summary>Opens a track for editing: a clean working set from <paramref name="stored"/>, no history.</summary>
    public void Load(CueTrackInfo track, IEnumerable<CuePointEntity> stored, CueSetProtectionInfo? protection = null)
    {
        PendingLoopIn = null;
        SelectedCue = null;
        _dragStartedCue = null;
        PrelisteningCue = null;
        TrackTitle = track.Title;
        FilePath = track.FilePath;
        _genre = track.Genre;
        Bpm = track.Bpm > 0 ? track.Bpm : 0;
        GridOffset = track.Downbeat > 0 ? track.Downbeat : 0;
        Duration = track.Duration > 0 ? track.Duration : 300.0;
        _undoStack.Clear(); _redoStack.Clear();
        UpdateUndoRedoState();
        TrackHash = track.Hash;
        ApplyCueSetProtection(protection ?? CueSetProtectionInfo.Unlocked);
        LoadCuesClean(stored.Select(OrbitCue.FromEntity));
        HasExternalChanges = false;
        RaiseGridChanged();

        var dirtyPeer = _registry.PeersOf(this).FirstOrDefault(p => p.IsDirty);
        SetStatus(dirtyPeer == null ? string.Empty
            : $"This track has unsaved cue edits in {dirtyPeer.EditorName}. They show up here once they're saved there.");
    }

    /// <summary>Closes the track: nothing loaded, nothing to save.</summary>
    public void Unload()
    {
        PendingLoopIn = null;
        SelectedCue = null;
        _dragStartedCue = null;
        PrelisteningCue = null;
        TrackHash = null;
        ApplyCueSetProtection(CueSetProtectionInfo.Unlocked);
        TrackTitle = string.Empty;
        FilePath = null;
        _structurePhrases = Array.Empty<PhraseSegment>();
        _energyCurve = null;
        LoadCuesClean(Array.Empty<OrbitCue>());
        _undoStack.Clear(); _redoStack.Clear();
        UpdateUndoRedoState();
        HasExternalChanges = false;
        SetStatus(string.Empty);
    }

    /// <summary>Reads the persisted protection state for the open track. Hosts that cannot pass it
    /// to <see cref="Load"/> call this straight afterwards.</summary>
    public async Task RefreshCueSetProtectionAsync()
    {
        if (TrackHash is not { } hash) return;
        if (_cueService is not ICueSetProtectionStore store)
        {
            ApplyCueSetProtection(CueSetProtectionInfo.Unlocked);
            return;
        }
        try
        {
            var info = await store.GetCueSetProtectionAsync(hash);
            if (TrackHash == hash) ApplyCueSetProtection(info);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cue editor ({Editor}): couldn't read cue protection for {Hash}", EditorName, hash);
        }
    }

    private void ApplyCueSetProtection(CueSetProtectionInfo info)
    {
        _cueSetProtectionRevision = info.Revision;
        _cueSetProtectionReason = info.Reason ?? string.Empty;
        IsCueSetProtected = info.BlocksEdits;
        IsRegenerationBlocked = info.IsLocked;
        this.RaisePropertyChanged(nameof(CueSetProtectionText));
    }

    /// <summary>The track's length became known later (e.g. from the player).</summary>
    public void UpdateDuration(double seconds)
    {
        if (seconds > 0) Duration = seconds;
    }

    /// <summary>The beat grid was corrected (downbeat moved / slipped): snapping and bar maths follow it.
    /// Cues stay where they are.</summary>
    public void UpdateGrid(double downbeat)
    {
        GridOffset = Math.Max(0, downbeat);
        RaiseGridChanged();
    }

    /// <summary>The tempo was corrected too.</summary>
    internal void UpdateGrid(double downbeat, double bpm)
    {
        if (bpm > 0) Bpm = bpm;
        UpdateGrid(downbeat);
    }

    /// <summary>Undo steps there are now.</summary>
    internal int UndoDepth => _undoStack.Count;

    private void RaiseGridChanged()
    {
        this.RaisePropertyChanged(nameof(Bpm));
        this.RaisePropertyChanged(nameof(GridOffset));
        this.RaisePropertyChanged(nameof(Duration));
        // A new track can fall under another genre's rules.
        _ruleGenreOptions = null;
        this.RaisePropertyChanged(nameof(Genre));
        this.RaisePropertyChanged(nameof(RuleGenreOptions));
        OnTemplateChanged();
        this.RaisePropertyChanged(nameof(SelectedCuePositionDisplay));
        RefreshSections();
    }

    // ── Cues ───────────────────────────────────────────────────────────────

    /// <summary>Time-ordered working set. Edited in place; <see cref="OrbitCue"/> raises change notifications.</summary>
    public ObservableCollection<OrbitCue> Cues { get; } = new();

    public bool HasCues => Cues.Count > 0;

    private int _cueRevision;
    /// <summary>Bumped on every change to the set or to any cue in it, so views redraw.</summary>
    public int CueRevision { get => _cueRevision; private set => this.RaiseAndSetIfChanged(ref _cueRevision, value); }

    private bool _loadingClean;

    private void OnCuesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Track in-place edits (rename, recolour, drag) so pads and views stay current.
        var now = new HashSet<OrbitCue>(Cues);
        foreach (var gone in _trackedCues.Where(c => !now.Contains(c)).ToList())
        {
            gone.PropertyChanged -= OnCuePropertyChanged;
            _trackedCues.Remove(gone);
        }
        foreach (var added in now.Where(c => !_trackedCues.Contains(c)))
        {
            added.PropertyChanged += OnCuePropertyChanged;
            _trackedCues.Add(added);
        }
        if (_loadingClean) return;
        if (SelectedCue != null && !now.Contains(SelectedCue)) SelectedCue = null;
        AfterSetChanged();
    }

    private void AfterSetChanged()
    {
        RefreshHotCuePads();
        this.RaisePropertyChanged(nameof(HasCues));
        this.RaisePropertyChanged(nameof(ActiveLoop));
        this.RaisePropertyChanged(nameof(HasActiveLoop));
        this.RaisePropertyChanged(nameof(ActiveLoopDisplay));
        RefreshSections();
        CueRevision++;
    }

    private void OnCuePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OrbitCue.Timestamp) or nameof(OrbitCue.Role) or nameof(OrbitCue.IsLoop))
            RefreshSections();
        CueRevision++;
        if (e.PropertyName is nameof(OrbitCue.Name) or nameof(OrbitCue.Color) or nameof(OrbitCue.SlotIndex)
            or nameof(OrbitCue.Timestamp) or nameof(OrbitCue.Role) or nameof(OrbitCue.IsLoop) or nameof(OrbitCue.NeedsCheck) or nameof(OrbitCue.Confidence))
            RefreshHotCuePads();
        if (e.PropertyName is nameof(OrbitCue.Timestamp) or nameof(OrbitCue.LoopEndSeconds) or nameof(OrbitCue.IsLoop))
            this.RaisePropertyChanged(nameof(ActiveLoopDisplay));
        if (ReferenceEquals(sender, SelectedCue)) RaiseSelectionDerived();
    }

    /// <summary>Replaces the working set without marking it dirty (load / revert / reload).</summary>
    private void LoadCuesClean(IEnumerable<OrbitCue> cues)
    {
        _loadingClean = true;
        try
        {
            Cues.Clear();
            foreach (var c in cues.OrderBy(c => c.Timestamp)) Cues.Add(c);
        }
        finally { _loadingClean = false; }
        if (SelectedCue != null && !Cues.Contains(SelectedCue)) SelectedCue = null;
        AfterSetChanged();
        IsDirty = false;
        RefreshBaseline();
    }

    /// <summary>Shows another session's working cues of the same track, saved or not. Nothing here to save or undo:
    /// that session owns the edits.</summary>
    internal void MirrorFrom(CueEditorSession source)
    {
        var selected = SelectedCue;
        LoadCuesClean(source.Cues.Select(c => c.Clone()));
        if (selected != null)
            SelectedCue = Cues.FirstOrDefault(c => c.IsLoop == selected.IsLoop && Math.Abs(c.Timestamp - selected.Timestamp) < 0.001 && c.Name == selected.Name);
    }

    /// <summary>Takes over edits made in a mirror of this session, as one undoable step.</summary>
    internal void AdoptEdits(CueEditorSession mirror, string status)
    {
        PushSnapshot();
        ReplaceCues(mirror.Cues.Select(c => c.Clone()).ToList());
        Changed(status);
    }

    private void ReplaceCues(IReadOnlyList<OrbitCue> cues)
    {
        // Keep the selection only when the same cue object survives the replace. Otherwise drop it,
        // so "Clear all cues" (or a regenerate that removed the cue) can't leave a ghost selection
        // that hides the AUTO-GENERATE panel. Mirrors LoadCuesClean. Before the list empties: a list
        // on screen can't look up a selected row that is already gone.
        if (SelectedCue != null && !cues.Contains(SelectedCue)) SelectedCue = null;
        var selected = SelectedCue;
        Cues.Clear();
        foreach (var c in cues) Cues.Add(c);
        SelectedCue = selected;
        RefreshBaseline();
    }

    private void InsertCueSorted(OrbitCue cue)
    {
        int idx = Cues.Count(c => c.Timestamp <= cue.Timestamp);
        Cues.Insert(idx, cue);
    }

    /// <summary>Keeps the list in time order after a drag/nudge moved a cue past a neighbour.</summary>
    private void ResortCues()
    {
        for (int i = 0; i < Cues.Count; i++)
        {
            int target = i;
            for (int j = i + 1; j < Cues.Count; j++)
                if (Cues[j].Timestamp < Cues[target].Timestamp) target = j;
            if (target != i) Cues.Move(target, i);
        }
    }

    private void RefreshBaseline() =>
        _baseline = Cues.ToDictionary(c => c, c => (c.Timestamp, c.LoopEndSeconds, c.Source));

    // ── Snap ───────────────────────────────────────────────────────────────

    private bool _snapToGrid = true;
    public bool SnapToGrid { get => _snapToGrid; set => this.RaiseAndSetIfChanged(ref _snapToGrid, value); }

    public static IReadOnlyList<string> SnapResolutions => CueForgeGrid.SnapResolutions;

    private string _snapResolution = "Beat";
    public string SnapResolution
    {
        get => _snapResolution;
        set
        {
            if (!CueForgeGrid.SnapResolutions.Contains(value)) value = "Beat";
            this.RaiseAndSetIfChanged(ref _snapResolution, value);
            this.RaisePropertyChanged(nameof(SnapBeats));
        }
    }

    public int SnapBeats => CueForgeGrid.ResolutionBeats(SnapResolution);

    /// <summary>Applies the current snap setting (grid anchored at the downbeat, precise BPM).</summary>
    public double SnapTime(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, Duration);
        if (!SnapToGrid) return seconds;
        return Math.Clamp(CueForgeGrid.Snap(seconds, Bpm, GridOffset, SnapBeats), 0, Duration);
    }

    // ── Selection & inspector ──────────────────────────────────────────────

    private OrbitCue? _selectedCue;
    public OrbitCue? SelectedCue
    {
        get => _selectedCue;
        set
        {
            if (ReferenceEquals(_selectedCue, value)) return;
            this.RaiseAndSetIfChanged(ref _selectedCue, value);
            _editingCueName = value?.Name ?? "";
            this.RaisePropertyChanged(nameof(EditingCueName));
            RaiseSelectionDerived();
            foreach (var pad in HotCuePads.Concat(LooseCues)) pad.IsSelected = pad.Cue != null && ReferenceEquals(pad.Cue, value);
        }
    }

    private void RaiseSelectionDerived()
    {
        this.RaisePropertyChanged(nameof(HasSelectedCue));
        this.RaisePropertyChanged(nameof(IsSelectedCueLoop));
        this.RaisePropertyChanged(nameof(IsSelectedCuePoint));
        this.RaisePropertyChanged(nameof(SelectedCueRole));
        this.RaisePropertyChanged(nameof(SelectedCueSlot));
        this.RaisePropertyChanged(nameof(SelectedCuePositionDisplay));
        this.RaisePropertyChanged(nameof(SelectedCueDetail));
        this.RaisePropertyChanged(nameof(SelectedCueConfidence));
        this.RaisePropertyChanged(nameof(IsSelectedCueAuto));
        this.RaisePropertyChanged(nameof(ActiveLoop));
        this.RaisePropertyChanged(nameof(HasActiveLoop));
        this.RaisePropertyChanged(nameof(ActiveLoopDisplay));
    }

    public bool HasSelectedCue => SelectedCue != null;
    public bool IsSelectedCueLoop => SelectedCue?.IsLoop == true;
    public bool IsSelectedCuePoint => SelectedCue is { IsLoop: false };
    public bool IsSelectedCueAuto => SelectedCue?.Source == CueSource.Auto;
    public double SelectedCueConfidence => SelectedCue?.Confidence ?? 0;

    public string SelectedCuePositionDisplay => SelectedCue == null ? ""
        : $"{CueForgeGrid.FormatTime(SelectedCue.Timestamp)}  ·  {CueForgeGrid.FormatBarBeat(SelectedCue.Timestamp, Bpm, GridOffset)}";

    public string SelectedCueDetail => SelectedCue switch
    {
        null => "",
        { IsLoop: true } l => $"Loop · {FormatLoopLength(l.Timestamp, l.LoopEndSeconds)}",
        { Source: CueSource.Auto } a => $"Auto-generated · {(int)Math.Round(a.Confidence * 100)}% confidence",
        _ => "Your cue",
    };

    private string _editingCueName = "";
    /// <summary>Text in a name box. Applied by <see cref="CommitCueName"/> (Enter / focus out),
    /// thrown away by <see cref="RevertCueName"/> (Esc).</summary>
    public string EditingCueName { get => _editingCueName; set => this.RaiseAndSetIfChanged(ref _editingCueName, value ?? ""); }

    public void CommitCueName()
    {
        var cue = SelectedCue;
        if (cue == null || TrackHash is null) return;
        var name = EditingCueName.Trim();
        if (name.Length == 0) { RevertCueName(); return; }
        if (name == cue.Name) return;
        PushSnapshot();
        cue.Name = name;
        FieldEdited(cue, $"Renamed to \"{name}\"");
    }

    public void RevertCueName() => EditingCueName = SelectedCue?.Name ?? "";

    public void RequestRename(OrbitCue cue)
    {
        SelectedCue = cue;
        RenameRequested?.Invoke(this, EventArgs.Empty);
    }

    public CueRole SelectedCueRole
    {
        get => SelectedCue?.Role ?? CueRole.Custom;
        set { if (SelectedCue != null && SelectedCue.Role != value) SetSelectedCueRole(value); }
    }

    public CueSlotOption? SelectedCueSlot
    {
        get => SelectedCue == null ? null : CueSlotOptions.FirstOrDefault(o => o.Value == Math.Clamp(SelectedCue.SlotIndex, -1, 7));
        set { if (value != null && SelectedCue != null && SelectedCue.SlotIndex != value.Value) SetSelectedCueSlot(value.Value); }
    }

    // ── Option lists ───────────────────────────────────────────────────────

    public static IReadOnlyList<CueRole> CueRoleOptions { get; } = Enum.GetValues<CueRole>();

    /// <summary>Rekordbox hot cue palette (cue data written to the export, not UI chrome).</summary>
    public static IReadOnlyList<string> CueColorSwatches => SLSKDONET.Services.Rekordbox.RekordboxCueColors.HotCueSwatches;

    public static IReadOnlyList<CueSlotOption> CueSlotOptions { get; } =
        Enumerable.Range(0, 8).Select(i => new CueSlotOption($"Hot cue {(char)('A' + i)}", i))
            .Append(new CueSlotOption("Memory cue", -1))
            .ToList();

    /// <summary>Rekordbox colour for a structural role (used when cues are generated).</summary>
    public static string RekordboxColorForRole(CueRole role) => SLSKDONET.Services.Rekordbox.RekordboxCueColors.HexForRole(role);

    // ── Save state ─────────────────────────────────────────────────────────

    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isDirty, value);
            this.RaisePropertyChanged(nameof(IsSaved));
        }
    }

    /// <summary>Track loaded and nothing unsaved — drives a quiet "Saved" indicator.</summary>
    public bool IsSaved => HasTrack && !IsDirty;

    private bool _hasExternalChanges;
    /// <summary>Another editor saved this track while this one had unsaved edits.</summary>
    public bool HasExternalChanges { get => _hasExternalChanges; private set => this.RaiseAndSetIfChanged(ref _hasExternalChanges, value); }

    private bool _canUndo, _canRedo;
    public bool CanUndo { get => _canUndo; private set => this.RaiseAndSetIfChanged(ref _canUndo, value); }
    public bool CanRedo { get => _canRedo; private set => this.RaiseAndSetIfChanged(ref _canRedo, value); }

    private string _statusText = "";
    /// <summary>Last edit / save result or hint. <see cref="IsStatusError"/> marks failures.</summary>
    public string StatusText { get => _statusText; private set => this.RaiseAndSetIfChanged(ref _statusText, value); }

    private bool _isStatusError;
    public bool IsStatusError { get => _isStatusError; private set => this.RaiseAndSetIfChanged(ref _isStatusError, value); }

    public void SetStatus(string message, bool isError = false)
    {
        IsStatusError = isError;
        StatusText = message;
    }

    // ── Hot cue pads ───────────────────────────────────────────────────────

    public IReadOnlyList<HotCuePadInfo> HotCuePads { get; } =
        Enumerable.Range(0, 8).Select(i => new HotCuePadInfo { Slot = i, PadLabel = ((char)('A' + i)).ToString() }).ToList();

    /// <summary>The cues and loops without a pad, in the order they play.</summary>
    public IReadOnlyList<HotCuePadInfo> LooseCues { get; private set; } = [];
    public bool HasLooseCues => LooseCues.Count > 0;

    private void RefreshLooseCues()
    {
        var cues = Cues.Where(c => c.SlotIndex is < 0 or > 7).OrderBy(c => c.Timestamp).ToList();
        if (!cues.SequenceEqual(LooseCues.Select(l => l.Cue)))
        {
            // The same cues keep their button, so one you are clicking isn't replaced under the pointer.
            LooseCues = cues.Select(c => LooseCues.FirstOrDefault(l => ReferenceEquals(l.Cue, c)) ?? new HotCuePadInfo { Slot = -1 }).ToList();
            this.RaisePropertyChanged(nameof(LooseCues));
            this.RaisePropertyChanged(nameof(HasLooseCues));
        }
        foreach (var (loose, cue) in LooseCues.Zip(cues))
        {
            loose.Assign(cue);
            loose.IsSelected = ReferenceEquals(cue, SelectedCue);
        }
    }

    /// <summary>Whether a cue needs a look can change without the cue itself changing.</summary>
    internal void RefreshCueStrip() => RefreshHotCuePads();

    private void RefreshHotCuePads()
    {
        RefreshLooseCues();
        foreach (var pad in HotCuePads)
        {
            var cue = Cues.FirstOrDefault(c => c.SlotIndex == pad.Slot);
            pad.Assign(cue);
            pad.IsSelected = cue != null && ReferenceEquals(cue, SelectedCue);
        }
        this.RaisePropertyChanged(nameof(MemoryCueCount));
        this.RaisePropertyChanged(nameof(CueCountDisplay));
    }

    public int MemoryCueCount => Cues.Count(c => !c.IsLoop && c.SlotIndex < 0);

    public string CueCountDisplay
    {
        get
        {
            int hot = Cues.Count(c => !c.IsLoop && c.SlotIndex >= 0);
            int loops = Cues.Count(c => c.IsLoop);
            return $"{hot} hot · {MemoryCueCount} memory · {loops} loop{(loops == 1 ? "" : "s")}";
        }
    }

    // ── Loops ──────────────────────────────────────────────────────────────

    private double? _pendingLoopIn;
    /// <summary>Loop IN set with the IN button, waiting for OUT.</summary>
    public double? PendingLoopIn
    {
        get => _pendingLoopIn;
        private set
        {
            this.RaiseAndSetIfChanged(ref _pendingLoopIn, value);
            this.RaisePropertyChanged(nameof(ActiveLoopDisplay));
        }
    }

    /// <summary>The loop the loop tools act on: the selected loop, else the most recent one.</summary>
    public OrbitCue? ActiveLoop => SelectedCue is { IsLoop: true } l ? l : Cues.LastOrDefault(c => c.IsLoop);
    public bool HasActiveLoop => ActiveLoop != null;

    public string ActiveLoopDisplay => PendingLoopIn is { } inAt
        ? $"IN {CueForgeGrid.FormatTime(inAt)} — press OUT"
        : ActiveLoop is { } l ? $"{FormatLoopLength(l.Timestamp, l.LoopEndSeconds)} at {CueForgeGrid.FormatTime(l.Timestamp)}"
        : "No loop";

    // ── Drop cue template ──────────────────────────────────────────────────

    public static IReadOnlyList<string> DropCountdownModes => DropCountdownCues.Modes;

    /// <summary>App-wide drop cue template (see <see cref="CueTemplateSettings"/>).</summary>
    public string DropCountdownMode
    {
        get => _registry.Templates.Mode;
        set => _registry.Templates.SetMode(value);
    }

    /// <summary>Bars before the drop for the Custom template, e.g. "32,16,8".</summary>
    public string CustomCountdownBars
    {
        get => _registry.Templates.CustomBars;
        set => _registry.Templates.SetCustomBars(value);
    }

    public bool IsCustomTemplate => DropCountdownMode == DropCountdownCues.Custom;

    /// <summary>App-wide: countdown cues are memory cues instead of taking pads A B / D E.</summary>
    public bool CountdownsAsMemoryCues
    {
        get => _registry.Templates.CountdownsAsMemoryCues;
        set => _registry.Templates.SetCountdownsAsMemoryCues(value);
    }

    private bool MemoryCountdowns => _registry.Templates.CountdownsAsMemoryCues;

    public const string CustomOutPreset = "Custom";
    public static IReadOnlyList<string> OutBarsPresets { get; } = new[] { "+16 bars", "+32 bars", "+48 bars", "+64 bars", CustomOutPreset };

    private bool _customOutSelected;

    /// <summary>Bars after the last drop where [OUT] is placed (default 32).</summary>
    public int OutBarsAfterLastDrop => _registry.Templates.ResolveOutBars(RuleGenre);

    /// <summary>Selected [OUT] offset preset in the DROP RULES bar.</summary>
    public string SelectedOutBarsPreset
    {
        get
        {
            if (_customOutSelected) return CustomOutPreset;
            return OutBarsAfterLastDrop switch
            {
                16 => "+16 bars",
                32 => "+32 bars",
                48 => "+48 bars",
                64 => "+64 bars",
                _ => CustomOutPreset,
            };
        }
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (value == CustomOutPreset)
            {
                if (_customOutSelected) return;
                _customOutSelected = true;
                this.RaisePropertyChanged(nameof(SelectedOutBarsPreset));
                this.RaisePropertyChanged(nameof(IsCustomOutBars));
                return;
            }
            int? parsed = value switch
            {
                "+16 bars" => 16,
                "+32 bars" => 32,
                "+48 bars" => 48,
                "+64 bars" => 64,
                _ => null,
            };
            if (parsed is not { } bars) return;
            _customOutSelected = false;
            ApplyOutBarsChange(bars);
        }
    }

    public bool IsCustomOutBars => _customOutSelected || !DropCountdownCues.OutBarsPresets.Contains(OutBarsAfterLastDrop);

    /// <summary>Text backing the Custom [OUT] offset box (bars after the last drop).</summary>
    public string CustomOutBars
    {
        get => OutBarsAfterLastDrop.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse((value ?? "").Trim().TrimStart('+'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bars)
                && bars is >= 4 and <= 128)
            {
                _customOutSelected = !DropCountdownCues.OutBarsPresets.Contains(bars);
                ApplyOutBarsChange(bars);
            }
        }
    }

    /// <summary>Optional comma-separated bar offsets after each drop placed as memory cues (e.g. "16,32").</summary>
    public string PostDropBars
    {
        get => _registry.Templates.ResolvePostDropText(RuleGenre);
        set
        {
            string normalized = (value ?? "").Trim();
            if (normalized == PostDropBars) return;
            double? outBefore = OutBefore();
            if (IsGenreRule) EditGenreRule(rule => rule with { After = GenreDropRules.Bars(normalized) ?? GenreDropRules.None });
            else _registry.Templates.SetPostDropBars(normalized);
            RefreshOpenDropsForRuleChange(outBefore);
        }
    }

    private IReadOnlyList<int> PostDropBarsList => _registry.Templates.ResolvePostDropBars(RuleGenre);

    private void ApplyOutBarsChange(int bars)
    {
        double? outBefore = OutBefore();
        bool changed = bars != OutBarsAfterLastDrop;
        if (changed && IsGenreRule) EditGenreRule(rule => rule with { OutBars = bars });
        else if (changed) _registry.Templates.SetOutBarsAfterLastDrop(bars);
        this.RaisePropertyChanged(nameof(OutBarsAfterLastDrop));
        this.RaisePropertyChanged(nameof(SelectedOutBarsPreset));
        this.RaisePropertyChanged(nameof(IsCustomOutBars));
        this.RaisePropertyChanged(nameof(CustomOutBars));
        this.RaisePropertyChanged(nameof(DropRulesSummary));
        if (changed)
            RefreshOpenDropsForRuleChange(outBefore);
    }

    private void RefreshOpenDropsForRuleChange(double? outBefore)
    {
        if (TrackHash != null && Cues.Any(c => !c.IsLoop && c.Role == CueRole.Drop))
        {
            PushSnapshot();
            ReplaceCues(DropCountdownCues.Refresh(Cues, CountdownBars, Bpm, GridOffset, Duration, outBefore,
                MemoryCountdowns, OutBarsAfterLastDrop, PostDropBarsList));
            Changed($"Updated drop rules ({DropRulesSummary})");
        }
        else if (TrackHash != null)
        {
            RefreshSections();
        }
    }

    private IReadOnlyList<int> CountdownBars => _registry.Templates.ResolveBars(RuleGenre, Bpm);

    // ── Drop rules per genre ───────────────────────────────────────────────

    /// <summary>The open track's genre, as the drop rules see it; null when unknown.</summary>
    public string? Genre => _genre;

    /// <summary>The genre whose drop rule applies: the one picked for this set, else the track's own.</summary>
    private string? RuleGenre => PickedRuleGenre ?? _genre;
    private string RuleGenreKey => GenreDropRules.KeyFor(RuleGenre);

    /// <summary>True on Auto: changing the rules changes them for this genre only.</summary>
    public bool IsGenreRule => _registry.Templates.IsAuto;

    /// <summary>True when you changed the rule of the genre in use; "Reset" puts the built-in one back.</summary>
    public bool HasOwnGenreRule => IsGenreRule && !_registry.Templates.GenreRule(RuleGenreKey).IsEmpty;

    /// <summary>First the track's own genre, then every genre that can have its own rule.</summary>
    public IReadOnlyList<string> RuleGenreOptions =>
        _ruleGenreOptions ??= new[] { TrackGenreOption }.Concat(GenreDropRules.Genres).ToList();
    private IReadOnlyList<string>? _ruleGenreOptions;

    private string TrackGenreOption => $"Track: {(string.IsNullOrWhiteSpace(_genre) ? "unknown" : GenreDropRules.KeyFor(_genre))}";

    /// <summary>Whose rules to use. A genre picked here stays picked for the next tracks too.</summary>
    public string SelectedRuleGenre
    {
        get => _registry.Templates.SetGenre ?? TrackGenreOption;
        set
        {
            if (string.IsNullOrEmpty(value) || value == SelectedRuleGenre) return; // a list being rebuilt clears its choice
            double? outBefore = OutBefore();
            _registry.Templates.SetGenre = GenreDropRules.Genres.Contains(value) ? value : null;
            RefreshOpenDropsForRuleChange(outBefore);
        }
    }

    /// <summary>The genre picked for this set, also for automatic generation; null follows the track.</summary>
    internal string? PickedRuleGenre => IsGenreRule ? _registry.Templates.SetGenre : null;

    public ReactiveCommand<Unit, Unit> ResetGenreRuleCommand { get; }

    private void ResetGenreRule()
    {
        if (!HasOwnGenreRule) return;
        double? outBefore = OutBefore();
        _registry.Templates.SetGenreRule(RuleGenreKey, new GenreDropRule());
        RefreshOpenDropsForRuleChange(outBefore);
    }

    private void EditGenreRule(Func<GenreDropRule, GenreDropRule> edit) =>
        _registry.Templates.SetGenreRule(RuleGenreKey, edit(_registry.Templates.GenreRule(RuleGenreKey)));

    /// <summary>True when the active drop-countdown template includes this bar offset before a drop.</summary>
    public bool HasBar64 => CountdownBars.Contains(64);
    public bool HasBar32 => CountdownBars.Contains(32);
    public bool HasBar16 => CountdownBars.Contains(16);
    public bool HasBar8 => CountdownBars.Contains(8);
    public bool HasBar4 => CountdownBars.Contains(4);

    /// <summary>Plain-English preview of what pressing D (Drop) places with the active template.</summary>
    public string DropRulesSummary
    {
        get
        {
            var bars = CountdownBars;
            var post = PostDropBarsList;
            string where = CountdownsAsMemoryCues ? "memory" : "pads";
            string who = IsGenreRule && TrackHash != null ? RuleGenreKey : "Every genre";
            string core = bars.Count == 0
                ? $"{who}: [DROP]"
                : $"{who}: {string.Join(" ", bars.Select(b => $"−{b}"))} ({where}) → [DROP]";
            if (post.Count > 0)
                core += $" → {string.Join(" ", post.Select(b => $"+{b}"))} (memory)";
            return $"{core} · [OUT] +{OutBarsAfterLastDrop}";
        }
    }

    public ReactiveCommand<object, Unit> ToggleCountdownBarCommand { get; }

    private void ToggleCountdownBar(int bar)
    {
        if (bar is <= 0 or > 128) return;
        var current = CountdownBars.ToHashSet();
        if (!current.Add(bar)) current.Remove(bar);

        if (IsGenreRule)
        {
            EditGenreRule(rule => rule with { Before = current.Count == 0 ? GenreDropRules.None : string.Join(",", current.OrderByDescending(x => x)) });
        }
        else if (current.Count == 0)
        {
            _registry.Templates.SetMode(DropCountdownCues.Off);
        }
        else
        {
            var sorted = string.Join(",", current.OrderByDescending(x => x));
            _registry.Templates.SetCustomBars(sorted);
            _registry.Templates.SetMode(DropCountdownCues.Custom);
        }

        // If the open track already has drops, refresh their countdowns live (undoable).
        if (TrackHash != null && Cues.Any(c => !c.IsLoop && c.Role == CueRole.Drop))
        {
            PushSnapshot();
            ReplaceCues(DropCountdownCues.Refresh(Cues, CountdownBars, Bpm, GridOffset, Duration, OutBefore(),
                MemoryCountdowns, OutBarsAfterLastDrop, PostDropBarsList));
            Changed($"Updated drop countdowns ({DropRulesSummary})");
        }
    }

    internal void OnTemplateChanged()
    {
        this.RaisePropertyChanged(nameof(DropCountdownMode));
        this.RaisePropertyChanged(nameof(CustomCountdownBars));
        this.RaisePropertyChanged(nameof(IsCustomTemplate));
        this.RaisePropertyChanged(nameof(CountdownsAsMemoryCues));
        this.RaisePropertyChanged(nameof(OutBarsAfterLastDrop));
        this.RaisePropertyChanged(nameof(SelectedOutBarsPreset));
        this.RaisePropertyChanged(nameof(IsCustomOutBars));
        this.RaisePropertyChanged(nameof(CustomOutBars));
        this.RaisePropertyChanged(nameof(PostDropBars));
        this.RaisePropertyChanged(nameof(IsGenreRule));
        this.RaisePropertyChanged(nameof(HasOwnGenreRule));
        this.RaisePropertyChanged(nameof(SelectedRuleGenre));
        this.RaisePropertyChanged(nameof(HasBar64));
        this.RaisePropertyChanged(nameof(HasBar32));
        this.RaisePropertyChanged(nameof(HasBar16));
        this.RaisePropertyChanged(nameof(HasBar8));
        this.RaisePropertyChanged(nameof(HasBar4));
        this.RaisePropertyChanged(nameof(DropRulesSummary));
    }

    // ── Commands ───────────────────────────────────────────────────────────

    public ReactiveCommand<Unit, Unit> AddCueAtPlayheadCommand { get; }
    /// <summary>Waveform right-click "Add cue here" (seconds; snapped).</summary>
    public ReactiveCommand<double, Unit> AddCueAtCommand { get; }
    public ReactiveCommand<OrbitCue, Unit> DeleteCueCommand { get; }
    public ReactiveCommand<Unit, Unit> DeleteSelectedCueCommand { get; }
    public ReactiveCommand<OrbitCue, Unit> SelectCueCommand { get; }
    /// <summary>Click on a cue flag / chip: select + play from the cue; again = stop.</summary>
    public ReactiveCommand<OrbitCue, Unit> PrelistenCueCommand { get; }
    public ReactiveCommand<OrbitCue, Unit> CueDragStartedCommand { get; }
    public ReactiveCommand<OrbitCue, Unit> CueUpdatedCommand { get; }
    /// <summary>"-beat"/"+beat" (or "-1"/"1"), "-bar"/"+bar", "-fine"/"+fine" (10 ms).</summary>
    public ReactiveCommand<string, Unit> NudgeCueCommand { get; }
    public ReactiveCommand<string, Unit> SetSelectedCueColorCommand { get; }
    public ReactiveCommand<int, Unit> SetSelectedCueSlotCommand { get; }
    /// <summary>Pad click: assigned → jump there and play; empty → set a hot cue at the playhead.</summary>
    public ReactiveCommand<HotCuePadInfo, Unit> TriggerPadCommand { get; }
    /// <summary>Pad menu "Clear pad": the cue stays, as a memory cue.</summary>
    public ReactiveCommand<HotCuePadInfo, Unit> ClearPadCommand { get; }
    public ReactiveCommand<Unit, Unit> SetLoopInCommand { get; }
    public ReactiveCommand<Unit, Unit> SetLoopOutCommand { get; }
    public ReactiveCommand<Unit, Unit> LoopHalfCommand { get; }
    public ReactiveCommand<Unit, Unit> LoopDoubleCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearLoopCommand { get; }
    /// <summary>1/2/4/8/16-bar loop: resizes the selected loop, otherwise starts a memory loop at the
    /// selected cue (or the snapped playhead).</summary>
    public ReactiveCommand<object, Unit> SetQuickLoopCommand { get; }
    /// <summary>Drop button / key D: a drop at the playhead.</summary>
    public ReactiveCommand<Unit, Unit> SetDropAtPlayheadCommand { get; }
    /// <summary>Drop 1 / Drop 2 at the playhead.</summary>
    public ReactiveCommand<int, Unit> SetNumberedDropAtPlayheadCommand { get; }

    /// <summary>Waveform right-click "Set Drop 1 here" / "Set Drop 2 here" (seconds). The other drop stays.</summary>
    public ReactiveCommand<double, Unit> SetDrop1AtCommand { get; }
    public ReactiveCommand<double, Unit> SetDrop2AtCommand { get; }
    /// <summary>Sets Drop 1 or Drop 2 at a time; the other one stays where it is.</summary>
    public void SetNumberedDropAt(double seconds, int number) => SetDropAt(seconds, number);
    /// <summary>"Intro end here" / "Outro here" at the playhead (snapped to the bar).</summary>
    public ReactiveCommand<Unit, Unit> SetIntroEndAtPlayheadCommand { get; }
    public ReactiveCommand<Unit, Unit> SetOutroStartAtPlayheadCommand { get; }
    /// <summary>Waveform right-click "Intro ends here" / "Outro starts here" (seconds).</summary>
    public ReactiveCommand<double, Unit> SetIntroEndAtCommand { get; }
    public ReactiveCommand<double, Unit> SetOutroStartAtCommand { get; }
    /// <summary>Places the suggested section markers that are still missing (one undo step).</summary>
    public ReactiveCommand<Unit, Unit> UseSectionSuggestionCommand { get; }
    public ReactiveCommand<Unit, Unit> UndoCommand { get; }
    public ReactiveCommand<Unit, Unit> RedoCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }
    public ReactiveCommand<Unit, Unit> RevertCommand { get; }

    // ── Edits ──────────────────────────────────────────────────────────────

    /// <summary>Adds a cue at <paramref name="seconds"/> (already snapped) and selects it. Takes
    /// <paramref name="slot"/> or the next free pad (a memory cue when all eight are taken).</summary>
    private OrbitCue? AddCue(double seconds, int? slot)
    {
        if (TrackHash is null) return null;
        PushSnapshot();
        int nextSlot = slot ?? Enumerable.Range(0, 8).Cast<int?>()
            .FirstOrDefault(i => Cues.All(c => c.IsLoop || c.SlotIndex != i)) ?? -1;
        var cue = new OrbitCue
        {
            Timestamp = Math.Clamp(seconds, 0, Duration),
            Name = nextSlot >= 0 ? $"Cue {(char)('A' + nextSlot)}" : $"Memory {MemoryCueCount + 1}",
            Color = nextSlot >= 0 ? CueColorSwatches[nextSlot % CueColorSwatches.Count] : SLSKDONET.Services.Rekordbox.RekordboxCueColors.DefaultHotCueHex,
            Source = CueSource.User,
            Role = CueRole.Custom,
            SlotIndex = nextSlot,
            Confidence = 1.0,
        };
        InsertCueSorted(cue);
        SelectedCue = cue;
        Changed($"Added {cue.Name} at {CueForgeGrid.FormatTime(cue.Timestamp)}");
        if (AuditionAfterEdits) AuditionAt(cue.Timestamp);
        return cue;
    }

    public const string VocalInName = "[VOX IN]";
    public const string VocalOutName = "[VOX OUT]";

    /// <summary>
    /// Memory cues where each vocal part starts and ends, so you (and the CDJ) see the singing coming. With Snap
    /// on they sit on the beat just outside the voice. Running it again replaces the earlier ones; every other
    /// cue stays. One undo step. Returns how many parts were marked.
    /// </summary>
    public int MarkVocalParts(IReadOnlyList<Engine.Analysis.VocalSection> parts)
    {
        if (TrackHash is null || parts.Count == 0) return 0;
        PushSnapshot();
        ReplaceCues(Cues.Where(c => c.IsLoop || c.Name is not (VocalInName or VocalOutName)).ToList());
        double beat = SnapToGrid && Bpm > 0 ? 60.0 / Bpm : 0;
        // 0.02: a voice that starts exactly on the beat isn't pushed a whole beat away by rounding.
        double Outside(double t, bool after) => beat <= 0 ? t
            : GridOffset + beat * (after ? Math.Ceiling((t - GridOffset) / beat - 0.02) : Math.Floor((t - GridOffset) / beat + 0.02));
        foreach (var part in parts)
        {
            InsertCueSorted(VocalCue(Outside(part.Start, after: false), VocalInName));
            // A part that runs to the end of the track has no "out" to mix from.
            if (part.End < Duration - 1) InsertCueSorted(VocalCue(Outside(part.End, after: true), VocalOutName));
        }
        Changed($"Marked {parts.Count} vocal {(parts.Count == 1 ? "part" : "parts")} with memory cues. Ctrl+Z to undo.");
        return parts.Count;
    }

    /// <summary>A memory cue on a lyric line, named after its words. The other cues stay.</summary>
    public OrbitCue? AddLyricCue(double seconds, string text)
    {
        if (TrackHash is null) return null;
        text = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > MaxLyricCueName) text = text[..MaxLyricCueName].TrimEnd() + "…";
        PushSnapshot();
        var cue = VocalCue(SnapTime(seconds), text.Length == 0 ? $"Memory {MemoryCueCount + 1}" : text);
        InsertCueSorted(cue);
        SelectedCue = cue;
        Changed($"Added \"{cue.Name}\" at {CueForgeGrid.FormatTime(cue.Timestamp)}");
        return cue;
    }

    private const int MaxLyricCueName = 32;

    private OrbitCue VocalCue(double seconds, string name) => new()
    {
        Timestamp = Math.Clamp(seconds, 0, Duration),
        Name = name,
        Color = RekordboxColorForRole(CueRole.Vocals),
        Role = CueRole.Vocals,
        Source = CueSource.User,
        SlotIndex = -1, // memory cue: never takes a hot cue pad
        Confidence = 1.0,
    };

    // A single delete is undoable, so no confirm dialog — the status line points at Ctrl+Z instead.
    private void DeleteCue(OrbitCue? cue)
    {
        if (TrackHash is null || cue == null || !Cues.Contains(cue)) return;
        bool wasActiveLoop = cue.IsLoop && ReferenceEquals(cue, ActiveLoop);
        PushSnapshot();
        double? outBefore = cue.Role == CueRole.Drop ? OutBefore() : null;
        Cues.Remove(cue);
        if (cue.Role == CueRole.Drop)
        {
            var left = DropCountdownCues.RemoveFor(Cues, cue.Timestamp, Bpm);
            ReplaceCues(RefreshYours(left, outBefore));
        }
        Changed($"Deleted \"{cue.Name}\". Ctrl+Z to undo.");
        if (wasActiveLoop) ActiveLoopRemoved?.Invoke(this, EventArgs.Empty);
    }

    private void OnCueDragged(OrbitCue cue)
    {
        bool startedHere = ReferenceEquals(_dragStartedCue, cue);
        _dragStartedCue = null;
        if (TrackHash is null || !Cues.Contains(cue)) return;
        var origin = _baseline.TryGetValue(cue, out var b) ? b : (Time: cue.Timestamp, LoopEnd: cue.LoopEndSeconds, Source: cue.Source);

        if (SnapOnDragRelease)
        {
            if (Math.Abs(cue.Timestamp - origin.Time) > 1e-6) cue.Timestamp = SnapTime(cue.Timestamp);
            if (cue.IsLoop && Math.Abs(cue.LoopEndSeconds - origin.LoopEnd) > 1e-6) cue.LoopEndSeconds = SnapTime(cue.LoopEndSeconds);
        }
        bool moved = Math.Abs(cue.Timestamp - origin.Time) > 1e-6 ||
                     (cue.IsLoop && Math.Abs(cue.LoopEndSeconds - origin.LoopEnd) > 1e-6);
        if (!moved)
        {
            // A click on a marker isn't an edit: undo the waveform's "now a user cue" too.
            cue.Source = origin.Source;
            if (startedHere && _undoStack.Count > 0) { _undoStack.RemoveAt(_undoStack.Count - 1); UpdateUndoRedoState(); }
            return;
        }

        // Without a drag-start notification (Flow Builder's waveform), build the undo step from
        // the positions before the drag.
        if (!startedHere) PushSnapshot(fromBaseline: true);
        bool wasAuto = origin.Source == CueSource.Auto;
        cue.Source = CueSource.User;
        if (cue.IsLoop && cue.LoopEndSeconds < cue.Timestamp)
            (cue.Timestamp, cue.LoopEndSeconds) = (cue.LoopEndSeconds, cue.Timestamp);
        if (cue.IsLoop) cue.Name = FormatLoopLength(cue.Timestamp, cue.LoopEndSeconds);
        ApplyCueMoved(cue, origin.Time, wasAuto);
        ResortCues();
        SelectedCue = cue;
        Changed($"Moved {cue.Name} to {CueForgeGrid.FormatTime(cue.Timestamp)}");
        if (Math.Abs(cue.Timestamp - origin.Time) > 1e-6) CueMoved?.Invoke(this, (origin.Time, cue.Timestamp));
        if (AuditionAfterEdits) AuditionAt(cue.Timestamp);
    }

    /// <summary>Every step replays the track from the cue so it can be fine-tuned by ear; a moved
    /// Drop takes its countdown cues along.</summary>
    private void NudgeCue(string step)
    {
        if (SelectedCue is not { } cue || TrackHash is null || Bpm <= 0) return;
        double beat = 60.0 / Bpm;
        double delta = step switch
        {
            "-1" or "-beat" => -beat, "1" or "+beat" => beat,
            "-bar" => -4 * beat, "+bar" => 4 * beat,
            "-fine" => -FineNudgeSeconds, "+fine" => FineNudgeSeconds,
            _ => 0,
        };
        if (delta != 0) MoveSelectedCueTo(cue.Timestamp + delta);
    }

    /// <summary>Puts the selected cue exactly there (no snapping: this is the fine-tuning), a loop with its length
    /// kept, and plays from it so you hear whether it is right. One undo step.</summary>
    public void MoveSelectedCueTo(double seconds)
    {
        if (SelectedCue is not { } cue || TrackHash is null || IsLocked || IsCueSetProtected || !double.IsFinite(seconds)) return;
        double from = cue.Timestamp;
        double moved = Math.Clamp(seconds, 0, Duration);
        if (Math.Abs(moved - from) < 1e-6) return;
        PushSnapshot();
        if (cue.IsLoop) cue.LoopEndSeconds = Math.Clamp(cue.LoopEndSeconds + (moved - from), 0, Duration);
        cue.Timestamp = moved;
        bool wasAuto = cue.Source == CueSource.Auto;
        cue.Source = CueSource.User;
        ApplyCueMoved(cue, from, wasAuto);
        ResortCues();
        Changed($"Moved {cue.Name} to {CueForgeGrid.FormatTime(cue.Timestamp)}");
        CueMoved?.Invoke(this, (from, cue.Timestamp));
        AuditionAt(cue.Timestamp);
    }

    /// <summary>
    /// A drop at <paramref name="seconds"/>, snapped to the bar, with everything else automatic
    /// (numbering, build-in cues, pads, [OUT]; the other auto cues stay) — see
    /// <see cref="DropCountdownCues.PlaceDrop"/>. One undo step.
    /// </summary>
    internal void SetDropAt(double seconds, int? number)
    {
        if (TrackHash is null) return;
        if (number is null && DropCountdownCues.BothDropsAreYours(Cues, seconds, Bpm))
        {
            SetStatus("You set both drops already, so nothing moved. Use Drop 1 or Drop 2 (Shift+1 / Shift+2) to move one here.");
            return;
        }
        PushSnapshot();
        // Follow the Snap setting like every other placement. Forcing the nearest bar used to move
        // the drop up to half a bar (0.7 s at 174 BPM) away from the cursor, onto the wrong side of
        // the bass hit whenever the grid's bar phase was off.
        double bar = Bpm > 0 ? 240.0 / Bpm : 0;
        double t = SnapTime(seconds);
        bool offBar = bar > 0 && Math.Abs(t - (GridOffset + Math.Round((t - GridOffset) / bar) * bar)) > 0.02;
        bool hadTwoDropsBefore = Cues.Count(c => c.Role == CueRole.Drop && !c.IsLoop) >= 2;
        var list = DropCountdownCues.PlaceDrop(Cues, t, number, CountdownBars, Bpm, GridOffset, Duration, out var drop,
            MemoryCountdowns, OutBarsAfterLastDrop, PostDropBarsList);

        // When placing Drop 1 manually on a track without a 2nd drop yet, auto-detect a clear
        // 2nd drop from the phrase structure (e.g. DnB Drop 1 -> Breakdown -> Drop 2) so [DROP 2],
        // its countdowns, and [OUT] are all placed in one step (and undo cleanly together).
        OrbitCue? autoSecondDrop = null;
        if (number != 2 && !hadTwoDropsBefore && list.Count(c => c.Role == CueRole.Drop && !c.IsLoop) == 1)
        {
            double? secondDropTime = DropCountdownCues.DetectSecondDrop(drop.Timestamp, _structurePhrases, Bpm, GridOffset, Duration, _energyCurve);
            if (secondDropTime is { } d2)
            {
                list = DropCountdownCues.PlaceDrop(list, d2, number: 2, CountdownBars, Bpm, GridOffset, Duration,
                    out autoSecondDrop, MemoryCountdowns, OutBarsAfterLastDrop, PostDropBarsList);
                autoSecondDrop.IsDetectedDrop = true; // a guess: your next drop replaces it, never yours
            }
        }

        ReplaceCues(list);
        SelectedCue = drop;
        string secondNote = autoSecondDrop != null
            ? $" · guessed {autoSecondDrop.Name} at {CueForgeGrid.FormatTime(autoSecondDrop.Timestamp)}; your next drop replaces it"
            : "";
        string offBarNote = offBar ? " · not on a bar line: press B here to line the grid up with this drop" : "";
        Changed($"{drop.Name} at {CueForgeGrid.FormatTime(drop.Timestamp)}{secondNote}{offBarNote}");
        // While listening, keep playing; otherwise (when the host plays by ear) let the drop be heard.
        if (AuditionAfterEdits && !_audition.IsPlaying) AuditionAt(drop.Timestamp);
    }

    /// <summary>A cue was dragged or nudged from <paramref name="from"/>. A drop takes its build-in cues and
    /// [OUT] along; every other cue stays where it is, the analysis' own too.</summary>
    private void ApplyCueMoved(OrbitCue cue, double from, bool wasAuto)
    {
        if (cue.Role != CueRole.Drop) return;
        cue.IsDetectedDrop = false; // you put it here now
        double? outBefore = OutBefore(cue, from);
        if (wasAuto)
        {
            // The analysis' layout around this drop is kept as it was, not rebuilt by today's rules.
            ReplaceCues(DropCountdownCues.MoveOut(DropCountdownCues.MoveWithDrop(Cues, cue, from, Bpm, Duration),
                outBefore, Bpm, GridOffset, Duration, OutBarsAfterLastDrop));
            return;
        }
        var list = DropCountdownCues.Rebuild(Cues, cue, CountdownBars, Bpm, previousDropTime: from,
            countdownsAsMemoryCues: MemoryCountdowns, postDropBars: PostDropBarsList, duration: Duration);
        ReplaceCues(RefreshYours(list, outBefore));
    }

    /// <summary>Rebuilds the cues around your own drops and moves [OUT] along; the analysis' drops keep theirs.</summary>
    private List<OrbitCue> RefreshYours(IEnumerable<OrbitCue> cues, double? outBefore) =>
        DropCountdownCues.Refresh(cues, CountdownBars, Bpm, GridOffset, Duration, outBefore,
            MemoryCountdowns, OutBarsAfterLastDrop, PostDropBarsList, onlyYours: true);

    /// <summary>[OUT] position for the drops as they were before an edit (to move it along).</summary>
    private double? OutBefore(OrbitCue? moved = null, double movedFrom = 0)
    {
        var drops = Cues.Where(c => c.Role == CueRole.Drop && !c.IsLoop)
            .Select(c => c == moved ? movedFrom : c.Timestamp).ToList();
        return drops.Count == 0 ? null : DropCountdownCues.OutTime(drops.Max(), Bpm, GridOffset, Duration, OutBarsAfterLastDrop);
    }

    private void SetSelectedCueRole(CueRole role)
    {
        if (SelectedCue is not { } cue || TrackHash is null) return;
        var previousRole = cue.Role;
        if (role == previousRole) return;
        if (role == CueRole.Drop)
        {
            // Picking Drop as the role = placing a drop: same automation as the Drop button.
            SetDropAt(cue.Timestamp, null);
            return;
        }
        if (role is (CueRole.IntroEnd or CueRole.OutroStart) && cue.IsLoop) return;
        PushSnapshot();
        double? outBefore = previousRole == CueRole.Drop ? OutBefore() : null;
        // One marker per section: the cue that had this role gives it up (it becomes a plain cue).
        if (role is CueRole.IntroEnd or CueRole.OutroStart)
            foreach (var other in Cues.Where(c => c != cue && c.Role == role).ToList()) other.Role = CueRole.Custom;
        cue.Role = role;
        if (previousRole == CueRole.Drop)
        {
            // A drop that stopped being a drop leaves no orphaned countdowns behind.
            var left = DropCountdownCues.RemoveFor(Cues, cue.Timestamp, Bpm);
            ReplaceCues(RefreshYours(left, outBefore));
        }
        FieldEdited(cue, $"{cue.Name} is now {role}");
    }

    private void SetSelectedCueColor(string hexColor)
    {
        if (SelectedCue is not { } cue || TrackHash is null || string.IsNullOrWhiteSpace(hexColor)) return;
        if (string.Equals(cue.Color, hexColor, StringComparison.OrdinalIgnoreCase)) return;
        PushSnapshot();
        cue.Color = hexColor;
        FieldEdited(cue, $"Recoloured {cue.Name}");
    }

    private void SetSelectedCueSlot(int slotIndex)
    {
        if (SelectedCue is not { } cue || TrackHash is null) return;
        slotIndex = Math.Clamp(slotIndex, -1, 7);
        if (cue.SlotIndex == slotIndex) return;
        PushSnapshot();
        // A hot cue pad holds one cue or hot loop: whoever had it becomes a memory cue/loop.
        if (slotIndex >= 0)
        {
            var priorHolder = Cues.FirstOrDefault(c => c.SlotIndex == slotIndex && c != cue);
            if (priorHolder is not null) priorHolder.SlotIndex = -1;
        }
        cue.SlotIndex = slotIndex;
        string kind = cue.IsLoop ? "hot loop" : "pad";
        string memoryKind = cue.IsLoop ? "memory loop" : "memory cue";
        FieldEdited(cue, slotIndex >= 0 ? $"{cue.Name} is on {kind} {(char)('A' + slotIndex)}" : $"{cue.Name} is a {memoryKind}");
    }

    private void TriggerPad(HotCuePadInfo? pad)
    {
        if (pad == null || TrackHash is null) return;
        if (pad.Cue is { } cue && Cues.Contains(cue))
        {
            SelectedCue = cue;
            PrelisteningCue = null;
            _audition.JumpToCue(cue);
            return;
        }
        if (IsLocked || IsCueSetProtected) return;
        AddCue(SnapTime(_audition.PositionSeconds), pad.Slot);
    }

    private void ClearPad(HotCuePadInfo? pad)
    {
        if (pad?.Cue is not { } cue || TrackHash is null) return;
        PushSnapshot();
        cue.SlotIndex = -1;
        FieldEdited(cue, $"Pad {pad.PadLabel} cleared; \"{cue.Name}\" is now a memory cue.");
    }

    // ── Prelisten (click a cue flag / chip) ────────────────────────────────

    private OrbitCue? _prelisteningCue;
    /// <summary>The cue last clicked to play from, while that playback may still be running.</summary>
    public OrbitCue? PrelisteningCue
    {
        get => _prelisteningCue;
        private set
        {
            if (ReferenceEquals(_prelisteningCue, value)) return;
            this.RaiseAndSetIfChanged(ref _prelisteningCue, value);
        }
    }

    /// <summary>A click on a cue flag or chip: selects it and plays the track from exactly the cue
    /// (through the host's <see cref="ICueAudition"/>). Clicking the cue that is playing stops it.
    /// The cue itself is never changed.</summary>
    public void PrelistenCue(OrbitCue? cue)
    {
        if (cue == null || TrackHash is null || !Cues.Contains(cue)) return;
        SelectedCue = cue;
        if (ReferenceEquals(PrelisteningCue, cue) && _audition.IsPlaying)
        {
            StopPrelisten();
            return;
        }
        PrelisteningCue = cue;
        _audition.PlayFrom(cue.Timestamp);
    }

    /// <summary>Stops a running prelisten (Space, or clicking the playing cue again). True when
    /// something was playing and was stopped.</summary>
    public bool StopPrelisten()
    {
        bool playing = PrelisteningCue != null && _audition.IsPlaying;
        PrelisteningCue = null;
        if (playing) _audition.Stop();
        return playing;
    }

    /// <summary>The session's own auditions (after an edit, a nudge) aren't a prelisten.</summary>
    private void AuditionAt(double seconds)
    {
        PrelisteningCue = null;
        _audition.PlayFrom(seconds);
    }

    // ── Section markers (Intro end / Outro) ────────────────────────────────

    private IReadOnlyList<PhraseSegment> _structurePhrases = Array.Empty<PhraseSegment>();
    private IReadOnlyList<float>? _energyCurve;

    /// <summary>The host passes the track's phrase segments (and optional energy curve, read-only)
    /// so missing section markers and Drop 2 can be suggested. Nothing is written to the analysis.</summary>
    public void SetStructureHints(IReadOnlyList<PhraseSegment>? phrases, IReadOnlyList<float>? energyCurve = null)
    {
        _structurePhrases = phrases?.ToList() ?? (IReadOnlyList<PhraseSegment>)Array.Empty<PhraseSegment>();
        if (energyCurve != null) _energyCurve = energyCurve;
        RefreshSections();
    }

    /// <summary>The Intro end marker, if set.</summary>
    public OrbitCue? IntroEndCue => Cues.FirstOrDefault(c => c.Role == CueRole.IntroEnd && !c.IsLoop);
    /// <summary>The Outro (start) marker, if set.</summary>
    public OrbitCue? OutroStartCue => Cues.FirstOrDefault(c => c.Role == CueRole.OutroStart && !c.IsLoop);

    public bool HasIntroRegion => IntroEndCue != null;
    public bool HasOutroRegion => OutroStartCue != null;

    /// <summary>Intro region start: the Intro cue (before the intro end), else the track start.</summary>
    public double IntroRegionStart => SectionMarkers.IntroRegion(Cues)?.Start ?? 0;

    public double IntroRegionEnd => IntroEndCue?.Timestamp ?? 0;
    public double OutroRegionStart => OutroStartCue?.Timestamp ?? Duration;
    /// <summary>The outro runs to the end of the track ([OUT] is the last mix-out point inside it).</summary>
    public double OutroRegionEnd => Duration;

    private SectionSuggestion _sectionSuggestion;
    /// <summary>Suggested markers for the sections that aren't marked yet (from phrases / drops).</summary>
    public SectionSuggestion SectionSuggestion => _sectionSuggestion;
    public double? SuggestedIntroEnd => _sectionSuggestion.IntroEnd;
    public double? SuggestedOutroStart => _sectionSuggestion.OutroStart;

    private bool _hasSectionSuggestion;
    public bool HasSectionSuggestion { get => _hasSectionSuggestion; private set => this.RaiseAndSetIfChanged(ref _hasSectionSuggestion, value); }

    private string _sectionSuggestionText = "";
    /// <summary>e.g. "Suggested: intro ends 1:02 (bar 33) · outro from 4:48 (bar 161)".</summary>
    public string SectionSuggestionText { get => _sectionSuggestionText; private set => this.RaiseAndSetIfChanged(ref _sectionSuggestionText, value); }

    private string _sectionSummary = "";
    /// <summary>e.g. "Intro to 1:02 (bar 33) · outro from 4:48 (bar 161)"; empty when neither is set.</summary>
    public string SectionSummary { get => _sectionSummary; private set => this.RaiseAndSetIfChanged(ref _sectionSummary, value); }

    private void RefreshSections()
    {
        this.RaisePropertyChanged(nameof(IntroEndCue));
        this.RaisePropertyChanged(nameof(OutroStartCue));
        this.RaisePropertyChanged(nameof(HasIntroRegion));
        this.RaisePropertyChanged(nameof(HasOutroRegion));
        this.RaisePropertyChanged(nameof(IntroRegionStart));
        this.RaisePropertyChanged(nameof(IntroRegionEnd));
        this.RaisePropertyChanged(nameof(OutroRegionStart));
        this.RaisePropertyChanged(nameof(OutroRegionEnd));

        var introEnd = IntroEndCue;
        var outroStart = OutroStartCue;
        var parts = new List<string>();
        if (introEnd != null) parts.Add("Intro to " + SectionMarkers.Describe(introEnd.Timestamp, Bpm, GridOffset));
        if (outroStart != null) parts.Add((parts.Count == 0 ? "Outro from " : "outro from ") + SectionMarkers.Describe(outroStart.Timestamp, Bpm, GridOffset));
        SectionSummary = string.Join(" · ", parts);

        // Suppress suggestions whenever the track already has a cue Auto-Mix uses for that
        // boundary: TrackMixReadinessEvaluator defines the entry/exit cue roles, and
        // TransitionPlanner.ComputeSections also uses Drop 1 directly as the intro end.
        bool hasMixIn = introEnd != null || Cues.Any(c =>
            !c.IsLoop && (TrackMixReadinessEvaluator.IsEntryCue(OrbitCue.TypeFromRole(c.Role)) || c.Role == CueRole.Drop));
        bool hasMixOut = outroStart != null || Cues.Any(c =>
            !c.IsLoop && TrackMixReadinessEvaluator.IsExitCue(OrbitCue.TypeFromRole(c.Role)));

        SectionSuggestion suggestion = default;
        if (TrackHash != null && (!hasMixIn || !hasMixOut))
        {
            var all = SectionMarkers.Suggest(_structurePhrases, Cues, Bpm, GridOffset, Duration, OutBarsAfterLastDrop);
            double? ie = !hasMixIn ? all.IntroEnd : null;
            double? os = !hasMixOut ? all.OutroStart : null;
            // A suggestion must still fit around the marker that is set.
            if (ie is { } a && outroStart != null && a >= outroStart.Timestamp) ie = null;
            if (os is { } b && introEnd != null && b <= introEnd.Timestamp) os = null;
            suggestion = new SectionSuggestion(ie, ie != null ? all.IntroEndReason : null, os, os != null ? all.OutroStartReason : null);
        }
        bool changed = !suggestion.Equals(_sectionSuggestion);
        _sectionSuggestion = suggestion;
        if (changed)
        {
            this.RaisePropertyChanged(nameof(SectionSuggestion));
            this.RaisePropertyChanged(nameof(SuggestedIntroEnd));
            this.RaisePropertyChanged(nameof(SuggestedOutroStart));
        }
        HasSectionSuggestion = !suggestion.IsEmpty;
        var hint = new List<string>();
        if (suggestion.IntroEnd is { } si) hint.Add($"intro ends {SectionMarkers.Describe(si, Bpm, GridOffset)} ({suggestion.IntroEndReason})");
        if (suggestion.OutroStart is { } so) hint.Add($"outro from {SectionMarkers.Describe(so, Bpm, GridOffset)} ({suggestion.OutroStartReason})");
        SectionSuggestionText = hint.Count == 0 ? "" : "Optional: " + string.Join(" · ", hint);
    }

    /// <summary>Section markers land on the bar (or the coarser snap resolution) when Snap is on.</summary>
    public double SnapSectionTime(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, Duration);
        if (!SnapToGrid || Bpm <= 0) return seconds;
        return Math.Clamp(CueForgeGrid.Snap(seconds, Bpm, GridOffset, Math.Max(4, SnapBeats)), 0, Duration);
    }

    /// <summary>Sets (or moves) the Intro end / Outro marker to <paramref name="seconds"/>, snapped.
    /// One marker per section; the intro must end before the outro starts. One undo step.</summary>
    public OrbitCue? SetSectionMarker(CueRole role, double seconds)
    {
        if (TrackHash is null || role is not (CueRole.IntroEnd or CueRole.OutroStart)) return null;
        double t = SnapSectionTime(seconds);
        if (!SectionFits(role, t, out var error)) { SetStatus(error, isError: true); return null; }
        PushSnapshot();
        var cue = PlaceSectionMarker(role, t);
        SelectedCue = cue;
        Changed((role == CueRole.IntroEnd ? "Intro ends at " : "Outro starts at ") + SectionMarkers.Describe(cue.Timestamp, Bpm, GridOffset));
        if (AuditionAfterEdits) AuditionAt(cue.Timestamp);
        return cue;
    }

    /// <summary>Sets or moves the track's shared Mix-In / Mix-Out memory cue. One cue per role,
    /// snapped with the deck's current grid settings and undoable like every other cue edit.</summary>
    public OrbitCue? SetMixMarker(CueRole role, double seconds)
    {
        if (TrackHash is null || role is not (CueRole.MixIn or CueRole.MixOut)) return null;
        double t = SnapSectionTime(seconds);
        PushSnapshot();
        var cue = Cues.FirstOrDefault(c => c.Role == role && !c.IsLoop);
        if (cue == null)
        {
            cue = new OrbitCue
            {
                Timestamp = t,
                Role = role,
                Source = CueSource.User,
                SlotIndex = -1,
                Confidence = 1.0,
            };
            InsertCueSorted(cue);
        }
        else
        {
            double from = cue.Timestamp;
            cue.Timestamp = t;
            cue.Source = CueSource.User;
            cue.SlotIndex = -1;
            ResortCues();
            if (Math.Abs(from - t) > 1e-6) CueMoved?.Invoke(this, (from, t));
        }
        cue.Name = role == CueRole.MixIn ? "Mix-In" : "Mix-Out";
        cue.Color = RekordboxColorForRole(role);
        SelectedCue = cue;
        Changed($"{cue.Name} set at {CueForgeGrid.FormatTime(t)} · shared with Cue Forge and Auto-Mix");
        if (AuditionAfterEdits) AuditionAt(cue.Timestamp);
        return cue;
    }

    private void UseSectionSuggestion()
    {
        var s = _sectionSuggestion;
        if (TrackHash is null || s.IsEmpty) return;
        PushSnapshot();
        var placed = new List<string>();
        if (s.IntroEnd is { } ie && IntroEndCue == null) { PlaceSectionMarker(CueRole.IntroEnd, ie); placed.Add("intro end " + SectionMarkers.Describe(ie, Bpm, GridOffset)); }
        if (s.OutroStart is { } os && OutroStartCue == null) { PlaceSectionMarker(CueRole.OutroStart, os); placed.Add("outro " + SectionMarkers.Describe(os, Bpm, GridOffset)); }
        Changed("Placed the suggested " + string.Join(" and ", placed) + ". Drag to adjust; Ctrl+Z to undo.");
    }

    private bool SectionFits(CueRole role, double t, out string error)
    {
        error = "";
        if (role == CueRole.IntroEnd && OutroStartCue is { } outro && t >= outro.Timestamp)
        {
            error = $"The intro has to end before the outro starts ({SectionMarkers.Describe(outro.Timestamp, Bpm, GridOffset)}).";
            return false;
        }
        if (role == CueRole.OutroStart && IntroEndCue is { } intro && t <= intro.Timestamp)
        {
            error = $"The outro has to start after the intro ends ({SectionMarkers.Describe(intro.Timestamp, Bpm, GridOffset)}).";
            return false;
        }
        return true;
    }

    private OrbitCue PlaceSectionMarker(CueRole role, double t)
    {
        var existing = Cues.FirstOrDefault(c => c.Role == role && !c.IsLoop);
        if (existing != null)
        {
            double from = existing.Timestamp;
            existing.Timestamp = t;
            existing.Source = CueSource.User;
            ResortCues();
            if (Math.Abs(from - t) > 1e-6) CueMoved?.Invoke(this, (from, t));
            return existing;
        }
        var cue = new OrbitCue
        {
            Timestamp = t,
            Name = SectionMarkers.DefaultName(role),
            Color = SectionMarkers.DefaultColor(role),
            Role = role,
            Source = CueSource.User,
            SlotIndex = -1, // memory cue: never takes a hot cue pad
            Confidence = 1.0,
        };
        InsertCueSorted(cue);
        return cue;
    }


    // ── Loop editing ───────────────────────────────────────────────────────

    private void SetLoopIn()
    {
        if (TrackHash is null) return;
        PendingLoopIn = SnapTime(_audition.PositionSeconds);
    }

    private void SetLoopOut()
    {
        if (TrackHash is null) return;
        double outAt = SnapTime(_audition.PositionSeconds);
        if (PendingLoopIn is { } inAt)
        {
            PendingLoopIn = null;
            if (outAt <= inAt) outAt = Math.Min(Duration, inAt + BeatSeconds);
            CreateLoop(inAt, outAt);
            return;
        }
        // No IN pending: move the active loop's end here, or make a one-bar loop ending here.
        if (ActiveLoop is { } loop && outAt > loop.Timestamp)
        {
            PushSnapshot();
            loop.LoopEndSeconds = outAt;
            loop.Name = FormatLoopLength(loop.Timestamp, outAt);
            FieldEdited(loop, $"Loop {loop.Name}");
            return;
        }
        CreateLoop(Math.Max(0, outAt - BarSeconds), outAt);
    }

    private OrbitCue CreateLoop(double inAt, double outAt)
    {
        PushSnapshot();
        var loop = new OrbitCue
        {
            Timestamp = inAt,
            LoopEndSeconds = Math.Min(outAt, Duration),
            IsLoop = true,
            Name = FormatLoopLength(inAt, outAt),
            Color = SLSKDONET.Services.Rekordbox.RekordboxCueColors.LoopHex,
            Source = CueSource.User,
            Role = CueRole.Custom,
            SlotIndex = -1, // memory loop; never steals hot cue pad A
            Confidence = 1.0,
        };
        InsertCueSorted(loop);
        SelectedCue = loop;
        Changed($"Loop {loop.Name} at {CueForgeGrid.FormatTime(inAt)}");
        return loop;
    }

    private void ScaleLoop(double factor)
    {
        var loop = ActiveLoop;
        if (loop is null || TrackHash is null) return;
        double len = (loop.LoopEndSeconds - loop.Timestamp) * factor;
        if (len < BeatSeconds / 4) return;
        PushSnapshot();
        loop.LoopEndSeconds = Math.Min(loop.Timestamp + len, Duration);
        loop.Name = FormatLoopLength(loop.Timestamp, loop.LoopEndSeconds);
        FieldEdited(loop, $"Loop {loop.Name}");
    }

    private void ClearLoop()
    {
        var loop = ActiveLoop;
        if (loop is null) return;
        DeleteCue(loop);
    }

    private void SetQuickLoop(int bars)
    {
        if (TrackHash is null || bars <= 0) return;
        double length = BarSeconds * bars;
        if (SelectedCue is { IsLoop: true } loop)
        {
            PushSnapshot();
            loop.LoopEndSeconds = Math.Min(loop.Timestamp + length, Duration);
            loop.Name = FormatLoopLength(loop.Timestamp, loop.LoopEndSeconds);
            FieldEdited(loop, $"Loop {loop.Name}");
            return;
        }
        double start = SelectedCue is { IsLoop: false } cue ? cue.Timestamp : SnapTime(_audition.PositionSeconds);
        CreateLoop(start, Math.Min(start + length, Duration));
    }

    private string FormatLoopLength(double inSec, double outSec)
    {
        double len = outSec - inSec;
        if (Bpm <= 0) return $"{len.ToString("F1", CultureInfo.InvariantCulture)} s";
        double beats = len / BeatSeconds;
        double bars = beats / 4;
        if (bars >= 1 && Math.Abs(bars - Math.Round(bars)) < 0.05) return $"{Math.Round(bars):F0} bar{(Math.Round(bars) == 1 ? "" : "s")}";
        if (beats >= 0.9 && Math.Abs(beats - Math.Round(beats)) < 0.05) return $"{Math.Round(beats):F0} beat{(Math.Round(beats) == 1 ? "" : "s")}";
        return beats < 1 ? $"1/{Math.Round(1 / beats):F0} beat" : $"{len.ToString("F1", CultureInfo.InvariantCulture)} s";
    }

    /// <summary>Replaces the whole working set as one undoable edit (e.g. a host's auto-generate).</summary>
    public void ReplaceAllCues(IEnumerable<OrbitCue> cues, string status)
    {
        if (TrackHash is null) return;
        PushSnapshot();
        ReplaceCues(cues.OrderBy(c => c.Timestamp).ToList());
        Changed(status);
    }

    /// <summary>Ends an in-place field edit: a user cue now, dirty, pads/inspector refreshed.</summary>
    private void FieldEdited(OrbitCue cue, string status)
    {
        cue.Source = CueSource.User;
        Changed(status);
    }

    private new void Changed(string status)
    {
        IsDirty = true;
        RefreshHotCuePads();
        RaiseSelectionDerived();
        RefreshBaseline();
        SetStatus(status);
    }

    // ── Undo / redo ────────────────────────────────────────────────────────

    private void PushSnapshot(bool fromBaseline = false)
    {
        _redoStack.Clear();
        if (_undoStack.Count >= MaxUndoHistory) _undoStack.RemoveAt(0);
        _undoStack.Add(new UndoEntry(fromBaseline ? TakeBaselineSnapshot() : TakeSnapshot(), null));
        UpdateUndoRedoState();
    }

    /// <summary>
    /// Adds an edit made outside the cue list (a beat-grid or phrase change, issues #222/#225) to this
    /// session's history, so Ctrl+Z / Ctrl+Y step through cue and grid edits in the order they were made.
    /// The edit is already applied; undo/redo run its delegates.
    /// </summary>
    public void PushExternalEdit(ExternalEdit edit)
    {
        _redoStack.Clear();
        if (_undoStack.Count >= MaxUndoHistory) _undoStack.RemoveAt(0);
        _undoStack.Add(new UndoEntry(null, edit));
        UpdateUndoRedoState();
    }

    private async Task RunExternalAsync(UndoEntry entry, bool undo)
    {
        var edit = entry.Edit!;
        bool ok;
        try { ok = await (undo ? edit.UndoAsync() : edit.RedoAsync()); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CueEditorSession: {Action} of '{Edit}' failed", undo ? "undo" : "redo", edit.Description);
            ok = false;
        }
        if (ok)
        {
            SetStatus(undo ? $"Undone: {edit.Description}." : $"Redone: {edit.Description}.");
            return;
        }
        // Put the step back where it was so the history still matches what is stored.
        if (undo) { if (_redoStack.Count > 0 && ReferenceEquals(_redoStack.Peek(), entry)) _redoStack.Pop(); _undoStack.Add(entry); }
        else if (_undoStack.Count > 0 && ReferenceEquals(_undoStack[^1], entry)) { _undoStack.RemoveAt(_undoStack.Count - 1); _redoStack.Push(entry); }
        UpdateUndoRedoState();
        SetStatus(undo ? $"Couldn't undo {edit.Description}; nothing was changed." : $"Couldn't redo {edit.Description}; nothing was changed.", isError: true);
    }

    private OrbitCue[] TakeSnapshot() => Cues.Select(c => c.Clone()).ToArray();

    private OrbitCue[] TakeBaselineSnapshot() => Cues.Select(c =>
    {
        var copy = c.Clone();
        if (_baseline.TryGetValue(c, out var b)) { copy.Timestamp = b.Time; copy.LoopEndSeconds = b.LoopEnd; copy.Source = b.Source; }
        return copy;
    }).OrderBy(c => c.Timestamp).ToArray();

    private void RestoreSnapshot(OrbitCue[] snapshot)
    {
        var selected = SelectedCue;
        var restored = snapshot.Select(c => c.Clone()).ToList();
        ReplaceCues(restored);
        if (selected != null)
            SelectedCue = restored.FirstOrDefault(c => c.IsLoop == selected.IsLoop &&
                                                       Math.Abs(c.Timestamp - selected.Timestamp) < 0.001 &&
                                                       c.Name == selected.Name);
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        var entry = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        if (entry.Edit is not null)
        {
            _redoStack.Push(entry);
            UpdateUndoRedoState();
            _ = RunExternalAsync(entry, undo: true);
            return;
        }
        _redoStack.Push(new UndoEntry(TakeSnapshot(), null));
        RestoreSnapshot(entry.Cues!);
        UpdateUndoRedoState();
        Changed("Undone.");
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        var entry = _redoStack.Pop();
        if (entry.Edit is not null)
        {
            _undoStack.Add(entry);
            UpdateUndoRedoState();
            _ = RunExternalAsync(entry, undo: false);
            return;
        }
        _undoStack.Add(new UndoEntry(TakeSnapshot(), null));
        RestoreSnapshot(entry.Cues!);
        UpdateUndoRedoState();
        Changed("Redone.");
    }

    private void UpdateUndoRedoState() { CanUndo = _undoStack.Count > 0; CanRedo = _redoStack.Count > 0; UndoDepthChanged?.Invoke(_undoStack.Count); }

    /// <summary>The number of undo steps changed, for a host that keeps its own steps in order with these.</summary>
    internal event Action<int>? UndoDepthChanged;

    // ── Persistence ────────────────────────────────────────────────────────

    /// <summary>Writes the working set (replacing all of the track's cue rows). On failure the
    /// working set and the dirty flag are kept, the error is shown, and false is returned.</summary>
    public async Task<bool> SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            if (TrackHash is not { } hash) return false;
            int revision = CueRevision;
            var snapshot = Cues.ToList();
            _logger.LogInformation("Cue editor ({Editor}): saving {Count} cues for {Hash}", EditorName, snapshot.Count, hash);
            try
            {
                var entities = snapshot.Select(c => c.ToEntity(hash)).ToList();
                if (_cueService is ICueSetProtectionStore protectedStore)
                {
                    var write = await protectedStore.SaveCueSetAsync(hash, entities, _cueSetProtectionRevision);
                    if (write.Status == CueSetWriteStatus.Locked)
                    {
                        ApplyCueSetProtection(write.Protection);
                        SetStatus("These cues are locked, so your edits were NOT saved. Unlock the cues, then save again.", isError: true);
                        return false;
                    }
                    if (write.Status == CueSetWriteStatus.Conflict)
                    {
                        SetStatus("Cues changed elsewhere or were unlocked by another editor. Your edits were NOT saved; use Revert to load the stored cues before retrying.", isError: true);
                        return false;
                    }
                    ApplyCueSetProtection(write.Protection);
                }
                else if (_cueService is ICueReplacementStore replacement)
                    await replacement.ReplaceAllByTrackIdAsync(hash, entities);
                else
                {
                    await _cueService.DeleteAllByTrackIdAsync(hash);
                    if (entities.Count > 0) await _cueService.CreateManyAsync(entities);
                }
            }
            catch (Exception ex)
            {
                // The working set is untouched. Because replacement is one transaction, the old rows
                // are still there too; the user can retry without losing the saved version.
                _logger.LogError(ex, "Cue editor ({Editor}): save failed for {Hash}", EditorName, hash);
                SetStatus("Save failed; your cues were NOT written. See the log, then try again.", isError: true);
                return false;
            }

            bool unchanged = TrackHash == hash && CueRevision == revision;
            if (unchanged)
            {
                IsDirty = false;
                HasExternalChanges = false;
            }
            int hotCount = snapshot.Count(c => !c.IsLoop && c.SlotIndex >= 0);
            int memCount = snapshot.Count(c => !c.IsLoop && c.SlotIndex < 0);
            int loopCount = snapshot.Count(c => c.IsLoop);
            SetStatus($"Saved {hotCount} hot cue{(hotCount != 1 ? "s" : "")}" +
                      (memCount > 0 ? $", {memCount} memory" : "") +
                      (loopCount > 0 ? $", {loopCount} loop{(loopCount != 1 ? "s" : "")}" : "") +
                      (unchanged ? "" : ". Newer edits are still unsaved."));
            Saved?.Invoke(this, EventArgs.Empty);
            await _registry.NotifyStoreChangedAsync(this);
            return true;
        }
        finally
        {
            _saveGate.Release();
        }
    }

    /// <summary>Saves only when there are unsaved edits. True when something was written.</summary>
    public async Task<bool> SaveIfDirtyAsync() => IsDirty && await SaveAsync();

    /// <summary>Explicitly locks the saved cue set. Edits are saved first; if that fails, no lock is
    /// written and the dirty working copy remains.</summary>
    public async Task LockCueSetAsync()
    {
        if (TrackHash is not { } hash) return;
        if (_cueService is not ICueSetProtectionStore store)
        {
            SetStatus("Cue protection isn't available in this editor.", isError: true);
            return;
        }
        if (IsDirty && !await SaveAsync()) return;
        try
        {
            var info = await store.LockCueSetAsync(hash, CueSetProtectionRules.ManualReason);
            if (TrackHash != hash) return;
            ApplyCueSetProtection(info);
            SetStatus("Cues locked. Automatic regeneration and cue edits are blocked until you unlock them.");
            await _registry.NotifyProtectionChangedAsync(this);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cue editor ({Editor}): couldn't lock cues for {Hash}", EditorName, hash);
            SetStatus("Couldn't lock these cues; nothing was changed. See the log and try again.", isError: true);
        }
    }

    /// <summary>Explicitly releases the cue-set lock. The transition/protection reason is not
    /// discarded automatically by deleting a transition; this is the deliberate release.</summary>
    public async Task UnlockCueSetAsync()
    {
        if (TrackHash is not { } hash) return;
        if (_cueService is not ICueSetProtectionStore store)
        {
            SetStatus("Cue protection isn't available in this editor.", isError: true);
            return;
        }
        try
        {
            var info = await store.UnlockCueSetAsync(hash);
            if (TrackHash != hash) return;
            ApplyCueSetProtection(info);
            SetStatus("Cues unlocked. You can edit or regenerate them again; saved transitions remain unchanged.");
            await _registry.NotifyProtectionChangedAsync(this);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cue editor ({Editor}): couldn't unlock cues for {Hash}", EditorName, hash);
            SetStatus("Couldn't unlock these cues; they are still protected. See the log and try again.", isError: true);
        }
    }

    /// <summary>Throws away unsaved edits and loads the stored cues. Undoable (Ctrl+Z brings the edits back).</summary>
    public async Task RevertAsync()
    {
        if (TrackHash is null) return;
        if (ConfirmRevert != null && !await ConfirmRevert()) return;
        await ReloadFromStoreAsync("Reverted to the saved cues. Ctrl+Z brings your edits back.", undoable: true);
    }

    /// <summary>Replaces the working set with the stored cues (after a host wrote them, e.g. cue
    /// generation). <paramref name="undoable"/> keeps the previous set one Ctrl+Z away; otherwise
    /// the history is cleared like a fresh load.</summary>
    public async Task<bool> ReloadFromStoreAsync(string status, bool undoable, int? expectedRevision = null)
    {
        if (TrackHash is not { } hash) return false;
        try
        {
            var stored = await _cueService.GetByTrackIdAsync(hash);
            if (TrackHash != hash) return false;
            if (expectedRevision is int expected && CueRevision != expected)
            {
                HasExternalChanges = true;
                SetStatus("Cues changed elsewhere while loading. Your newer edits were kept; Revert loads the stored version.", isError: true);
                return false;
            }
            if (undoable) PushSnapshot();
            else { _undoStack.Clear(); _redoStack.Clear(); UpdateUndoRedoState(); }
            PendingLoopIn = null;
            LoadCuesClean(stored.Select(OrbitCue.FromEntity));
            HasExternalChanges = false;
            SetStatus(status);
            Reloaded?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cue editor ({Editor}): reload failed for {Hash}", EditorName, hash);
            SetStatus("Couldn't load the saved cues; your working cues were left as they are. See the log.", isError: true);
            return false;
        }
    }

    /// <summary>A host wrote this track's cues itself (e.g. cue generation): tell the other editors.</summary>
    public Task NotifyStoreChangedAsync() => _registry.NotifyStoreChangedAsync(this);

    internal async Task OnStoreChangedElsewhereAsync(CueEditorSession source)
    {
        if (_disposed || TrackHash is null) return;
        if (IsDirty)
        {
            HasExternalChanges = true;
            SetStatus($"{source.EditorName} just saved this track's cues. Save keeps your version (it replaces theirs); Revert loads theirs.", isError: true);
            return;
        }
        int revision = CueRevision;
        await ReloadFromStoreAsync($"Updated with the cues saved in {source.EditorName}.", undoable: false, expectedRevision: revision);
    }

    internal async Task OnProtectionChangedElsewhereAsync(CueEditorSession source)
    {
        if (_disposed || TrackHash is null) return;
        // A lock never changes the cues themselves: a peer that saves other cues says so separately
        // (OnStoreChangedElsewhereAsync), so unsaved edits here can be saved once the lock is gone.
        await RefreshCueSetProtectionAsync();
        if (IsDirty)
        {
            SetStatus(IsCueSetProtected
                ? $"{source.EditorName} locked this track's cues. Your unsaved edits are still here, but they cannot be saved until you unlock the cues."
                : $"{source.EditorName} unlocked this track's cues. You can save your edits again.", isError: IsCueSetProtected);
            return;
        }
        SetStatus(IsCueSetProtected
            ? $"Cues locked in {source.EditorName}. They cannot be edited or regenerated here until unlocked."
            : $"Cues unlocked in {source.EditorName}. You can edit them again.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _registry.Remove(this);
        Cues.CollectionChanged -= OnCuesCollectionChanged;
        foreach (var c in _trackedCues) c.PropertyChanged -= OnCuePropertyChanged;
        _trackedCues.Clear();
    }
}

/// <summary>
/// An edit outside the cue list (beat grid, phrase map) that shares a cue session's undo history.
/// The delegates return false (and should show nothing themselves) when the step couldn't be applied.
/// </summary>
public sealed record ExternalEdit(string Description, Func<Task<bool>> UndoAsync, Func<Task<bool>> RedoAsync);
