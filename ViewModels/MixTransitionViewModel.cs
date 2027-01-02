using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Models.Timeline;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Playlist;
using SLSKDONET.Services.Repositories;
using SLSKDONET.Services.Timeline;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Backs both the "Mix" CONTEXT-sidepanel tab (preset picker, bar-length selector, Custom-mode
/// parameter rows) and the resurrected <see cref="Views.Avalonia.Controls.MixPreviewComponent"/>
/// (dual waveform + preview/commit controls) it hosts — one ViewModel for the whole Spotify-Mix-
/// style transition editor, loaded for one adjacent track pair at a time via
/// <see cref="LoadPairAsync"/>.
/// </summary>
public partial class MixTransitionViewModel : ReactiveObject, IDisposable
{
    private readonly ILogger<MixTransitionViewModel> _logger;
    internal ILogger Logger => _logger;
    private readonly ILibraryService _libraryService;
    private readonly IEventBus _eventBus;
    private readonly ArtworkCacheService _artworkCache;
    private readonly ITransitionRepository _transitionRepository;
    // Where the loaded pair's transition is read from and saved to: the playlist store, or a set's
    // (SetTransitionRepository) when the pair came from the Sets page (rebuild plan P3.1).
    private ITransitionRepository _store;
    private readonly IDisposable _protectionChangedSubscription;
    private readonly ITransitionPreviewPlayer _previewPlayer;
    private readonly SLSKDONET.Services.Repositories.ITrackRepository _trackRepository;
    private readonly ICuePointService _cuePointService;
    // Resolved lazily via IServiceProvider, not constructor-injected: CueForgeViewModel itself
    // depends on PlayerViewModel, which depends on this ViewModel (MixTransitionViewModel is part
    // of the player's Mix sidepanel), so a direct constructor dependency here closes a cycle —
    // PlayerViewModel -> MixTransitionViewModel -> CueForgeViewModel -> PlayerViewModel — that
    // Microsoft.Extensions.DependencyInjection refuses to resolve at startup. IServiceProvider
    // itself has no dependency edges, so this breaks the cycle; same lazy-resolution pattern
    // already used by LibraryViewModel for the same kind of cross-feature reference.
    private readonly IServiceProvider _serviceProvider;
    // Optional: a click on the waveform background (not a cue, not a drag) previews that exact
    // point of the individual track — separate from _previewPlayer, which only ever plays the
    // rendered crossfade between both tracks, not either one alone. Nullable/optional (matching
    // FlowBuilderViewModel's own trailing-optional injection of the same service) so this never
    // becomes a hard DI dependency for a "nice to have" audition feature.
    private readonly SLSKDONET.Services.Audio.ILibraryPreviewPlayer? _libraryPreviewPlayer;
    private static readonly SLSKDONET.Engine.Transitions.TransitionEngine _pointSuggestionEngine = new();

    public MixTransitionViewModel(
        ILogger<MixTransitionViewModel> logger,
        ILibraryService libraryService,
        IEventBus eventBus,
        ArtworkCacheService artworkCache,
        ITransitionRepository transitionRepository,
        ITransitionPreviewPlayer previewPlayer,
        SLSKDONET.Services.Repositories.ITrackRepository trackRepository,
        ICuePointService cuePointService,
        IServiceProvider serviceProvider,
        SLSKDONET.Services.Audio.ILibraryPreviewPlayer? libraryPreviewPlayer = null)
    {
        _logger = logger;
        _libraryService = libraryService;
        _eventBus = eventBus;
        _artworkCache = artworkCache;
        _transitionRepository = transitionRepository;
        _store = transitionRepository;
        _previewPlayer = previewPlayer;
        _trackRepository = trackRepository;
        _cuePointService = cuePointService;
        _serviceProvider = serviceProvider;
        _libraryPreviewPlayer = libraryPreviewPlayer;

        // In-place cue editors for the two decks: the same CueEditorSession engine as Cue Forge,
        // auditioning through the library preview player (see TrackCueEditorViewModel).
        var editorLogger = (ILogger?)serviceProvider.GetService(typeof(ILogger<TrackCueEditorViewModel>))
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var cueSessions = serviceProvider.GetService(typeof(CueSessionRegistry)) as CueSessionRegistry;
        OutgoingEditor = new TrackCueEditorViewModel("Outgoing", cuePointService, libraryPreviewPlayer, editorLogger, cueSessions);
        IncomingEditor = new TrackCueEditorViewModel("Incoming", cuePointService, libraryPreviewPlayer, editorLogger, cueSessions);
        // Every edit (add, drag, rename, delete, undo, reload…) bumps CueRevision: republish the
        // decks' cues so the waveforms and the mix-out / mix-in cue choices follow live.
        // The app's player: when it plays A or B (or mixes B in), the decks and the overlay show where.
        if (serviceProvider.GetService(typeof(NowPlayingClock)) is NowPlayingClock clock)
            _nowPlaying = clock.Samples.ObserveOn(RxApp.MainThreadScheduler).Subscribe(ApplyNowPlaying);
        OutgoingEditor.Session.WhenAnyValue(s => s.CueRevision).Subscribe(_ => { FollowUndoneCueMove(isOutgoing: true); RefreshCueViews(); });
        IncomingEditor.Session.WhenAnyValue(s => s.CueRevision).Subscribe(_ => { FollowUndoneCueMove(isOutgoing: false); RefreshCueViews(); });
        foreach (var editor in new[] { OutgoingEditor, IncomingEditor })
            editor.ClearCuesCommand.Subscribe(_ =>
            {
                // Ctrl+Z must bring these cues back: outside Cue Forge it only undoes cues in edit mode.
                ActiveEditor = editor;
                if (!IsInCueForge) IsCueEditMode = true;
            });
        OutgoingEditor.TriggerRequested += (_, t) => { RecordMixPointUndo(); NudgeSeconds = 0; SourceTriggerSeconds = t; MatchLengthToMixPoints(); };
        IncomingEditor.TriggerRequested += (_, t) => { RecordMixPointUndo(); TargetTriggerSeconds = t; MatchLengthToMixPoints(); };
        _protectionChangedSubscription = _eventBus.GetEvent<SLSKDONET.Events.CueSetProtectionChangedEvent>()
            .ObserveOn(RxApp.MainThreadScheduler) // published from the repository's thread
            .Subscribe(evt =>
            {
                if (string.Equals(OutgoingEditor.Session.TrackHash, evt.TrackUniqueHash, StringComparison.OrdinalIgnoreCase))
                    _ = OutgoingEditor.RefreshCueSetProtectionAsync();
                if (string.Equals(IncomingEditor.Session.TrackHash, evt.TrackUniqueHash, StringComparison.OrdinalIgnoreCase))
                    _ = IncomingEditor.RefreshCueSetProtectionAsync();
            });
        // Moving the cue a trigger sits on moves the trigger with it.
        OutgoingEditor.CueMoved += (_, m) => FollowMovedCue(isOutgoing: true, m.From, m.To);
        IncomingEditor.CueMoved += (_, m) => FollowMovedCue(isOutgoing: false, m.From, m.To);
        OutgoingDeck = new MixDeckViewModel(this, OutgoingEditor, isOutgoing: true);
        IncomingDeck = new MixDeckViewModel(this, IncomingEditor, isOutgoing: false);
        TrackUndoOrder(OutgoingEditor);
        TrackUndoOrder(IncomingEditor);

        // The drop cue template is one app-wide setting held by the CueSessionRegistry, so both
        // decks, Cue Forge and cue generation always agree on it.
        foreach (var editor in new[] { OutgoingEditor, IncomingEditor })
        {
            // Generate cues from the deck strips — the same service as the library's "Regenerate Cues".
            editor.CueGenerator = GenerateCuesForDeckAsync;
            editor.CuesChanged += async (_, _) => await ReplanFromCuesAsync();
            // The deck you last listened to is the one the D / 1 / 2 keys place a drop on.
            // One audio source at a time: auditioning a deck stops a running transition preview.
            editor.Auditioned += (sender, _) =>
            {
                ActiveEditor = (TrackCueEditorViewModel)sender!;
                if (IsPlaying) _previewPlayer.StopPreview();
            };
            // Auditioning a cue holds the main mix (resumed when the cues are saved).
            editor.HoldMainPlayback = () =>
            {
                // The transition preview already paused it: this deck takes that pause over.
                if (_previewHoldsMainPlayback) { _previewHoldsMainPlayback = false; return true; }
                var player = serviceProvider.GetService(typeof(PlayerViewModel)) as PlayerViewModel;
                if (player is not { IsPlaying: true }) return false;
                player.TogglePlayPauseCommand.Execute(null);
                WatchHeldPlayer(player);
                return true;
            };
            editor.ResumeMainPlayback = () =>
            {
                var player = serviceProvider.GetService(typeof(PlayerViewModel)) as PlayerViewModel;
                if (player is { IsPlaying: false }) player.TogglePlayPauseCommand.Execute(null);
            };
            var deck = editor;
            editor.Session.WhenAnyValue(s => s.SelectedCue).Subscribe(c => { if (c != null) ActiveEditor = deck; });
        }

        // Arrow keys (MixPreviewComponent key bindings): nudge the last-selected cue and re-audition.
        NudgeActiveCueCommand = ReactiveCommand.Create<string>(step =>
        {
            if (IsCueEditMode && ActiveEditor?.Session.SelectedCue != null) ActiveEditor.Session.NudgeCueCommand.Execute(step).Subscribe();
        });

        // D / 1 / 2 (MixPreviewComponent key bindings): a drop where you are listening on the last
        // auditioned deck — D numbers it by position, 1 / 2 make it Drop 1 / Drop 2.
        SetMissingDropCommand = ReactiveCommand.Create<string>(SetMissingDrop);
        DropKeyCommand = ReactiveCommand.Create<string>(key =>
        {
            if (!IsCueEditMode || ActiveEditor is not { } editor) return;
            if (key == "1" || key == "2") editor.Session.SetNumberedDropAtPlayheadCommand.Execute(int.Parse(key)).Subscribe();
            else editor.Session.SetDropAtPlayheadCommand.Execute().Subscribe();
        });

        OutgoingCueClickedCommand = ReactiveCommand.Create<double>(t => OnCueClicked(OutgoingEditor, FindCue(OutgoingEditor, t)));
        IncomingCueClickedCommand = ReactiveCommand.Create<double>(t => OnCueClicked(IncomingEditor, FindCue(IncomingEditor, t)));

        // Overlay drag: B's new mix-in point (already snapped by the overlay). Undoable.
        SetMixInFromOverlayCommand = ReactiveCommand.Create<double>(target =>
        {
            if (!HasLoadedPair || Math.Abs(target - TargetTriggerSeconds) < 1e-6) return;
            RecordMixPointUndo();
            TargetTriggerSeconds = Math.Max(0, target);
            StatusMessage = $"Mix-in moved to {FormatTimestamp(TargetTriggerSeconds)} · Ctrl+Z to undo";
        });
        // Fader-shape handles on the overlay (bass swap, B's full-level point, A's fade start): the
        // control snaps the share to a bar, the same undo stack as the mix-in drag records it.
        SetFaderPointFromOverlayCommand = ReactiveCommand.Create<OverlayFaderDrag>(SetFaderPointFromOverlay);
        UndoMixPointCommand = ReactiveCommand.Create(UndoMixPoint, this.WhenAnyValue(x => x.CanUndoMixPoint));
        InitDeckControls();

        _previewPlayer.PreviewStopped += OnPreviewStopped;
        if (_libraryPreviewPlayer != null) _libraryPreviewPlayer.PreviewStopped += OnLibraryPreviewStopped;

        // The header cue pickers follow every mix-point and cue change (drags, nudges, re-plans, cue edits).
        this.WhenAnyValue(x => x.SourceTriggerSeconds, x => x.NudgeSeconds, x => x.OutgoingCues)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(OutgoingMixCue)));
        this.WhenAnyValue(x => x.TargetTriggerSeconds, x => x.IncomingCues)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(IncomingMixCue)));
        InitUserPresets(serviceProvider); // "My presets" (#204 D5)
        SelectBarsCommand = ReactiveCommand.Create<int>(bars => LengthBars = bars);
        // DurationBars is also set straight on the field by the structure planner and pair loading,
        // which then raise DurationBars — follow that notification rather than every assignment.
        PropertyChanged += (_, e) => { if (e.PropertyName is nameof(DurationBars) or nameof(LiveModel)) RaiseLength(); };
        // One beat at the outgoing tempo (falls back to 0.25 s when the BPM is unknown), so a mix
        // point that sits on a cue stays on the beat grid when nudged.
        NudgeBackCommand = ReactiveCommand.Create(() => { RecordMixPointUndo(); NudgeSeconds -= BeatSeconds(OutgoingBpm); });
        NudgeForwardCommand = ReactiveCommand.Create(() => { RecordMixPointUndo(); NudgeSeconds += BeatSeconds(OutgoingBpm); });
        NudgeIncomingBackCommand = ReactiveCommand.Create(() => { RecordMixPointUndo(); TargetTriggerSeconds = Math.Max(0, TargetTriggerSeconds - BeatSeconds(IncomingBpm)); });
        NudgeIncomingForwardCommand = ReactiveCommand.Create(() => { RecordMixPointUndo(); TargetTriggerSeconds += BeatSeconds(IncomingBpm); });
        PlayCommand = ReactiveCommand.CreateFromTask(PlayPreviewAsync, this.WhenAnyValue(x => x.IsPlaying, playing => !playing));
        PauseCommand = ReactiveCommand.Create(() => _previewPlayer.StopPreview());
        TogglePreviewCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (IsPlaying) _previewPlayer.StopPreview();
            else await PlayPreviewAsync();
        });
        ForgetSavedTransitionCommand = ReactiveCommand.CreateFromTask(ForgetSavedTransitionAsync,
            this.WhenAnyValue(x => x.HasSavedTransition));
        CancelCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            _previewPlayer.StopPreview();
            await FlushCueEditsAsync();
            Closed?.Invoke(this, EventArgs.Empty);
        });
        SaveCommand = ReactiveCommand.CreateFromTask(SaveAsync,
            this.WhenAnyValue(x => x.SaveBlockedReason, blocked => string.IsNullOrEmpty(blocked)));
        // Also reachable from the "No transition loaded" empty state (no pair picked yet, so
        // _playlistId is still Guid.Empty) — MainViewModel's handler treats Guid.Empty as "just
        // navigate, nothing to preload" rather than silently no-opping here.
        OpenInFlowBuilderCommand = ReactiveCommand.Create(() =>
        {
            _eventBus.Publish(new OpenFlowBuilderForPlaylistEvent(_playlistId));
        }, this.WhenAnyValue(x => x.IsSetContext, isSet => !isSet)); // a set pair has no playlist to open
        SaveRatingCommand = ReactiveCommand.CreateFromTask(SaveRatingAsync,
            this.WhenAnyValue(x => x.HasLoadedPair));
        // "Fix in Cue Forge" — same load-then-navigate sequence TrackOperationsViewModel uses to
        // jump into Cue Forge for a specific track (ExecuteOpenInCueForge), so a mix that looks
        // wrong here has a one-click path back to the tool that actually edits cue points.
        OpenOutgoingInCueForgeCommand = ReactiveCommand.CreateFromTask(() => OpenTrackInCueForgeAsync(OutgoingTrack));
        OpenIncomingInCueForgeCommand = ReactiveCommand.CreateFromTask(() => OpenTrackInCueForgeAsync(IncomingTrack));
        // "Fix & analyse" — opens the track in Cue Forge and immediately queues a full analysis,
        // so a pair with missing analysis or no cues has a one-click path to being corrected.
        FixOutgoingInCueForgeCommand = ReactiveCommand.CreateFromTask(() => OpenTrackInCueForgeAsync(OutgoingTrack, startFullAnalysis: true));
        FixIncomingInCueForgeCommand = ReactiveCommand.CreateFromTask(() => OpenTrackInCueForgeAsync(IncomingTrack, startFullAnalysis: true));
        // Waveform right-click → "Add cue here": jumps to Cue Forge, adds a real cue at the
        // clicked time, and selects it — a purely ad-hoc waveform click can't set a *good*
        // transition point (it's not beat/phrase aligned), but it's exactly how a user finds
        // where a good cue point SHOULD go, so this is the bridge from "I found the spot" to
        // "now it's a real, manageable cue."
        // Waveform right-click → "Add cue here" now adds the cue right here (switching to edit mode
        // so it can be named and placed) instead of leaving for Cue Forge.
        AddCueToOutgoingInCueForgeCommand = ReactiveCommand.Create<double>(seconds => { IsCueEditMode = true; OutgoingEditor.Session.AddCueAtCommand.Execute(seconds).Subscribe(); });
        AddCueToIncomingInCueForgeCommand = ReactiveCommand.Create<double>(seconds => { IsCueEditMode = true; IncomingEditor.Session.AddCueAtCommand.Execute(seconds).Subscribe(); });
        SelectSourceCueCommand = ReactiveCommand.Create<double>(timestamp => { RecordMixPointUndo(); SourceTriggerSeconds = timestamp; MatchLengthToMixPoints(); });
        SelectTargetCueCommand = ReactiveCommand.Create<double>(timestamp => { RecordMixPointUndo(); TargetTriggerSeconds = timestamp; MatchLengthToMixPoints(); });
        // Plain click (not a drag, not a cue hit) on either waveform's background — auditions
        // that exact point of the individual track so the user can find where a drop/phrase
        // actually lands before deciding where a cue belongs. Independent of the trigger point
        // and of the full crossfade Preview/Pause transport below.
        PreviewSeekOutgoingCommand = ReactiveCommand.Create<double>(seconds => PreviewSeekTrack(OutgoingTrack, seconds));
        PreviewSeekIncomingCommand = ReactiveCommand.Create<double>(seconds => PreviewSeekTrack(IncomingTrack, seconds));
        StopPreviewSeekCommand = ReactiveCommand.Create(StopPreviewSeek);
        ZoomInCommand = ReactiveCommand.Create(() => { WaveformZoomLevel *= 1.5; });
        ZoomOutCommand = ReactiveCommand.Create(() => { WaveformZoomLevel /= 1.5; });
        SaveOutgoingBpmCommand = ReactiveCommand.CreateFromTask(() => SaveBpmAsync(isOutgoing: true));
        SaveIncomingBpmCommand = ReactiveCommand.CreateFromTask(() => SaveBpmAsync(isOutgoing: false));
        ShareMixOutCommand = ReactiveCommand.CreateFromTask(() => ShareMixPointAsync(isOutgoing: true));
        ShareMixInCommand = ReactiveCommand.CreateFromTask(() => ShareMixPointAsync(isOutgoing: false));
    }

    /// <summary>Raised when the user dismisses the editor (Cancel/Dismiss button).</summary>
    public event EventHandler? Closed;

    // TransitionPreviewPlayer.PreviewStopped fires from NAudio's internal WasapiOut playback
    // thread, not the UI thread — setting a bound ReactiveObject property directly from there
    // throws (Avalonia's dispatcher verifies the calling thread) and crashes the whole process
    // the moment a preview finishes playing on its own, not just on an explicit Pause click.
    private void OnPreviewStopped(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(EndPreviewPlayback);

    private void EndPreviewPlayback()
    {
        IsPlaying = false;
        _previewPositionPoll?.Dispose();
        _previewPositionPoll = null;
        _previewPositionSeconds = null;
        RaisePreviewPositionChanged();
        if (!_previewHoldsMainPlayback) return;
        _previewHoldsMainPlayback = false;
        if (MainPlayer is { IsPlaying: false } player) player.TogglePlayPauseCommand.Execute(null);
    }

    private PlayerViewModel? MainPlayer => _serviceProvider.GetService(typeof(PlayerViewModel)) as PlayerViewModel;

    private PlayerViewModel? _heldPlayer;

    /// <summary>
    /// Listening here paused the player, and starts it again afterwards. Unless you start it yourself first:
    /// from then on it is yours, and pausing it later must not be undone when Cue Forge is done.
    /// </summary>
    private void WatchHeldPlayer(PlayerViewModel player)
    {
        StopWatchingHeldPlayer();
        _heldPlayer = player;
        player.PropertyChanged += OnHeldPlayerChanged;
    }

    private void StopWatchingHeldPlayer()
    {
        if (_heldPlayer is { } player) player.PropertyChanged -= OnHeldPlayerChanged;
        _heldPlayer = null;
    }

    private void OnHeldPlayerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerViewModel.IsPlaying) || sender is not PlayerViewModel { IsPlaying: true }) return;
        StopWatchingHeldPlayer();
        _previewHoldsMainPlayback = false;
        OutgoingEditor.ReleaseMainPlayback();
        IncomingEditor.ReleaseMainPlayback();
    }

    /// <summary>The transition preview paused the main player, and starts it again when it ends.</summary>
    private bool _previewHoldsMainPlayback;

    private void OnLibraryPreviewStopped(object? sender, EventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            IsPreviewSeekPlaying = false;
            PreviewSeekStatusText = string.Empty;
        });

    public void Dispose()
    {
        _previewPositionPoll?.Dispose();
        _previewPositionPoll = null;
        StopWatchingHeldPlayer();
        _nowPlaying?.Dispose();
        _protectionChangedSubscription.Dispose();
        _nowPlaying = null;
        _previewPlayer.PreviewStopped -= OnPreviewStopped;
        if (_libraryPreviewPlayer != null) _libraryPreviewPlayer.PreviewStopped -= OnLibraryPreviewStopped;
        OutgoingDeck.Dispose();
        IncomingDeck.Dispose();
        OutgoingEditor.Dispose();
        IncomingEditor.Dispose();
    }

    public PlaylistTrackViewModel? OutgoingTrack { get; private set; }
    public PlaylistTrackViewModel? IncomingTrack { get; private set; }

    /// <summary>True until a track pair is actually loaded — the Mix tab is reachable directly
    /// (it's sticky, like Similar Tracks) without a pair ever having been picked, which used to
    /// render as a silently-empty panel with no indication of what to do next.</summary>
    public bool HasLoadedPair => OutgoingTrack != null && IncomingTrack != null;

    public WaveformAnalysisData? WaveformDataA => OutgoingTrack?.WaveformData;
    public WaveformAnalysisData? WaveformDataB => IncomingTrack?.WaveformData;

    // Live scrub position within each waveform during preview playback isn't wired yet
    // (ITransitionPreviewPlayer doesn't expose a position stream) — instead these mark WHERE
    // the suggested/saved mix-out (A) and mix-in (B) points fall as a fraction of each track's
    // duration, so the waveform playhead visually shows the system's pick rather than sitting
    // at a meaningless fixed spot.
    public float ProgressA
    {
        get
        {
            var duration = OutgoingDurationSeconds;
            // Cue Forge's decks open at the mix point and stay put; each turns its own page (MixDeckViewModel).
            var at = IsInCueForge ? EffectiveSourceTriggerSeconds : _previewPositionSeconds.HasValue
                ? PreviewPlayheadOutgoingSeconds ?? EffectiveSourceTriggerSeconds
                : _liveOutgoingSeconds ?? EffectiveSourceTriggerSeconds;
            return duration > 0 ? (float)Math.Clamp(at / duration, 0.0, 1.0) : 1f;
        }
    }

    public float ProgressB
    {
        get
        {
            var duration = IncomingDurationSeconds;
            var at = IsInCueForge ? TargetTriggerSeconds : _previewPositionSeconds.HasValue
                ? PreviewPlayheadIncomingSeconds ?? TargetTriggerSeconds
                : _liveIncomingSeconds ?? TargetTriggerSeconds;
            return duration > 0 ? (float)Math.Clamp(at / duration, 0.0, 1.0) : 0f;
        }
    }

    private double _outgoingZoomLevel = 4.0;
    private double _incomingZoomLevel = 4.0;

    /// <summary>Both decks' zoom at once (the toolbar's −/+ and MixPreviewComponent's slider).
    /// Reads the outgoing deck; setting it zooms both decks to the same level so the two tracks stay
    /// directly comparable. Each deck can still be zoomed on its own (<see cref="OutgoingZoomLevel"/>,
    /// <see cref="IncomingZoomLevel"/>: per-deck −/+ and Ctrl+wheel). Clamped to WaveformControl's [1,16].</summary>
    public double WaveformZoomLevel
    {
        get => _outgoingZoomLevel;
        set
        {
            var z = Math.Clamp(value, 1.0, 16.0);
            OutgoingZoomLevel = z;
            IncomingZoomLevel = z;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(WaveformViewOffsetMaximum));
        }
    }

    /// <summary>Zoom of the OUTGOING deck only.</summary>
    public double OutgoingZoomLevel
    {
        get => _outgoingZoomLevel;
        set
        {
            var z = Math.Clamp(value, 1.0, 16.0);
            if (Math.Abs(z - _outgoingZoomLevel) < 1e-9) return;
            _outgoingZoomLevel = z;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(WaveformZoomLevel));
            this.RaisePropertyChanged(nameof(WaveformViewOffsetMaximum));
            this.RaisePropertyChanged(nameof(OutgoingViewOffset));
        }
    }

    /// <summary>Zoom of the INCOMING deck only.</summary>
    public double IncomingZoomLevel
    {
        get => _incomingZoomLevel;
        set
        {
            var z = Math.Clamp(value, 1.0, 16.0);
            if (Math.Abs(z - _incomingZoomLevel) < 1e-9) return;
            _incomingZoomLevel = z;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IncomingViewOffset));
        }
    }

    /// <summary>Highest valid ViewOffset at the shared zoom — MixPreviewComponent's pan slider Maximum.</summary>
    public double WaveformViewOffsetMaximum => MaxViewOffset(WaveformZoomLevel);

    private static double MaxViewOffset(double zoom) => Math.Max(0.0, 1.0 - (1.0 / zoom));

    private double? _outgoingManualOffset;
    /// <summary>Scrolls the zoomed OUTGOING waveform. Defaults to centering on the current mix-out
    /// trigger point; the user can pan it (drag the waveform background, or the pan slider in
    /// MixPreviewComponent.axaml) to line up a feature against the INCOMING deck. Any new trigger
    /// point (cue click/Nudge) or "Center on mix point" clears the manual pan so the view re-centers.</summary>
    public double OutgoingViewOffset
    {
        // Re-clamped on read, not just on write: a manual offset set at one zoom level can exceed
        // the maximum after the user zooms back out.
        get => _outgoingManualOffset.HasValue ? Math.Clamp(_outgoingManualOffset.Value, 0.0, MaxViewOffset(OutgoingZoomLevel)) : CenteredViewOffset(ProgressA, OutgoingZoomLevel);
        set
        {
            _outgoingManualOffset = Math.Clamp(value, 0.0, MaxViewOffset(OutgoingZoomLevel));
            this.RaisePropertyChanged();
        }
    }

    private double? _incomingManualOffset;
    /// <summary>Same as <see cref="OutgoingViewOffset"/>, for the INCOMING waveform.</summary>
    public double IncomingViewOffset
    {
        get => _incomingManualOffset.HasValue ? Math.Clamp(_incomingManualOffset.Value, 0.0, MaxViewOffset(IncomingZoomLevel)) : CenteredViewOffset(ProgressB, IncomingZoomLevel);
        set
        {
            _incomingManualOffset = Math.Clamp(value, 0.0, MaxViewOffset(IncomingZoomLevel));
            this.RaisePropertyChanged();
        }
    }

    private static double CenteredViewOffset(float progress, double zoom)
    {
        var halfWindow = 1.0 / (2.0 * zoom);
        return Math.Clamp(progress - halfWindow, 0.0, MaxViewOffset(zoom));
    }

    private string _statusMessage = "Select a preset to preview the transition.";
    public string StatusMessage
    {
        get => _statusMessage;
        set => this.RaiseAndSetIfChanged(ref _statusMessage, value);
    }

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        set => this.RaiseAndSetIfChanged(ref _isPlaying, value);
    }

    // ── Waveform click-to-audition (distinct from IsPlaying/PlayCommand above, which is the
    // full rendered crossfade Preview) ──────────────────────────────────────────────────────
    private bool _isPreviewSeekPlaying;
    public bool IsPreviewSeekPlaying
    {
        get => _isPreviewSeekPlaying;
        set => this.RaiseAndSetIfChanged(ref _isPreviewSeekPlaying, value);
    }

    private string _previewSeekStatusText = string.Empty;
    /// <summary>Which track/time is currently auditioning — shown next to the Stop button so it's
    /// never ambiguous where the sound is coming from.</summary>
    public string PreviewSeekStatusText
    {
        get => _previewSeekStatusText;
        set => this.RaiseAndSetIfChanged(ref _previewSeekStatusText, value);
    }

    private TrackPairCompatibilityScorer.PairScore? _pairScore;

    /// <summary>Pixel width (0-140) for the phase-confidence meter in MixPreviewComponent, driven
    /// by the same harmonic/energy compatibility score the inline track-list badge uses.</summary>
    public double PhaseConfidenceWidth => 140.0 * ((_pairScore?.CombinedScore ?? 0) / 100.0);

    public static IReadOnlyList<string> PresetNames { get; } = TransitionPresetLibrary.PresetNames;
    public static IReadOnlyList<int> DurationBarOptions { get; } = new[] { 4, 8, 16, 32 };

    // Structure of both decks (sections, drops, vocals), for the planned presets. Null until
    // loaded or when a track isn't analysed — then those presets fall back to the old suggestion.
    private SLSKDONET.Engine.Transitions.TrackStructure? _outStructure, _inStructure;

    /// <summary>Where each deck's track has vocals, for the bar under its waveform; null when not measured.</summary>
    public IReadOnlyList<SLSKDONET.Engine.Analysis.VocalSection>? OutgoingVocalSections => _outStructure?.VocalSections;
    public IReadOnlyList<SLSKDONET.Engine.Analysis.VocalSection>? IncomingVocalSections => _inStructure?.VocalSections;

    internal static void FillMissingLength(PlaylistTrackViewModel? track, SLSKDONET.Engine.Transitions.TrackStructure? structure)
    {
        if (track?.WaveformData is { DurationSeconds: <= 0 } waveform && structure is { DurationSeconds: > 0 })
            waveform.DurationSeconds = structure.DurationSeconds;
    }

    private void ApplyStructureToDecks()
    {
        // Rows without a stored length (about 9 % of a real library) got a 0 s deck: no mix region, cue markers or
        // vocal bar. The analysis knows the length.
        FillMissingLength(OutgoingTrack, _outStructure);
        FillMissingLength(IncomingTrack, _inStructure);
        this.RaisePropertyChanged(nameof(OutgoingDurationSeconds));
        this.RaisePropertyChanged(nameof(IncomingDurationSeconds));
        this.RaisePropertyChanged(nameof(OutgoingVocalSections));
        this.RaisePropertyChanged(nameof(IncomingVocalSections));
        this.RaisePropertyChanged(nameof(CanMeasureOutgoingVocals));
        this.RaisePropertyChanged(nameof(CanMeasureIncomingVocals));
    }

    private string _selectedPreset = "Auto";
    public string SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            // A preset set from outside is the user's choice; ApplyStructurePlan("Auto") marks its own pick.
            _autoPickedPreset = false;
            bool presetChanged = !string.Equals(_selectedPreset, value, StringComparison.Ordinal);
            this.RaiseAndSetIfChanged(ref _selectedPreset, value);
            if (presetChanged) ClearFaderShapeOverrides();
            this.RaisePropertyChanged(nameof(IsCustomMode));
            this.RaisePropertyChanged(nameof(SelectedPresetDescription));
            // Auto / Rolling / Relaxed / Drop Sync are timed from the track structure: picking one
            // moves the mix-out/mix-in points and length to where that transition belongs.
            if (TransitionPresetLibrary.IsStructurePlanned(value) && ApplyStructurePlan(value)) return;
            RebuildLiveModel();
        }
    }

    public bool IsCustomMode => SelectedPreset == "Custom";

    // Two-way IsChecked targets for the 4/8/16/32 segmented control (compiled bindings, no converter).
    public bool IsBars4 { get => LengthBars == 4; set { if (value) LengthBars = 4; } }
    public bool IsBars8 { get => LengthBars == 8; set { if (value) LengthBars = 8; } }
    public bool IsBars16 { get => LengthBars == 16; set { if (value) LengthBars = 16; } }
    public bool IsBars32 { get => LengthBars == 32; set { if (value) LengthBars = 32; } }

    private int _durationBars = 16;
    public int DurationBars
    {
        get => _durationBars;
        set
        {
            bool barsChanged = _durationBars != value;
            this.RaiseAndSetIfChanged(ref _durationBars, value);
            if (barsChanged) ClearFaderShapeOverrides();
            RebuildLiveModel();
        }
    }

    private double _nudgeSeconds;
    /// <summary>Fine offset (seconds) applied on top of <see cref="SourceTriggerSeconds"/> —
    /// Spotify's Nudge Back/Forward, for hand-correcting the system's suggested mix-out point.</summary>
    public double NudgeSeconds
    {
        get => _nudgeSeconds;
        set
        {
            double view = OutgoingViewOffset;
            this.RaiseAndSetIfChanged(ref _nudgeSeconds, value);
            _outgoingManualOffset = KeptView(view, OutgoingZoomLevel, EffectiveSourceTriggerSeconds, OutgoingDurationSeconds);
            this.RaisePropertyChanged(nameof(EffectiveSourceTriggerSeconds));
            this.RaisePropertyChanged(nameof(SourceTriggerDisplay));
            this.RaisePropertyChanged(nameof(ProgressA));
            this.RaisePropertyChanged(nameof(OutgoingViewOffset));
            RaiseRegionChanged();
            RefreshDirtyState();
        }
    }

    private double _sourceTriggerSeconds;
    /// <summary>Where in the outgoing track (seconds) the mix-out begins — from
    /// <see cref="SLSKDONET.Engine.Transitions.TransitionEngine.OptimizeTransition"/>'s
    /// cue/tempo/key/vocal-aware suggestion, or a saved override.</summary>
    public double SourceTriggerSeconds
    {
        get => _sourceTriggerSeconds;
        set
        {
            double view = OutgoingViewOffset;
            this.RaiseAndSetIfChanged(ref _sourceTriggerSeconds, value);
            _outgoingManualOffset = KeptView(view, OutgoingZoomLevel, EffectiveSourceTriggerSeconds, OutgoingDurationSeconds);
            this.RaisePropertyChanged(nameof(EffectiveSourceTriggerSeconds));
            this.RaisePropertyChanged(nameof(SourceTriggerDisplay));
            this.RaisePropertyChanged(nameof(ProgressA));
            this.RaisePropertyChanged(nameof(OutgoingViewOffset));
            RaiseRegionChanged();
            RefreshDirtyState();
        }
    }

    /// <summary>SourceTriggerSeconds plus any hand Nudge — what Preview/Save actually use.</summary>
    public double EffectiveSourceTriggerSeconds => SourceTriggerSeconds + NudgeSeconds;

    private double _targetTriggerSeconds;
    /// <summary>Where in the incoming track (seconds) playback starts — same suggestion engine;
    /// may land on the track's intro, a Mix-In cue, or its first Drop cue.</summary>
    public double TargetTriggerSeconds
    {
        get => _targetTriggerSeconds;
        set
        {
            double view = IncomingViewOffset;
            this.RaiseAndSetIfChanged(ref _targetTriggerSeconds, value);
            _incomingManualOffset = KeptView(view, IncomingZoomLevel, value, IncomingDurationSeconds);
            this.RaisePropertyChanged(nameof(TargetTriggerDisplay));
            this.RaisePropertyChanged(nameof(ProgressB));
            this.RaisePropertyChanged(nameof(IncomingViewOffset));
            RaiseRegionChanged();
            RefreshDirtyState();
        }
    }

    public string SourceTriggerDisplay => FormatTimestamp(EffectiveSourceTriggerSeconds);
    public string TargetTriggerDisplay => FormatTimestamp(TargetTriggerSeconds);

    private static string FormatTimestamp(double seconds) =>
        NumFormat.Duration(Math.Max(0, seconds));

    private string _transitionPointReasoning = string.Empty;
    /// <summary>Human-readable explanation of why these particular trigger points were chosen
    /// (tempo jump, harmonic clash, vocal overlap, etc.) — surfaces the system's reasoning
    /// instead of a black-box "Auto" pick.</summary>
    public string TransitionPointReasoning
    {
        get => _transitionPointReasoning;
        set => this.RaiseAndSetIfChanged(ref _transitionPointReasoning, value);
    }

    // ── Custom-mode overrides (null = use the preset's default) ──────────────────────────
    private float? _customEchoDecayFactor;
    public float? CustomEchoDecayFactor { get => _customEchoDecayFactor; set { this.RaiseAndSetIfChanged(ref _customEchoDecayFactor, value); RebuildLiveModel(); } }

    private float? _customFilterStartFrequency;
    public float? CustomFilterStartFrequency { get => _customFilterStartFrequency; set { this.RaiseAndSetIfChanged(ref _customFilterStartFrequency, value); RebuildLiveModel(); } }

    private float? _customFilterEndFrequency;
    public float? CustomFilterEndFrequency { get => _customFilterEndFrequency; set { this.RaiseAndSetIfChanged(ref _customFilterEndFrequency, value); RebuildLiveModel(); } }

    private float? _customWaveDuckDepth;
    /// <summary>Custom-mode override for the "Wave" preset's rhythmic duck depth (0-1); null = preset default.</summary>
    public float? CustomWaveDuckDepth { get => _customWaveDuckDepth; set { this.RaiseAndSetIfChanged(ref _customWaveDuckDepth, value); RebuildLiveModel(); } }

    private bool? _customFilterSweepRising;
    /// <summary>Custom-mode override for the "Rise" preset's sweep direction — true sweeps the
    /// incoming track up (energy build into the drop) instead of the outgoing track down; null =
    /// preset default.</summary>
    public bool? CustomFilterSweepRising { get => _customFilterSweepRising; set { this.RaiseAndSetIfChanged(ref _customFilterSweepRising, value); RebuildLiveModel(); } }

    // ── Custom-mode EQ band swap ("Blend" preset's bass-handover technique) — which bands swap
    // from outgoing to incoming, and where the crossovers sit. Null = preset default (Low only).
    private bool? _customEqSwapLow;
    public bool? CustomEqSwapLow { get => _customEqSwapLow; set { this.RaiseAndSetIfChanged(ref _customEqSwapLow, value); RebuildLiveModel(); } }

    private bool? _customEqSwapMid;
    public bool? CustomEqSwapMid { get => _customEqSwapMid; set { this.RaiseAndSetIfChanged(ref _customEqSwapMid, value); RebuildLiveModel(); } }

    private bool? _customEqSwapHigh;
    public bool? CustomEqSwapHigh { get => _customEqSwapHigh; set { this.RaiseAndSetIfChanged(ref _customEqSwapHigh, value); RebuildLiveModel(); } }

    private float? _customEqLowCrossoverHz;
    public float? CustomEqLowCrossoverHz { get => _customEqLowCrossoverHz; set { this.RaiseAndSetIfChanged(ref _customEqLowCrossoverHz, value); RebuildLiveModel(); } }

    private float? _customEqHighCrossoverHz;
    public float? CustomEqHighCrossoverHz { get => _customEqHighCrossoverHz; set { this.RaiseAndSetIfChanged(ref _customEqHighCrossoverHz, value); RebuildLiveModel(); } }

    // ── Custom-mode "Double Drop" loop — loops a bar-aligned tail of the outgoing track once or
    // twice before crossfading into the incoming track's own drop. Null/false = off (plain
    // crossfade at this window). ──────────────────────────────────────────────────────────
    private bool? _customLoopEnabled;
    public bool? CustomLoopEnabled { get => _customLoopEnabled; set { this.RaiseAndSetIfChanged(ref _customLoopEnabled, value); RebuildLiveModel(); } }

    private int? _customLoopBars;
    public int? CustomLoopBars { get => _customLoopBars; set { this.RaiseAndSetIfChanged(ref _customLoopBars, value); RebuildLiveModel(); } }

    private int? _customLoopRepeats;
    public int? CustomLoopRepeats { get => _customLoopRepeats; set { this.RaiseAndSetIfChanged(ref _customLoopRepeats, value); RebuildLiveModel(); } }

    // ── Per-pair fader-shape overrides (null = the preset's own point) ────────────────────
    // Set by dragging the overlay's handles. The points are shares of the blend window, so they
    // are cleared when the technique or the bar length changes (the shape underneath is different).
    private float? _djFaderIncomingStartGain;
    private double? _djFaderRiseStart;
    private double? _djFaderRiseEnd;
    private double? _djFaderBassSwap;
    private double? _djFaderOutgoingFadeStart;
    /// <summary>The points a plan set because it holds for a vocal. While the pair still has exactly these, the
    /// next plan replaces them; once the DJ drags one, they are the DJ's and a re-plan leaves them alone.</summary>
    private DjFaderShape? _plannedFaderShape;

    private bool FaderShapeIsPlanned => _plannedFaderShape is { } p && _djFaderIncomingStartGain == null
        && _djFaderRiseStart == p.RiseStart && _djFaderRiseEnd == p.RiseEnd
        && _djFaderBassSwap == p.BassSwap && _djFaderOutgoingFadeStart == p.OutgoingFadeStart;

    private bool HasFaderShapeOverrides =>
        _djFaderIncomingStartGain.HasValue || _djFaderRiseStart.HasValue || _djFaderRiseEnd.HasValue ||
        _djFaderBassSwap.HasValue || _djFaderOutgoingFadeStart.HasValue;

    private void ClearFaderShapeOverrides()
    {
        if (!HasFaderShapeOverrides) return;
        _djFaderIncomingStartGain = null;
        _djFaderRiseStart = null;
        _djFaderRiseEnd = null;
        _djFaderBassSwap = null;
        _djFaderOutgoingFadeStart = null;
        // Older undo states carry the cleared points (and the old technique's mix points): an undo
        // after a technique / length change must not bring them back.
        ClearMixPointUndo();
    }

    /// <summary>The dragged points win over the preset's defaults; Normalised keeps them in order.</summary>
    private void ApplyFaderShapeOverrides()
    {
        if (LiveModel.EqDjShape is not { } preset || !HasFaderShapeOverrides) return;
        LiveModel.EqDjShape = new DjFaderShape(
            _djFaderIncomingStartGain ?? preset.IncomingStartGain,
            _djFaderRiseStart ?? preset.RiseStart,
            _djFaderRiseEnd ?? preset.RiseEnd,
            _djFaderBassSwap ?? preset.BassSwap,
            _djFaderOutgoingFadeStart ?? preset.OutgoingFadeStart).Normalised();
    }

    // ── Cue-point picking (click a marker on either waveform to set it as the transition's
    // trigger point, overriding the suggestion engine) ─────────────────────────────────────
    private IEnumerable<OrbitCue> _outgoingCues = Array.Empty<OrbitCue>();
    public IEnumerable<OrbitCue> OutgoingCues { get => _outgoingCues; private set => this.RaiseAndSetIfChanged(ref _outgoingCues, value); }

    private IEnumerable<OrbitCue> _incomingCues = Array.Empty<OrbitCue>();
    public IEnumerable<OrbitCue> IncomingCues { get => _incomingCues; private set => this.RaiseAndSetIfChanged(ref _incomingCues, value); }

    /// <summary>
    /// The outgoing cue the mix-out sits on (null = between cues, "custom"). Picking one in the
    /// header puts the mix-out exactly on it — after editing cues in Cue Forge, one pick re-aligns
    /// the transition instead of nudging beat by beat. Undoable like every mix-point change.
    /// </summary>
    public OrbitCue? OutgoingMixCue
    {
        get => _resyncingPicker == nameof(OutgoingMixCue) ? null : OutgoingEditor.Session.Cues.FirstOrDefault(c => !c.IsLoop && Math.Abs(c.Timestamp - EffectiveSourceTriggerSeconds) < 0.05);
        set
        {
            if (value == null) { if (_resyncingPicker == null) RestatePickerSelection(nameof(OutgoingMixCue)); return; }
            if (!HasLoadedPair || Math.Abs(value.Timestamp - EffectiveSourceTriggerSeconds) < 1e-6) return;
            RecordMixPointUndo();
            _nudgeSeconds = 0;
            this.RaisePropertyChanged(nameof(NudgeSeconds));
            SourceTriggerSeconds = value.Timestamp;
            MatchLengthToMixPoints();
            StatusMessage = $"Mix-out on {value.Name} ({FormatTimestamp(value.Timestamp)})";
        }
    }

    /// <summary>The incoming cue the mix-in sits on (null = between cues); picking one moves the mix-in there.</summary>
    public OrbitCue? IncomingMixCue
    {
        get => _resyncingPicker == nameof(IncomingMixCue) ? null : IncomingEditor.Session.Cues.FirstOrDefault(c => !c.IsLoop && Math.Abs(c.Timestamp - TargetTriggerSeconds) < 0.05);
        set
        {
            if (value == null) { if (_resyncingPicker == null) RestatePickerSelection(nameof(IncomingMixCue)); return; }
            if (!HasLoadedPair || Math.Abs(value.Timestamp - TargetTriggerSeconds) < 1e-6) return;
            RecordMixPointUndo();
            TargetTriggerSeconds = value.Timestamp;
            MatchLengthToMixPoints();
            StatusMessage = $"Mix-in on {value.Name} ({FormatTimestamp(value.Timestamp)})";
        }
    }

    /// <summary>
    /// A ComboBox clears its selection a moment after its item list is replaced (re-opening a pair,
    /// any cue refresh) and writes that null back here; the mix point didn't move, so say again which
    /// cue it sits on once the ComboBox has finished, or the header shows "between cues" while the
    /// mix point is on a cue (2026-11-28 test-drive).
    /// Raising the same cue again isn't enough: Avalonia's binding skips a value identical to the one
    /// it last pushed, and it still thinks the ComboBox holds that cue. So announce "no cue" for a
    /// moment (null writes back during it are ignored), then the real cue, which the binding pushes.
    /// </summary>
    private void RestatePickerSelection(string propertyName)
    {
        if (Avalonia.Application.Current == null) { ResyncPicker(propertyName); return; }
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ResyncPicker(propertyName), Avalonia.Threading.DispatcherPriority.Background);
    }

    private string? _resyncingPicker;

    private void ResyncPicker(string propertyName)
    {
        _resyncingPicker = propertyName;
        try { this.RaisePropertyChanged(propertyName); }
        finally { _resyncingPicker = null; }
        this.RaisePropertyChanged(propertyName);
    }

    private bool _mixCuesOnly = true;
    /// <summary>Focused transition view: show only shared Mix-In / Mix-Out cues (including legacy
    /// generated labels). All Workstation cues remain intact and return in edit mode or on toggle.</summary>
    public bool MixCuesOnly
    {
        get => _mixCuesOnly;
        set
        {
            this.RaiseAndSetIfChanged(ref _mixCuesOnly, value);
            this.RaisePropertyChanged(nameof(CueFilterButtonText));
            RefreshCueViews();
        }
    }

    public string CueFilterButtonText => MixCuesOnly ? "Showing mix cues" : "Showing all cues";

    private void RefreshCueViews()
    {
        OutgoingCues = VisibleCues(OutgoingEditor.Session.Cues).ToList();
        IncomingCues = VisibleCues(IncomingEditor.Session.Cues).ToList();
        RefreshCueRails();
        RefreshMissingCues();
        RefreshOverlay(); // it draws both tracks' cues
        RefreshLoopOptions();
        RaiseChain();
    }

    // The last cue move that took a mix point along, per track, so undoing the move brings it back.
    private (double From, double To)? _outgoingCueMove, _incomingCueMove;

    private void MoveMixPoint(bool isOutgoing, double seconds)
    {
        if (!isOutgoing) { TargetTriggerSeconds = seconds; return; }
        _nudgeSeconds = 0;
        this.RaisePropertyChanged(nameof(NudgeSeconds));
        SourceTriggerSeconds = seconds;
    }

    /// <summary>Moving the cue a mix point sits on moves the mix point with it.</summary>
    private void FollowMovedCue(bool isOutgoing, double from, double to)
    {
        if (CueMoveFollower?.Invoke(isOutgoing, from, to) == true) return;
        if (Math.Abs((isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds) - from) >= 0.01) return;
        if (isOutgoing) _outgoingCueMove = (from, to); else _incomingCueMove = (from, to);
        MoveMixPoint(isOutgoing, to);
    }

    /// <summary>Undo and redo of that move: the mix point goes to whichever end the cue is at now.</summary>
    private void FollowUndoneCueMove(bool isOutgoing)
    {
        if ((isOutgoing ? _outgoingCueMove : _incomingCueMove) is not { } move) return;
        var deck = isOutgoing ? OutgoingEditor : IncomingEditor;
        double at = isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds;
        double other = Math.Abs(at - move.To) < 0.01 ? move.From : Math.Abs(at - move.From) < 0.01 ? move.To : double.NaN;
        if (double.IsNaN(other) || FindCue(deck, at) != null || FindCue(deck, other) == null) return;
        MoveMixPoint(isOutgoing, other);
    }

    private IEnumerable<OrbitCue> VisibleCues(IEnumerable<OrbitCue> cues) =>
        MixCuesOnly && !IsCueEditMode ? cues.Where(c => c.IsMixPoint) : cues;

    // ── In-place cue editing ─────────────────────────────────────────────────────────────
    public TrackCueEditorViewModel OutgoingEditor { get; }
    public TrackCueEditorViewModel IncomingEditor { get; }

    private bool _isCueEditMode;
    /// <summary>Edit mode: cues can be dragged, clicking one selects it for editing, and each deck
    /// shows its cue inspector. Off: clicking a cue only plays from it.</summary>
    public bool IsCueEditMode
    {
        get => _isCueEditMode;
        set
        {
            this.RaiseAndSetIfChanged(ref _isCueEditMode, value);
            this.RaisePropertyChanged(nameof(CueFlagTip));
            this.RaisePropertyChanged(nameof(CuesAreDraggable));
            RefreshCueViews();
            if (!value) { OutgoingEditor.EndAudition(); IncomingEditor.EndAudition(); }
        }
    }

    private bool _isInCueForge;
    /// <summary>Shown as Cue Forge's Mix view (#911 CM1): cues can always be dragged there and all of
    /// them are shown. Auto-Mix and the side panel only pick mix points until "Edit cues" is on.</summary>
    public bool IsInCueForge
    {
        get => _isInCueForge;
        set
        {
            if (_isInCueForge == value) return;
            this.RaiseAndSetIfChanged(ref _isInCueForge, value);
            this.RaisePropertyChanged(nameof(CuesAreDraggable));
            this.RaisePropertyChanged(nameof(CueFlagTip));
            this.RaisePropertyChanged(nameof(OpenCuesLabel));
            if (value) MixCuesOnly = false;
            this.RaisePropertyChanged(nameof(ZoomInTip));
            foreach (var session in new[] { OutgoingEditor.Session, IncomingEditor.Session })
            {
                // As in the Cues view: a drag snaps under the pointer (Shift = free) and doesn't start playing.
                session.SnapOnDragRelease = !value;
                session.AuditionAfterEdits = !value;
                session.SnapResolution = value ? "Beat" : "Bar";
            }
        }
    }

    public bool CuesAreDraggable => IsCueEditMode || IsInCueForge;

    /// <summary>The deck button that opens the track on its own.</summary>
    public string OpenCuesLabel => IsInCueForge ? "Open this track" : "Cue Forge";

    public ReactiveCommand<Unit, Unit> ShareMixOutCommand { get; }
    public ReactiveCommand<Unit, Unit> ShareMixInCommand { get; }

    /// <summary>The deck whose cue was selected last — the one the arrow keys fine-tune.</summary>
    public TrackCueEditorViewModel? ActiveEditor
    {
        get => _activeEditor;
        private set
        {
            if (ReferenceEquals(_activeEditor, value)) return;
            _activeEditor = value;
            OutgoingDeck?.RaiseIsActive();
            IncomingDeck?.RaiseIsActive();
        }
    }
    private TrackCueEditorViewModel? _activeEditor;

    /// <summary>"-beat"/"+beat" (←/→), "-bar"/"+bar" (Shift), "-fine"/"+fine" (Ctrl, 10 ms).</summary>
    public ReactiveCommand<string, Unit> NudgeActiveCueCommand { get; }
    /// <summary>"d", "1" or "2" — see the constructor.</summary>
    public ReactiveCommand<string, Unit> DropKeyCommand { get; }
    public ReactiveCommand<double, Unit> OutgoingCueClickedCommand { get; }
    public ReactiveCommand<double, Unit> IncomingCueClickedCommand { get; }

    /// <summary>Tooltip of the deck waveforms' cue flags.</summary>
    public string CueFlagTip => CuesAreDraggable
        ? "Click to play from here · drag to move · right-click to mix here"
        : "Click to play from here · right-click to mix here";

    private static OrbitCue? FindCue(TrackCueEditorViewModel deck, double seconds) =>
        deck.Session.Cues.Where(c => Math.Abs(c.Timestamp - seconds) < 0.01).OrderBy(c => Math.Abs(c.Timestamp - seconds)).FirstOrDefault();

    /// <summary>A cue flag or chip was clicked: select it and play from it, so a cue can be checked by
    /// ear. The mix point stays where it is; the Mix-out / Mix-in list, "Mix out here" (right-click)
    /// and dragging the marker move it. A running transition preview stops first: one audio source
    /// at a time.</summary>
    private void OnCueClicked(TrackCueEditorViewModel deck, OrbitCue? cue)
    {
        if (cue == null) return;
        if (IsPlaying) _previewPlayer.StopPreview();
        (ReferenceEquals(deck, OutgoingEditor) ? IncomingEditor : OutgoingEditor).Session.StopPrelisten();
        deck.Session.PrelistenCue(cue);
        IsPreviewSeekPlaying = deck.Session.PrelisteningCue != null;
        PreviewSeekStatusText = IsPreviewSeekPlaying ? $"Playing {deck.TrackTitle} from {cue.Name} ({FormatTimestamp(cue.Timestamp)})" : string.Empty;
    }

    /// <summary>Space while a cue is being prelistened: stop it. False when nothing was prelistening.</summary>
    public bool StopCuePrelisten()
    {
        bool stopped = OutgoingEditor.Session.StopPrelisten() | IncomingEditor.Session.StopPrelisten();
        if (stopped) { IsPreviewSeekPlaying = false; PreviewSeekStatusText = string.Empty; }
        return stopped;
    }

    // ── Mix-point undo (overlay drag, nudges, cue picks, fader handles) ──────────────────
    private readonly record struct MixPointState(
        double Source, double Nudge, double Target,
        float? IncomingStartGain, double? RiseStart, double? RiseEnd, double? BassSwap, double? OutgoingFadeStart,
        SLSKDONET.Engine.Transitions.HoldLoopSettings? Loop, int Bars);

    private readonly Stack<MixPointState> _mixPointUndo = new();

    private bool _canUndoMixPoint;
    public bool CanUndoMixPoint { get => _canUndoMixPoint; private set => this.RaiseAndSetIfChanged(ref _canUndoMixPoint, value); }

    /// <summary>Undo the last mix-out / mix-in change (Ctrl+Z in the transition editor).</summary>
    public ReactiveCommand<Unit, Unit> UndoMixPointCommand { get; }
    /// <summary>The overlay's drag result: B's new mix-in point (seconds in B, snapped).</summary>
    public ReactiveCommand<double, Unit> SetMixInFromOverlayCommand { get; }
    /// <summary>The overlay's fader-handle drag result: which shape point, and its bar-snapped share of the window.</summary>
    public ReactiveCommand<OverlayFaderDrag, Unit> SetFaderPointFromOverlayCommand { get; }

    private void SetFaderPointFromOverlay(OverlayFaderDrag drag)
    {
        if (!HasLoadedPair || LiveModel.EqDjShape is not { } shape) return;
        double share = Math.Clamp(drag.Share, 0, 1);
        string label;
        switch (drag.Point)
        {
            case OverlayFaderPoint.IncomingFullLevel:
                if (Math.Abs(shape.RiseEnd - share) < 1e-6) return;
                RecordMixPointUndo();
                _djFaderRiseEnd = share;
                label = "B full level";
                break;
            case OverlayFaderPoint.BassSwap:
                if (Math.Abs(shape.BassSwap - share) < 1e-6) return;
                RecordMixPointUndo();
                _djFaderBassSwap = share;
                label = "Bass swap";
                break;
            case OverlayFaderPoint.OutgoingFadeStart:
                if (Math.Abs(shape.OutgoingFadeStart - share) < 1e-6) return;
                RecordMixPointUndo();
                _djFaderOutgoingFadeStart = share;
                label = "A fade start";
                break;
            default:
                return;
        }
        RebuildLiveModel();
        int bars = Math.Max(1, Overlay?.ShapeBars ?? DurationBars);
        int bar = (int)Math.Round(share * bars) + 1;
        StatusMessage = $"{label} moved to bar {bar} · Ctrl+Z to undo";
    }

    private void RecordMixPointUndo() => PushMixPointUndo(CaptureMixPoints());

    private MixPointState CaptureMixPoints() => new(
        SourceTriggerSeconds, NudgeSeconds, TargetTriggerSeconds,
        _djFaderIncomingStartGain, _djFaderRiseStart, _djFaderRiseEnd, _djFaderBassSwap, _djFaderOutgoingFadeStart, _holdLoop, _durationBars);

    private void PushMixPointUndo(MixPointState state)
    {
        if (!HasLoadedPair) return;
        if (_mixPointUndo.Count >= 50)
        {
            var keep = _mixPointUndo.Reverse().Skip(1).ToList();
            _mixPointUndo.Clear();
            foreach (var s in keep) _mixPointUndo.Push(s);
        }
        _mixPointUndo.Push(state);
        CanUndoMixPoint = true;
        _undoOrder.Add(null);
    }

    private void UndoMixPoint()
    {
        if (_mixPointUndo.Count == 0) return;
        var state = _mixPointUndo.Pop();
        _nudgeSeconds = state.Nudge;
        this.RaisePropertyChanged(nameof(NudgeSeconds));
        SourceTriggerSeconds = state.Source;
        TargetTriggerSeconds = state.Target;
        _djFaderIncomingStartGain = state.IncomingStartGain;
        _djFaderRiseStart = state.RiseStart;
        _djFaderRiseEnd = state.RiseEnd;
        _djFaderBassSwap = state.BassSwap;
        _djFaderOutgoingFadeStart = state.OutgoingFadeStart;
        _durationBars = state.Bars;
        this.RaisePropertyChanged(nameof(DurationBars));
        ApplyLoop(state.Loop);
        CanUndoMixPoint = _mixPointUndo.Count > 0;
        StatusMessage = "Mix points, loop and fader shape restored.";
    }

    private void ClearMixPointUndo()
    {
        _mixPointUndo.Clear();
        CanUndoMixPoint = false;
        _undoOrder.RemoveAll(e => e == null);
    }

    // ── Overlay view (A out + B in on one timeline) ──────────────────────────────────────
    private TransitionOverlayModel? _overlay;
    /// <summary>Both tracks on one tempo-corrected timeline, aligned by the mix points; rebuilt
    /// whenever a mix point, nudge, length, preset or tempo changes.</summary>
    public TransitionOverlayModel? Overlay { get => _overlay; private set => this.RaiseAndSetIfChanged(ref _overlay, value); }

    /// <summary>What you listen to on the overlay's timeline (0 = mix-out): the preview, one of the two
    /// tracks on its own, else the player's mix. Null when none of them plays.</summary>
    public double? OverlayPlayheadSeconds => IsPlaying && _previewPositionSeconds is double p
        ? p - _activePreviewLeadInSeconds
        : OutgoingDeck is { IsPlaying: true } a ? LiveOverlaySeconds(Overlay, a.PlayPosition, null)
        : IncomingDeck is { IsPlaying: true } b ? LiveOverlaySeconds(Overlay, null, b.PlayPosition)
        : LiveOverlaySeconds(Overlay, _liveOutgoingSeconds, _liveIncomingSeconds, PlayerLoopedSeconds);

    internal void RaiseOverlayPlayhead() => this.RaisePropertyChanged(nameof(OverlayPlayheadSeconds));

    // The player's own line in the editors, apart from what you listen to there. Also while it is paused.
    public double? PlayerOutgoingSeconds => _lastNowPlaying.SecondsOf(OutgoingTrack?.GlobalId, OutgoingDurationSeconds);
    public double? PlayerIncomingSeconds => _lastNowPlaying.SecondsOf(IncomingTrack?.GlobalId, IncomingDurationSeconds);
    public bool IsPlayerPlaying => _lastNowPlaying.IsPlaying;
    public double? OverlayPlayerSeconds => LiveOverlaySeconds(Overlay, PlayerOutgoingSeconds, PlayerIncomingSeconds, PlayerLoopedSeconds);
    private double PlayerLoopedSeconds => _lastNowPlaying.CurrentHash == OutgoingTrack?.GlobalId ? _lastNowPlaying.LoopedSeconds : 0;

    // ── The app's player (NowPlayingClock) ──────────────────────────────────────────────
    private IDisposable? _nowPlaying;
    private double? _liveOutgoingSeconds;
    private double? _liveIncomingSeconds;

    /// <summary>Where the app's player is in A, or null when it isn't playing A.</summary>
    public double? LiveOutgoingSeconds => _liveOutgoingSeconds;

    /// <summary>Where the app's player is in B (playing it, or mixing it in), or null.</summary>
    public double? LiveIncomingSeconds => _liveIncomingSeconds;

    /// <summary>The player's position on the overlay's shared timeline. A counts first: during the mix
    /// both are playing, and the mix is timed from A's mix-out point.</summary>
    public static double? LiveOverlaySeconds(TransitionOverlayModel? overlay, double? outgoingSeconds, double? incomingSeconds, double looped = 0)
    {
        if (overlay is null) return null;
        if (outgoingSeconds is double a) return overlay.OutgoingSharedTime(a, looped);
        if (incomingSeconds is double b) return (b - overlay.TargetTrigger) / Math.Max(1e-6, overlay.IncomingRate);
        return null;
    }

    private NowPlayingSample _lastNowPlaying = NowPlayingSample.Nothing;

    internal void ApplyNowPlaying(NowPlayingSample sample) => ApplyNowPlaying(sample, force: false);

    private void ApplyNowPlaying(NowPlayingSample sample, bool force)
    {
        bool moved = force || _lastNowPlaying != sample;
        _lastNowPlaying = sample;
        if (moved)
        {
            this.RaisePropertyChanged(nameof(IsPlayerPlaying));
            this.RaisePropertyChanged(nameof(OverlayPlayerSeconds));
        }
        // A track that is only loaded in the player doesn't hold the playhead: that pulled the deck away from its mix point.
        if (!sample.IsPlaying) sample = NowPlayingSample.Nothing;
        double? outgoing = sample.SecondsOf(OutgoingTrack?.GlobalId, OutgoingDurationSeconds);
        double? incoming = sample.SecondsOf(IncomingTrack?.GlobalId, IncomingDurationSeconds);
        if (!force && outgoing == _liveOutgoingSeconds && incoming == _liveIncomingSeconds) return;
        _liveOutgoingSeconds = outgoing;
        _liveIncomingSeconds = incoming;
        this.RaisePropertyChanged(nameof(LiveOutgoingSeconds));
        this.RaisePropertyChanged(nameof(LiveIncomingSeconds));
        this.RaisePropertyChanged(nameof(ProgressA));
        this.RaisePropertyChanged(nameof(ProgressB));
        this.RaisePropertyChanged(nameof(OverlayPlayheadSeconds));
    }

    /// <summary>"16 bars · 30.0 s · B +1.6 %" under the overlay header.</summary>
    public string OverlaySummary => Overlay is not { } o ? string.Empty
        : $"{DescribeWindow(o.ShapeBars)} blend · " + (o.Loop is null ? string.Empty : $"{o.LoopLabel} · ") +
          $"A out {FormatTimestamp(o.SourceTrigger)}–{FormatTimestamp(o.OutgoingTrackTime(o.WindowSeconds))} · B in {FormatTimestamp(o.TargetTrigger)}" +
          (OutgoingBpm > 0 && IncomingBpm > 0 ? $" · B at {o.IncomingRate.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)}×" : string.Empty);

    private string DescribeWindow(int bars)
    {
        // A double drop's incoming track reaches full level on the drop, so the shape says where it is.
        if (SelectedPreset is "Drop Sync" or "Rolling" && LiveModel.EqDjShape is { } shape)
        {
            int runUp = (int)Math.Round(shape.RiseEnd * bars);
            if (runUp > 0 && runUp < bars)
                return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{runUp}-bar run-up + {bars - runUp}-bar overlap");
        }
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bars} bars");
    }

    private void RefreshOverlay()
    {
        if (!HasLoadedPair) { Overlay = null; this.RaisePropertyChanged(nameof(OverlaySummary)); return; }
        var overlay = TransitionOverlayModel.Build(
            OutgoingBpm, IncomingBpm, EffectiveSourceTriggerSeconds, TargetTriggerSeconds, MixSeconds,
            PreviewLeadInSeconds, OutgoingDurationSeconds, IncomingDurationSeconds, IncomingEditor.Session.GridOffset,
            OutgoingAutomationCurve as IReadOnlyList<float>, IncomingAutomationCurve as IReadOnlyList<float>, OverlayMarkers(),
            IncomingPlaybackRate, faderShape: LiveModel.EqDjShape, loop: LoopSpan);
        // Cue snap targets need the overlay's own tempo ratio, so they're added once it exists.
        Overlay = overlay with
        {
            OutgoingCues = overlay.PlaceCues(VisibleCues(OutgoingEditor.Session.Cues), outgoing: true),
            IncomingCues = overlay.PlaceCues(VisibleCues(IncomingEditor.Session.Cues), outgoing: false),
            IncomingSnapCandidates = SLSKDONET.Engine.Transitions.TransitionSnap.BuildCandidates(
                VisibleCues(IncomingEditor.Session.Cues).Select(c => (c.Timestamp, c.Name)),
                VisibleCues(OutgoingEditor.Session.Cues).Select(c => (c.Timestamp, c.Name)),
                overlay.SourceTrigger, overlay.IncomingRate, overlay.IncomingDuration)
        };
        this.RaisePropertyChanged(nameof(OverlaySummary));
        // A new pair or new mix points: place the player's playhead again, even while it is paused
        // (the clock only sends changes).
        ApplyNowPlaying(_lastNowPlaying, force: true);
    }

    /// <summary>EQ hand-over points of the current blend (drawn on the overlay).</summary>
    private IReadOnlyList<OverlayMarker> OverlayMarkers()
    {
        // Without a cue-timed shape the whole mix is stretched over the loop, its hand-over with it.
        double w = LiveModel.EqDjShape is null ? MixSeconds : TransitionWindowSeconds;
        if (LiveModel.Type.ToAutomationType() != SLSKDONET.Services.Audio.TransitionType.EqSwap || w <= 0) return Array.Empty<OverlayMarker>();
        if (LiveModel.EqSwapLow && LiveModel.EqHardLowSwap && LiveModel.EqHardLowSwapAtEnd)
            return new[] { new OverlayMarker(w, "Bass swap") };
        // The fader shape says where its bass swaps; Drop Handover's is three quarters in, not halfway.
        var shape = LiveModel.EqDjShape ?? (LiveModel.EqDropHandoverShape ? DjFaderShape.DropHandover : null);
        if (shape is not null) return new[] { new OverlayMarker(w * shape.BassSwap, "Bass swap") };
        if (LiveModel.EqSwapLow && LiveModel.EqHardLowSwap) return new[] { new OverlayMarker(w * (LiveModel.EqHardLowSwapPoint ?? 0.5), "Bass swap") };
        var bands = new List<string>();
        if (LiveModel.EqSwapLow) bands.Add("low");
        if (LiveModel.EqSwapMid) bands.Add("mid");
        if (LiveModel.EqSwapHigh) bands.Add("high");
        return bands.Count == 0 ? Array.Empty<OverlayMarker>() : new[] { new OverlayMarker(w / 2, "EQ " + string.Join("/", bands) + " cross") };
    }

    /// <summary>Saves unsaved cue edits on both decks (auto-save when leaving a pair or closing).</summary>
    public async Task FlushCueEditsAsync()
    {
        var saved = new List<string>();
        if (await OutgoingEditor.SaveIfDirtyAsync()) saved.Add(OutgoingEditor.TrackTitle);
        if (await IncomingEditor.SaveIfDirtyAsync()) saved.Add(IncomingEditor.TrackTitle);
        if (saved.Count > 0) StatusMessage = $"Auto-saved cues for {string.Join(" and ", saved)}";
        OutgoingEditor.EndAudition();
        IncomingEditor.EndAudition();
    }

    // ── BPM editing ──────────────────────────────────────────────────────────────────────
    private double _outgoingBpm;
    public double OutgoingBpm { get => _outgoingBpm; set { this.RaiseAndSetIfChanged(ref _outgoingBpm, value); RaiseTempoChanged(); } }

    private double _incomingBpm;
    public double IncomingBpm { get => _incomingBpm; set { this.RaiseAndSetIfChanged(ref _incomingBpm, value); RaiseTempoChanged(); } }

    /// <summary>The DSP model built from the current preset/bars/custom-overrides — what Preview and Save both act on.</summary>
    public TransitionModel LiveModel { get; private set; } = new();

    // Automation-curve overlay for the two stacked waveforms (the pink/yellow envelope lines
    // in the reference screenshots), sampled from the same TransitionEngine automation math the
    // live playback engine (AudioPlayerService.AdvanceCrossfade) uses.
    private IEnumerable<float>? _outgoingAutomationCurve;
    public IEnumerable<float>? OutgoingAutomationCurve { get => _outgoingAutomationCurve; private set => this.RaiseAndSetIfChanged(ref _outgoingAutomationCurve, value); }

    private IEnumerable<float>? _incomingAutomationCurve;
    public IEnumerable<float>? IncomingAutomationCurve { get => _incomingAutomationCurve; private set => this.RaiseAndSetIfChanged(ref _incomingAutomationCurve, value); }

    public ReactiveCommand<int, Unit> SelectBarsCommand { get; }
    public ReactiveCommand<Unit, Unit> NudgeBackCommand { get; }
    public ReactiveCommand<Unit, Unit> NudgeForwardCommand { get; }
    public ReactiveCommand<Unit, Unit> NudgeIncomingBackCommand { get; }
    public ReactiveCommand<Unit, Unit> NudgeIncomingForwardCommand { get; }
    /// <summary>Play/stop in one button (the Flow Builder transport).</summary>
    public ReactiveCommand<Unit, Unit> TogglePreviewCommand { get; }
    public ReactiveCommand<Unit, Unit> ForgetSavedTransitionCommand { get; }
    public ReactiveCommand<Unit, Unit> PlayCommand { get; }
    public ReactiveCommand<Unit, Unit> PauseCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCommand { get; }

    /// <summary>"Open in Flow Builder" link — this editor only handles one adjacent pair at a
    /// time; Flow Builder is the full-option editor for the whole playlist. Publishes
    /// <see cref="OpenFlowBuilderForPlaylistEvent"/>, which MainViewModel picks up to navigate
    /// there and preload this playlist.</summary>
    public ReactiveCommand<Unit, Unit> OpenInFlowBuilderCommand { get; }

    /// <summary>"Fix in Cue Forge" links — load the outgoing/incoming track into the CueForgeViewModel
    /// singleton and navigate there, for when this transition's trigger points look wrong and the
    /// underlying cue data needs hand-correcting.</summary>
    public ReactiveCommand<Unit, Unit> OpenOutgoingInCueForgeCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenIncomingInCueForgeCommand { get; }

    /// <summary>Opens a deck in Cue Forge and starts a full analysis for it (see <see cref="AttentionMessage"/>).</summary>
    public ReactiveCommand<Unit, Unit> FixOutgoingInCueForgeCommand { get; }
    public ReactiveCommand<Unit, Unit> FixIncomingInCueForgeCommand { get; }
    public ReactiveCommand<double, Unit> AddCueToOutgoingInCueForgeCommand { get; }
    public ReactiveCommand<double, Unit> AddCueToIncomingInCueForgeCommand { get; }
    public ReactiveCommand<double, Unit> PreviewSeekOutgoingCommand { get; }
    public ReactiveCommand<double, Unit> PreviewSeekIncomingCommand { get; }
    public ReactiveCommand<Unit, Unit> StopPreviewSeekCommand { get; }
    public ReactiveCommand<double, Unit> SelectSourceCueCommand { get; }
    public ReactiveCommand<double, Unit> SelectTargetCueCommand { get; }

    /// <summary>Waveform zoom — shared between both tracks (see <see cref="WaveformZoomLevel"/>)
    /// so a comparison stays apples-to-apples; each ×1.5/÷1.5 step is clamped by the property
    /// setter to WaveformControl's own [1,16] zoom range.</summary>
    public ReactiveCommand<Unit, Unit> ZoomInCommand { get; }
    public ReactiveCommand<Unit, Unit> ZoomOutCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveOutgoingBpmCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveIncomingBpmCommand { get; }

    private Guid _playlistId;

    public async Task LoadPairAsync(Guid playlistId, Guid outgoingPlaylistTrackId, Guid incomingPlaylistTrackId)
    {
        // Claim the newest request before the playlist load. LoadPairCore normally claims it, but
        // two rapid connector clicks can finish their playlist loads out of order. If the older
        // click claimed the generation only after its await, it would become newest and replace
        // the pair the user selected last.
        int generation = ++_loadGeneration;
        StatusMessage = "Loading tracks…";
        var tracks = await _libraryService.LoadPlaylistTracksAsync(playlistId);
        if (generation != _loadGeneration) return;
        var outgoing = tracks.FirstOrDefault(t => t.Id == outgoingPlaylistTrackId);
        var incoming = tracks.FirstOrDefault(t => t.Id == incomingPlaylistTrackId);

        if (outgoing == null || incoming == null)
        {
            _logger.LogWarning("MixTransitionViewModel: could not resolve track pair {Outgoing}->{Incoming} in playlist {Playlist}",
                outgoingPlaylistTrackId, incomingPlaylistTrackId, playlistId);
            StatusMessage = "Couldn't load this track pair.";
            return;
        }

        await LoadPairCoreAsync(playlistId, outgoing, incoming, _transitionRepository, isSet: false, claimedGeneration: generation);
        if (generation == _loadGeneration) ShowDecksAtMixPoints();
    }

    /// <summary>
    /// Loads a pair from track models the caller already holds (Flow Builder's rows). Unlike the
    /// id overload this also works when the two tracks belong to different playlists, e.g. a
    /// bridge track pulled in from another playlist that isn't saved into this one yet.
    /// </summary>
    public Task LoadPairAsync(Guid playlistId, PlaylistTrack outgoing, PlaylistTrack incoming)
        => LoadPairCoreAsync(playlistId, outgoing, incoming, _transitionRepository, isSet: false);

    /// <summary>
    /// Loads two adjacent set slots (Sets page). The transition is read from and saved to the
    /// set's own store, keyed by slot id. Returns false when either track isn't in the library.
    /// </summary>
    public async Task<bool> LoadSetPairAsync(Guid setId, Guid fromSlotId, string fromHash, Guid toSlotId, string toHash)
    {
        if (_serviceProvider.GetService(typeof(SLSKDONET.Services.Sets.SetTransitionRepository)) is not ITransitionRepository setStore)
        {
            _logger.LogError("SetTransitionRepository is not registered; can't edit set transitions");
            StatusMessage = "Set transitions are unavailable right now.";
            return false;
        }

        var fromEntry = await _libraryService.FindLibraryEntryAsync(fromHash);
        var toEntry = await _libraryService.FindLibraryEntryAsync(toHash);
        if (fromEntry is null || toEntry is null)
        {
            StatusMessage = "Both tracks need to be in your library to edit their transition.";
            return false;
        }

        await LoadPairCoreAsync(setId, ToTrackModel(fromEntry, fromSlotId, setId), ToTrackModel(toEntry, toSlotId, setId), setStore, isSet: true);
        return true;
    }

    /// <summary>Why an ad-hoc pair (two Library tracks, #204) can't be saved.</summary>
    public const string AdHocSaveBlockedReason =
        "Not saved: these two tracks aren't next to each other in a playlist or set. Preview and rate the transition here, or add both to a set to keep the arrangement.";

    /// <summary>
    /// Loads any two library tracks (Library → "Edit transition…", #204 AdHoc). Preview, mix
    /// points and the rating work as everywhere; the arrangement has no playlist or set to be
    /// saved in, so Save is blocked with <see cref="AdHocSaveBlockedReason"/> instead of pretending.
    /// It starts from what was last saved for the pair elsewhere, like set pairs do.
    /// </summary>
    public async Task<bool> LoadAdHocPairAsync(string fromHash, string toHash)
    {
        var fromEntry = await _libraryService.FindLibraryEntryAsync(fromHash);
        var toEntry = await _libraryService.FindLibraryEntryAsync(toHash);
        if (fromEntry is null || toEntry is null)
        {
            StatusMessage = "Both tracks need to be in your library to edit their transition.";
            return false;
        }

        await LoadPairCoreAsync(Guid.Empty, ToTrackModel(fromEntry, Guid.NewGuid(), Guid.Empty), ToTrackModel(toEntry, Guid.NewGuid(), Guid.Empty),
            new UnsavedTransitionStore(), isSet: false);
        SaveBlockedReason = AdHocSaveBlockedReason;
        return true;
    }

    /// <summary>The store of an ad-hoc pair: nothing saved, nothing to load (Save is blocked).</summary>
    private sealed class UnsavedTransitionStore : ITransitionRepository
    {
        public Task<SLSKDONET.Models.Timeline.PlaylistTrackTransition?> GetTransitionAsync(Guid outgoingPlaylistTrackId, Guid incomingPlaylistTrackId) =>
            Task.FromResult<SLSKDONET.Models.Timeline.PlaylistTrackTransition?>(null);
        public Task<List<SLSKDONET.Models.Timeline.PlaylistTrackTransition>> GetTransitionsForPlaylistAsync(Guid playlistId) =>
            Task.FromResult(new List<SLSKDONET.Models.Timeline.PlaylistTrackTransition>());
        public Task UpsertTransitionAsync(SLSKDONET.Models.Timeline.PlaylistTrackTransition transition) =>
            throw new InvalidOperationException(AdHocSaveBlockedReason);
        public Task DeleteTransitionAsync(Guid outgoingPlaylistTrackId, Guid incomingPlaylistTrackId) => Task.CompletedTask;
    }
    /// <summary>A track model for a set slot: the slot id stands in for the playlist-track id.</summary>
    private static PlaylistTrack ToTrackModel(LibraryEntry entry, Guid slotId, Guid setId) => new()
    {
        Id = slotId,
        PlaylistId = setId,
        TrackUniqueHash = entry.UniqueHash,
        Title = entry.Title,
        Artist = entry.Artist,
        Album = entry.Album,
        ResolvedFilePath = entry.FilePath,
        Status = TrackStatus.Downloaded,
        Format = entry.Format,
        Bitrate = entry.Bitrate,
        BPM = entry.BPM,
        MusicalKey = entry.MusicalKey,
        Energy = entry.Energy,
        CanonicalDuration = entry.CanonicalDuration,
        // The decks draw from these bands (resolved from analysis by the library service).
        WaveformData = entry.WaveformData,
        RmsData = entry.RmsData,
        LowData = entry.LowData,
        MidData = entry.MidData,
        HighData = entry.HighData,
    };

    // ── Rating (rebuild plan P3.3): what the DJ thinks of this pair, into the knowledge graph ──

    public ReactiveCommand<Unit, Unit> SaveRatingCommand { get; }

    private string _ratingFromHash = string.Empty;
    private string _ratingToHash = string.Empty;

    private double _ratingDraft = 70;
    /// <summary>0-100: how well this transition works.</summary>
    public double RatingDraft
    {
        get => _ratingDraft;
        set
        {
            this.RaiseAndSetIfChanged(ref _ratingDraft, Math.Round(Math.Clamp(value, 0, 100)));
            this.RaisePropertyChanged(nameof(RatingDraftText));
        }
    }

    public string RatingDraftText => RatingDraft.ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    private bool _ratingWorkedLive;
    /// <summary>Also record that this transition was played in front of a crowd.</summary>
    public bool RatingWorkedLive { get => _ratingWorkedLive; set => this.RaiseAndSetIfChanged(ref _ratingWorkedLive, value); }

    private string _ratingSummaryText = SLSKDONET.Services.KnowledgeLifecycle.TransitionRatingSummary.None.Text;
    public string RatingSummaryText { get => _ratingSummaryText; private set => this.RaiseAndSetIfChanged(ref _ratingSummaryText, value); }

    private SLSKDONET.Services.KnowledgeLifecycle.ITransitionRatingService? RatingService =>
        _serviceProvider.GetService(typeof(SLSKDONET.Services.KnowledgeLifecycle.ITransitionRatingService))
            as SLSKDONET.Services.KnowledgeLifecycle.ITransitionRatingService;

    private async Task LoadRatingAsync(int generation)
    {
        if (RatingService is not { } ratings)
            return;
        try
        {
            var summary = await ratings.GetAsync(_ratingFromHash, _ratingToHash);
            if (generation != _loadGeneration)
                return;
            RatingSummaryText = summary.Text;
            if (summary.LastRating is double last)
                RatingDraft = last;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't read ratings for {From}->{To}", _ratingFromHash, _ratingToHash);
            RatingSummaryText = "Couldn't load earlier ratings.";
        }
    }

    /// <summary>What kind of move the current transition is (D5 intent tag): ratings attach to that edge.</summary>
    public SLSKDONET.Services.Transitions.TransitionIntent CurrentIntent =>
        SLSKDONET.Services.Transitions.TransitionIntents.Of(LiveModel.Type, SelectedPreset);

    private async Task SaveRatingAsync()
    {
        // Epic #517 / FO1e (#522): core playlist editor never writes into TransitionKnowledge — Sets only.
        if (!IsSetContext)
            return;

        if (RatingService is not { } ratings)
        {
            StatusMessage = "Rating isn't available right now.";
            return;
        }
        try
        {
            var intent = CurrentIntent;
            var summary = await ratings.RateAsync(_ratingFromHash, _ratingToHash, RatingDraft, RatingWorkedLive, intent);
            RatingSummaryText = summary.Text;
            RatingWorkedLive = false;
            StatusMessage = $"Rating {RatingDraftText} saved for this {SLSKDONET.Services.Transitions.TransitionIntents.Label(intent).ToLowerInvariant()}.";
            RatingSaved?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save rating for {From}->{To}", _ratingFromHash, _ratingToHash);
            StatusMessage = $"Couldn't save the rating: {ex.Message}";
        }
    }

    /// <summary>Raised after a rating is stored (hosts refresh their evidence badges).</summary>
    public event EventHandler? RatingSaved;

    private bool _isSetContext;
    /// <summary>True when the loaded pair belongs to a set (Sets page) rather than a playlist.</summary>
    public bool IsSetContext { get => _isSetContext; private set => this.RaiseAndSetIfChanged(ref _isSetContext, value); }

    private async Task LoadPairCoreAsync(Guid playlistId, PlaylistTrack outgoing, PlaylistTrack incoming,
        ITransitionRepository store, bool isSet, int? claimedGeneration = null)
    {
        int generation = claimedGeneration ?? ++_loadGeneration;
        if (generation != _loadGeneration) return;
        _store = store;
        IsSetContext = isSet;
        ClearMixPointUndo();
        _outgoingCueMove = _incomingCueMove = null;
        // Leaving the previous pair keeps its cue edits; a running preview belongs to the old pair.
        if (IsPlaying) _previewPlayer.StopPreview();
        StopPreviewSeek();
        await FlushCueEditsAsync();
        if (generation != _loadGeneration) return;
        _playlistId = playlistId;
        StatusMessage = "Loading tracks…";

        OutgoingTrack = new PlaylistTrackViewModel(outgoing, _eventBus, _libraryService, _artworkCache);
        IncomingTrack = new PlaylistTrackViewModel(incoming, _eventBus, _libraryService, _artworkCache);
        this.RaisePropertyChanged(nameof(OutgoingTrack));
        this.RaisePropertyChanged(nameof(IncomingTrack));
        this.RaisePropertyChanged(nameof(HasLoadedPair));

        _ratingFromHash = outgoing.TrackUniqueHash;
        _ratingToHash = incoming.TrackUniqueHash;
        RatingWorkedLive = false;
        _ = LoadRatingAsync(generation); // reports its own failures

        await Task.WhenAll(OutgoingTrack.LoadAnalysisDataAsync(), IncomingTrack.LoadAnalysisDataAsync());
        if (generation != _loadGeneration) return;
        this.RaisePropertyChanged(nameof(WaveformDataA));
        this.RaisePropertyChanged(nameof(WaveformDataB));
        this.RaisePropertyChanged(nameof(OutgoingDurationSeconds));
        this.RaisePropertyChanged(nameof(IncomingDurationSeconds));

        _pairScore = TrackPairCompatibilityScorer.Score(
            OutgoingTrack.CamelotDisplay, IncomingTrack.CamelotDisplay,
            OutgoingTrack.Energy, IncomingTrack.Energy);
        this.RaisePropertyChanged(nameof(PhaseConfidenceWidth));

        OutgoingBpm = outgoing.BPM ?? 0.0;
        IncomingBpm = incoming.BPM ?? 0.0;

        // Fetched once here (not inside SuggestTransitionPointsAsync) because the cue markers
        // need to render on both waveforms regardless of whether a saved transition already
        // exists — a saved pair still needs to show its cues so the user can pick a different one.
        List<CuePointEntity> sourceCues;
        List<CuePointEntity> targetCues;
        try
        {
            sourceCues = await _cuePointService.GetByTrackIdAsync(outgoing.TrackUniqueHash);
            targetCues = await _cuePointService.GetByTrackIdAsync(incoming.TrackUniqueHash);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load cue points for {Outgoing}->{Incoming}", outgoing.TrackUniqueHash, incoming.TrackUniqueHash);
            sourceCues = new List<CuePointEntity>();
            targetCues = new List<CuePointEntity>();
        }
        await LoadEditorAsync(OutgoingEditor, outgoing, OutgoingTrack, sourceCues);
        await LoadEditorAsync(IncomingEditor, incoming, IncomingTrack, targetCues);

        PlaylistTrackTransition? saved = null;
        SLSKDONET.Services.Sets.TransitionFromHistory? fromHistory = null;
        if (_serviceProvider.GetService(typeof(SLSKDONET.Services.Transitions.ITransitionResolver)) is SLSKDONET.Services.Transitions.ITransitionResolver resolver)
        {
            try
            {
                var scopeKind = isSet
                    ? SLSKDONET.Data.Entities.TransitionScopeKind.Set
                    : SLSKDONET.Data.Entities.TransitionScopeKind.Playlist;
                var resolved = await resolver.ResolveAsync(
                    scopeKind,
                    playlistId,
                    outgoing.Id,
                    incoming.Id,
                    outgoing.TrackUniqueHash,
                    incoming.TrackUniqueHash,
                    storeOverride: _store);
                if (generation != _loadGeneration) return;
                if (resolved.Source == SLSKDONET.Services.Transitions.ResolvedTransitionSource.Container)
                {
                    saved = resolved.SavedTransition;
                }
                else if (resolved.Source == SLSKDONET.Services.Transitions.ResolvedTransitionSource.PairDefault && resolved.SavedTransition != null)
                {
                    fromHistory = new SLSKDONET.Services.Sets.TransitionFromHistory(
                        resolved.SavedTransition,
                        resolved.EarlierMixSourceName ?? (resolved.EarlierMixIsSet ? "a set" : "a playlist"),
                        resolved.EarlierMixIsSet);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't resolve transition for {Outgoing}->{Incoming}", outgoing.Id, incoming.Id);
            }
        }
        else
        {
            try
            {
                saved = await _store.GetTransitionAsync(outgoing.Id, incoming.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't read the saved transition for {Outgoing}->{Incoming}", outgoing.Id, incoming.Id);
            }
            if (generation != _loadGeneration) return;
            // Nothing saved here yet: start from the latest transition saved for these two tracks
            // anywhere else (rebuild plan P3.4). It isn't stored here until the DJ presses Save.
            if (saved == null && _serviceProvider.GetService(typeof(SLSKDONET.Services.Sets.ITransitionHistoryService)) is SLSKDONET.Services.Sets.ITransitionHistoryService history)
            {
                try
                {
                    fromHistory = await history.FindLatestAsync(outgoing.TrackUniqueHash, incoming.TrackUniqueHash, outgoing.Id, incoming.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Couldn't look up earlier transitions for {Outgoing}->{Incoming}", outgoing.TrackUniqueHash, incoming.TrackUniqueHash);
                }
                if (generation != _loadGeneration) return;
            }
        }
        var applied = saved ?? fromHistory?.Transition;
        HasSavedTransition = saved != null;
        _thisPlaylistOnly = saved != null && !saved.UseAsPairDefault;
        this.RaisePropertyChanged(nameof(ThisPlaylistOnly));
        _customEchoDecayFactor = applied?.EchoDecayFactor;
        _customFilterStartFrequency = applied?.FilterStartFrequency;
        _customFilterEndFrequency = applied?.FilterEndFrequency;
        _customWaveDuckDepth = applied?.WaveDuckDepth;
        _customFilterSweepRising = applied?.FilterSweepRising;
        _customEqSwapLow = applied?.EqSwapLow;
        _customEqSwapMid = applied?.EqSwapMid;
        _customEqSwapHigh = applied?.EqSwapHigh;
        _customEqLowCrossoverHz = applied?.EqLowCrossoverHz;
        _customEqHighCrossoverHz = applied?.EqHighCrossoverHz;
        // LoopEnabled isn't its own saved field — Type=="DoubleDrop" IS the saved "loop was on"
        // signal, same as every other preset here.
        _customLoopEnabled = applied?.Type == SLSKDONET.Models.Timeline.TransitionType.DoubleDrop;
        _holdLoop = applied?.HoldLoop;
        _neighbours = null;
        _customLoopBars = _holdLoop is null ? applied?.LoopBars : null;
        _customLoopRepeats = _holdLoop is null ? applied?.LoopRepeats : null;
        _djFaderIncomingStartGain = applied?.DjFaderIncomingStartGain;
        _djFaderRiseStart = applied?.DjFaderRiseStart;
        _djFaderRiseEnd = applied?.DjFaderRiseEnd;
        _djFaderBassSwap = applied?.DjFaderBassSwap;
        _djFaderOutgoingFadeStart = applied?.DjFaderOutgoingFadeStart;
        _plannedFaderShape = null;
        this.RaisePropertyChanged(nameof(CustomWaveDuckDepth));
        this.RaisePropertyChanged(nameof(CustomFilterSweepRising));
        this.RaisePropertyChanged(nameof(CustomEqSwapLow));
        this.RaisePropertyChanged(nameof(CustomEqSwapMid));
        this.RaisePropertyChanged(nameof(CustomEqSwapHigh));
        this.RaisePropertyChanged(nameof(CustomEqLowCrossoverHz));
        this.RaisePropertyChanged(nameof(CustomEqHighCrossoverHz));
        this.RaisePropertyChanged(nameof(CustomLoopEnabled));
        this.RaisePropertyChanged(nameof(CustomLoopBars));
        this.RaisePropertyChanged(nameof(CustomLoopRepeats));
        _durationBars = applied?.DurationBars ?? 16;
        this.RaisePropertyChanged(nameof(DurationBars));
        _autoPickedPreset = false;
        _selectedPreset = applied?.PresetName ?? "Auto";
        this.RaisePropertyChanged(nameof(SelectedPreset));
        this.RaisePropertyChanged(nameof(SelectedPresetDescription));
        this.RaisePropertyChanged(nameof(IsCustomMode));
        _nudgeSeconds = 0;
        this.RaisePropertyChanged(nameof(NudgeSeconds));

        _outStructure = _inStructure = null;
        if (_serviceProvider.GetService(typeof(SLSKDONET.Services.Transitions.TransitionPlanService)) is SLSKDONET.Services.Transitions.TransitionPlanService planService)
        {
            try
            {
                _outStructure = await planService.LoadStructureAsync(outgoing.TrackUniqueHash);
                _inStructure = await planService.LoadStructureAsync(incoming.TrackUniqueHash);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "No structure for {Outgoing}->{Incoming}; planned presets use the cue suggestion", outgoing.TrackUniqueHash, incoming.TrackUniqueHash);
            }
        }
        ApplyStructureToDecks();

        if (applied?.SourceTriggerSeconds is double savedSource && applied.TargetTriggerSeconds is double savedTarget)
        {
            SourceTriggerSeconds = savedSource;
            TargetTriggerSeconds = savedTarget;
            TransitionPointReasoning = fromHistory is null ? "Using your saved mix-out/mix-in points." : $"Starting from the transition you saved in \"{fromHistory.SourceName}\". Save to keep it here too.";
        }
        else if (!ApplyStructurePlan("Auto"))
        {
            await SuggestTransitionPointsAsync(outgoing.TrackUniqueHash, incoming.TrackUniqueHash, outgoing.Duration, sourceCues, targetCues);
        }

        if (generation != _loadGeneration) return;
        RebuildLiveModel();
        RefreshLoopOptions();
        // The state as loaded is the clean baseline: the saved transition, or the Auto plan.
        _baselineSnapshot = BuildSnapshot();
        RefreshDirtyState();
        RefreshMissingCues();
        StatusMessage = $"{OutgoingTrack.Title} → {IncomingTrack.Title}";
    }

    /// <summary>
    /// Analysis-driven mix-out/mix-in point picker: pulls each track's cue points (Mix-Out/
    /// Mix-In/Intro/Drop, generated from phrase segments, sub-bass return timestamps, and energy
    /// curve analysis by CueGenerationService) plus BPM/key/vocal timing, and runs
    /// TransitionEngine.OptimizeTransition — the same tempo-jump / harmonic-clash / vocal-overlap
    /// aware logic already used to auto-adjust cues across a whole playlist, just newly wired to
    /// actually drive where a Mix transition starts instead of always "near the literal end of
    /// track A / the literal start of track B".
    /// </summary>
    private async Task SuggestTransitionPointsAsync(
        string outgoingHash, string incomingHash, double outgoingDurationSeconds,
        List<CuePointEntity> sourceCues, List<CuePointEntity> targetCues)
    {
        try
        {
            var sourceEntity = await _trackRepository.FindTrackAsync(outgoingHash);
            var targetEntity = await _trackRepository.FindTrackAsync(incomingHash);

            if (sourceEntity == null || targetEntity == null)
            {
                SourceTriggerSeconds = Math.Max(0, outgoingDurationSeconds - 30.0);
                TargetTriggerSeconds = 0.0;
                TransitionPointReasoning = "No analysis data for one of these tracks yet — using generic tail/head points.";
                return;
            }

            var suggestion = _pointSuggestionEngine.OptimizeTransition(sourceEntity, targetEntity, sourceCues, targetCues);

            SourceTriggerSeconds = Math.Max(0, suggestion.SourceTriggerTime);
            TargetTriggerSeconds = Math.Max(0, suggestion.TargetTriggerTime);
            TransitionPointReasoning = suggestion.Description;

            // Mark which cue (if any) the algorithm actually picked, so the waveform can
            // distinguish "this is what Auto recommended" from wherever the live trigger point
            // currently sits (which the playhead already shows, and which Nudge/a different cue
            // click can move independently afterward). Only meaningful here — a saved transition's
            // trigger points are the user's own prior choice, not an algorithm suggestion.
            if (suggestion.SelectedSourceCue != null)
            {
                var match = OutgoingEditor.Session.Cues.FirstOrDefault(c => Math.Abs(c.Timestamp - suggestion.SelectedSourceCue.TimestampInSeconds) < 0.01);
                if (match != null) match.IsSuggested = true;
            }
            if (suggestion.SelectedTargetCue != null)
            {
                var match = IncomingEditor.Session.Cues.FirstOrDefault(c => Math.Abs(c.Timestamp - suggestion.SelectedTargetCue.TimestampInSeconds) < 0.01);
                if (match != null) match.IsSuggested = true;
            }
            this.RaisePropertyChanged(nameof(OutgoingCues));
            this.RaisePropertyChanged(nameof(IncomingCues));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Transition point suggestion failed for {Outgoing}->{Incoming}", outgoingHash, incomingHash);
            SourceTriggerSeconds = Math.Max(0, outgoingDurationSeconds - 30.0);
            TargetTriggerSeconds = 0.0;
            TransitionPointReasoning = "Couldn't compute a suggestion — using generic tail/head points.";
        }
    }

    private async Task<(bool Ok, string Message)> GenerateCuesForDeckAsync(string hash, string? filePath, SLSKDONET.Engine.Analysis.CueDetr.CueSourceMode mode)
    {
        if (_serviceProvider.GetService(typeof(SLSKDONET.Services.AudioAnalysis.CueDetrCueService)) is not SLSKDONET.Services.AudioAnalysis.CueDetrCueService service)
            return (false, "Cue generation isn't available");
        var r = await Task.Run(() => service.RegenerateAsync(hash, filePath, mode));
        if (!r.Success) return (false, string.IsNullOrWhiteSpace(r.Error) ? "Cue generation failed" : r.Error);
        return (true, mode switch
        {
            SLSKDONET.Engine.Analysis.CueDetr.CueSourceMode.Compare => $"{r.CueCount} cues · {r.Agreed} confirmed by CUE-DETR (✓AI), its other points in cyan",
            SLSKDONET.Engine.Analysis.CueDetr.CueSourceMode.AiOnly => $"{r.CueCount} CUE-DETR cues (cyan)",
            _ => $"Generated {r.CueCount} cues",
        });
    }

    /// <summary>After a deck's cues were regenerated or saved: reload both structures and, when the
    /// preset is timed from structure, move the mix points to match (e.g. to a Drop you just set).</summary>
    private async Task ReplanFromCuesAsync()
    {
        string? outHash = OutgoingEditor.TrackHash, inHash = IncomingEditor.TrackHash;
        if (outHash == null || inHash == null) return;
        if (_serviceProvider.GetService(typeof(SLSKDONET.Services.Transitions.TransitionPlanService)) is not SLSKDONET.Services.Transitions.TransitionPlanService planService) return;
        try
        {
            var outStructure = await planService.LoadStructureAsync(outHash);
            var inStructure = await planService.LoadStructureAsync(inHash);
            // Another transition was opened meanwhile — don't apply this pair's plan to it.
            if (OutgoingEditor.TrackHash != outHash || IncomingEditor.TrackHash != inHash) return;
            _outStructure = outStructure;
            _inStructure = inStructure;
            ApplyStructureToDecks();
            // Cue Forge V2: saving a cue must not undo where you made the tracks meet.
            if (InStage && (IsDirty || HasSavedTransition)) return;
            if (TransitionPresetLibrary.IsStructurePlanned(SelectedPreset) && ApplyStructurePlan(SelectedPreset))
                TransitionPointReasoning = "Re-planned from the updated cues · " + TransitionPointReasoning;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Re-planning after a cue change failed");
        }
    }

    /// <summary>
    /// Times the transition from both tracks' structure (TransitionPlanner) — the same plan real
    /// playback uses for an unsaved pair, so what the editor shows is what will play. "Auto" lets
    /// the planner choose and then shows its choice as the selected preset. False when either
    /// track lacks analysis or the chosen type doesn't fit these tracks.
    /// </summary>
    private bool ApplyStructurePlan(string presetName)
    {
        if (_outStructure == null || _inStructure == null) return false;
        var kind = SLSKDONET.Engine.Transitions.TransitionPlanner.KindFromPresetName(presetName);
        bool allowDoubleDrop = AppSettings?.AutoMixAllowDoubleDrop ?? false;
        var plan = kind is { } k
            ? SLSKDONET.Engine.Transitions.TransitionPlanner.PlanKind(_outStructure, _inStructure, k)
            : SLSKDONET.Engine.Transitions.TransitionPlanner.Plan(_outStructure, _inStructure, _pairScore?.CombinedScore ?? 50, allowDoubleDrop);
        if (plan == null)
        {
            TransitionPointReasoning = $"{presetName} doesn't fit these tracks (needs a drop with enough build-up before it).";
            return false;
        }

        // Auto is what playback does: when the tempos can't sync (or a grid is missing) it echoes
        // out at the plan's points (PlaybackTransitionDecider), so the editor says and plays that too.
        bool echoOut = kind == null && TransitionPresetLibrary.RequiresUnreadyFallback(
            _outStructure, _inStructure, OutgoingTrack?.Model?.BPM, IncomingTrack?.Model?.BPM);

        _nudgeSeconds = 0;
        this.RaisePropertyChanged(nameof(NudgeSeconds));
        SourceTriggerSeconds = plan.SourceTriggerSeconds;
        TargetTriggerSeconds = plan.TargetTriggerSeconds;
        int plannedBars = echoOut ? (int)(TransitionPresetLibrary.BuildUnreadyFallback().DurationBeats / 4) : plan.DurationBars;
        string plannedPreset = echoOut ? "EchoOut" : plan.PresetName;
        // A re-plan that changes the technique or its length uses a different base shape: the
        // points dragged on the old one no longer mean the same thing.
        if (_durationBars != plannedBars || !string.Equals(_selectedPreset, plannedPreset, StringComparison.Ordinal))
            ClearFaderShapeOverrides();
        // A plan that waits for the outgoing vocal carries its own fader points. They are the pair's
        // points like dragged ones: shown on the overlay, saved with the transition, draggable.
        var held = echoOut ? null : TransitionPresetLibrary.HeldShape(plan);
        if (FaderShapeIsPlanned && held != _plannedFaderShape) ClearFaderShapeOverrides();
        if (held != null && !HasFaderShapeOverrides)
        {
            _plannedFaderShape = held;
            _djFaderRiseStart = held.RiseStart;
            _djFaderRiseEnd = held.RiseEnd;
            _djFaderBassSwap = held.BassSwap;
            _djFaderOutgoingFadeStart = held.OutgoingFadeStart;
        }
        _durationBars = plannedBars;
        this.RaisePropertyChanged(nameof(DurationBars));
        _autoPickedPreset = kind == null;
        _selectedPreset = plannedPreset;
        this.RaisePropertyChanged(nameof(SelectedPreset));
        this.RaisePropertyChanged(nameof(SelectedPresetDescription));
        this.RaisePropertyChanged(nameof(IsCustomMode));
        TransitionPointReasoning = echoOut
            ? "Auto echoes out: the tempos are too far apart to sync (or a beat grid is missing), so it doesn't beat-mix."
            : (kind == null ? "Auto picked " : "") + plan.Reason
              + (plan.VocalClash && !plan.Reason.Contains("vocals") ? " · vocals overlap" : "");
        RebuildLiveModel();
        return true;
    }

    /// <summary>Loads a deck's cue editor, snapping on the track's analysed grid (BPM and downbeat,
    /// the same grid auto cues are placed on), falling back to the displayed BPM.</summary>
    private async Task LoadEditorAsync(TrackCueEditorViewModel editor, PlaylistTrack track, PlaylistTrackViewModel vm, List<CuePointEntity> cues)
    {
        double bpm = track.BPM ?? 0, downbeat = 0;
        string? genre = track.DetectedSubGenre;
        List<PhraseSegment>? phrases = null;
        try
        {
            if (await _libraryService.GetAudioFeaturesByHashAsync(track.TrackUniqueHash) is { Bpm: > 0 } f)
            {
                bpm = f.Bpm;
                downbeat = f.DownbeatOffsetSeconds;
                genre = await CueForgeViewModel.ResolveGenreTextAsync(_libraryService, track.TrackUniqueHash, f);
                // The single TrackPhrases store (#225): the user's own map first, then Rekordbox's, then the heuristic.
                var resolved = Engine.Analysis.PhraseSourceResolver.Resolve(
                    await _libraryService.GetPhrasesByHashAsync(track.TrackUniqueHash), f.TrackDuration);
                phrases = resolved.Count > 0 ? resolved : null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No analysis grid for {Hash}; snapping on displayed BPM", track.TrackUniqueHash);
        }
        editor.Load(track.TrackUniqueHash, vm.Title, track.ResolvedFilePath, bpm, downbeat, track.Duration, cues, genre);
        await editor.RefreshCueSetProtectionAsync();
        // Phrase analysis (read-only) feeds the deck's Intro end / Outro suggestions.
        editor.Session.SetStructureHints(phrases);
    }

    private void RebuildLiveModel()
    {
        LiveModel = TransitionPresetLibrary.Build(SelectedPreset, _pairScore, DurationBars);
        if (IsCustomMode)
        {
            TransitionPresetLibrary.ApplyCustomOverrides(
                LiveModel, CustomEchoDecayFactor, CustomFilterStartFrequency, CustomFilterEndFrequency,
                CustomWaveDuckDepth, CustomFilterSweepRising,
                CustomEqSwapLow, CustomEqSwapMid, CustomEqSwapHigh, CustomEqLowCrossoverHz, CustomEqHighCrossoverHz,
                CustomLoopEnabled == true && _holdLoop is null, CustomLoopBars, CustomLoopRepeats);
        }
        LiveModel.HoldLoop = _holdLoop;
        ApplyFaderShapeOverrides();
        this.RaisePropertyChanged(nameof(LiveModel));
        RaiseRegionChanged();
        RefreshDirtyState();
    }

    /// <summary>Samples TransitionEngine's automation math across the transition window into two
    /// 0-1 gain curves for the waveform overlay — the same formulas AudioPlayerService.AdvanceCrossfade
    /// uses during real playback, so the editor's preview visually matches what will actually play.</summary>
    private void RebuildAutomationCurves()
    {
        const int samplePoints = 64;
        // The same region playback builds (AutoMixBusSampleProvider.BuildRegion), so the curve
        // shown is the curve heard; a hand-copied region here missed newer flags.
        var engine = new TransitionEngine();
        var region = SLSKDONET.Services.Audio.AutoMixBusSampleProvider.BuildRegion(LiveModel, samplePoints);

        var outgoingCurve = new float[samplePoints];
        var incomingCurve = new float[samplePoints];
        // As the bus does it: a loop during the mix holds the outgoing fader, not the incoming one.
        const int frames = 100_000;
        var timing = new SLSKDONET.Services.Audio.ScheduledMixTransition
        {
            Incoming = null!, StartFrame = 0, DurationSeconds = 1, Region = region, DurationFrames = frames,
            HeldFrames = MixSeconds > 0 ? (long)(frames * HeldSeconds / MixSeconds) : 0,
        };
        for (int i = 0; i < samplePoints; i++)
        {
            var (outgoing, incoming) = SLSKDONET.Services.Audio.AutoMixBusSampleProvider.Progress(timing, i / (double)samplePoints);
            outgoingCurve[i] = engine.CalculateAutomation(region, (long)Math.Round(outgoing * samplePoints)).OutgoingGain;
            incomingCurve[i] = engine.CalculateAutomation(region, (long)Math.Round(incoming * samplePoints)).IncomingGain;
        }

        OutgoingAutomationCurve = outgoingCurve;
        IncomingAutomationCurve = incomingCurve;
    }

    private async Task PlayPreviewAsync()
    {
        if (OutgoingTrack?.Model == null || IncomingTrack?.Model == null) return;
        if (string.IsNullOrEmpty(OutgoingTrack.Model.ResolvedFilePath) || string.IsNullOrEmpty(IncomingTrack.Model.ResolvedFilePath))
        {
            StatusMessage = "One of these tracks isn't downloaded yet — can't preview.";
            return;
        }

        var projectBpm = ProjectBpm;

        // Only one audio source at a time — a waveform click-preview must not keep playing
        // underneath the real crossfade preview.
        StopPreviewSeek();

        // Two mixes at once can't be judged: the music waits while the preview plays.
        if (MainPlayer is { IsPlaying: true } player)
        {
            player.TogglePlayPauseCommand.Execute(null);
            _previewHoldsMainPlayback = true;
            WatchHeldPlayer(player);
        }

        IsPlaying = true;
        StatusMessage = $"Rendering {SelectedPreset} preview…";
        var leadIn = Math.Min(PreviewLeadInSeconds, Math.Max(0, EffectiveSourceTriggerSeconds));
        double requestedLeadIn = leadIn;
        _activePreviewLoop = LoopSpan;
        if (_activePreviewLoop is { } loop) // the whole loop plays before B comes in
            leadIn = loop.PlayedTime(EffectiveSourceTriggerSeconds) - loop.PreviewStart(EffectiveSourceTriggerSeconds - leadIn, projectBpm);
        _activePreviewLeadInSeconds = leadIn;
        _activePreviewSourceSeconds = EffectiveSourceTriggerSeconds;
        _activePreviewTargetSeconds = TargetTriggerSeconds;
        _activePreviewWindowSeconds = MixSeconds;
        _activePreviewIncomingRate = IncomingPlaybackRate;
        double startAt = PreviewStartSeconds(leadIn);
        try
        {
            await _previewPlayer.StartTransitionPreviewAsync(
                OutgoingTrack.Title, OutgoingTrack.Model.ResolvedFilePath, EffectiveSourceTriggerSeconds,
                IncomingTrack.Title, IncomingTrack.Model.ResolvedFilePath, TargetTriggerSeconds,
                LiveModel, projectBpm, default, requestedLeadIn, PreviewLeadInSeconds, IncomingPlaybackRate, startAt);
            StatusMessage = startAt > 0
                ? $"Previewing {SelectedPreset} from {PreviewBarsBeforeSwap} bars before the bass swap. Drag the slider back to hear B come in."
                : $"Previewing {SelectedPreset} from {PreviewLeadInBars} bars before the mix-out";
            StartPreviewPositionPoll();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Transition preview failed");
            StatusMessage = "Preview failed — see log.";
            EndPreviewPlayback();
        }
    }

    // ── Preview transport (lead-in, playhead, scrub) ─────────────────────────────────────
    private IDisposable? _previewPositionPoll;
    private double? _previewPositionSeconds;
    private double _activePreviewLeadInSeconds, _activePreviewSourceSeconds, _activePreviewTargetSeconds, _activePreviewWindowSeconds;
    private double _activePreviewIncomingRate = 1.0;
    private SLSKDONET.Engine.Transitions.HoldLoopSpan? _activePreviewLoop;

    public static IReadOnlyList<int> LeadInBarOptions { get; } = new[] { 4, 8, 16 };

    private int _previewLeadInBars = 8;
    /// <summary>How many bars of the outgoing track play before the mix-out point (and of the
    /// incoming track after the blend) in Preview.</summary>
    public int PreviewLeadInBars
    {
        get => _previewLeadInBars;
        set { this.RaiseAndSetIfChanged(ref _previewLeadInBars, Math.Clamp(value, 1, 32)); this.RaisePropertyChanged(nameof(PreviewLeadInSeconds)); RefreshOverlay(); }
    }

    internal const int PreviewBarsBeforeSwap = 4;

    /// <summary>Start the preview just before the bass swap (where the drop lands) instead of at the
    /// lead-in: on a long blend that moment is half a minute away. Kept in the settings.</summary>
    public bool PreviewStartsNearSwap
    {
        get => AppSettings?.MixPreviewStartsNearSwap ?? true;
        set
        {
            if (AppSettings is not { } config || config.MixPreviewStartsNearSwap == value) return;
            config.MixPreviewStartsNearSwap = value;
            if (_serviceProvider.GetService(typeof(Configuration.ConfigManager)) is Configuration.ConfigManager manager)
                _ = manager.SaveAsync(config);
            this.RaisePropertyChanged();
        }
    }

    private Configuration.AppConfig? AppSettings => _serviceProvider.GetService(typeof(Configuration.AppConfig)) as Configuration.AppConfig;

    /// <summary>Where the rendered preview starts playing: some bars before the bass swap, or 0 (the
    /// lead-in) for a blend without one or with a swap that comes sooner than that.</summary>
    internal double PreviewStartSeconds(double leadIn)
    {
        var swap = OverlayMarkers().FirstOrDefault(m => m.Label == "Bass swap");
        // A loop before the mix is what there is to check: start with it.
        if (!PreviewStartsNearSwap || swap.Label is null || (LoopSpan != null && HeldSeconds == 0)) return 0;
        return Math.Max(0, leadIn + swap.Seconds - PreviewBarsBeforeSwap * 4 * BeatSeconds(ProjectBpm));
    }

    public double PreviewLeadInSeconds => PreviewLeadInBars * 4 * BeatSeconds(ProjectBpm);

    /// <summary>Current position in the rendered preview (seconds); writing it scrubs.</summary>
    public double PreviewPositionSeconds
    {
        get => _previewPositionSeconds ?? 0;
        set
        {
            if (!IsPlaying || _previewPositionSeconds is not double current || Math.Abs(current - value) < 0.2) return;
            _previewPlayer.SeekPreview(TimeSpan.FromSeconds(value));
            _previewPositionSeconds = value;
            RaisePreviewPositionChanged();
        }
    }

    private double _previewLengthSeconds;
    public double PreviewLengthSeconds
    {
        get => _previewLengthSeconds;
        private set
        {
            this.RaiseAndSetIfChanged(ref _previewLengthSeconds, value);
            this.RaisePropertyChanged(nameof(PreviewSliderMaximum));
        }
    }

    /// <summary>Never 0: a 0–0 slider draws its thumb at the far end, as if the preview had finished.</summary>
    public double PreviewSliderMaximum => PreviewLengthSeconds > 0 ? PreviewLengthSeconds : 1;

    public string PreviewTimeDisplay => IsPlaying && _previewPositionSeconds.HasValue
        ? $"{FormatTimestamp(PreviewPositionSeconds)} / {FormatTimestamp(PreviewLengthSeconds)}"
        : "0:00 / 0:00";

    /// <summary>Where the preview playhead is in the outgoing track, or null when A isn't sounding.</summary>
    public double? PreviewPlayheadOutgoingSeconds => _previewPositionSeconds is double p
        ? _activePreviewLoop is { } loop
            ? p <= _activePreviewLeadInSeconds + _activePreviewWindowSeconds
                ? loop.TrackTime(loop.PlayedTime(_activePreviewSourceSeconds) - _activePreviewLeadInSeconds + p) : null
            : MapPreviewToOutgoing(p, _activePreviewLeadInSeconds, _activePreviewSourceSeconds, _activePreviewWindowSeconds)
        : null;

    /// <summary>Where the preview playhead is in the incoming track, or null when B isn't sounding yet.</summary>
    public double? PreviewPlayheadIncomingSeconds => _previewPositionSeconds is double p
        ? MapPreviewToIncoming(p, _activePreviewLeadInSeconds, _activePreviewTargetSeconds, _activePreviewIncomingRate)
        : null;

    /// <summary>Preview timeline: [lead-in: A alone][window: A+B][tail: B alone].</summary>
    public static double? MapPreviewToOutgoing(double previewSeconds, double leadIn, double sourceTrigger, double window) =>
        previewSeconds <= leadIn + window ? sourceTrigger - leadIn + previewSeconds : null;

    public static double? MapPreviewToIncoming(double previewSeconds, double leadIn, double targetTrigger, double incomingPlaybackRate = 1.0) =>
        previewSeconds >= leadIn ? targetTrigger + (previewSeconds - leadIn) * incomingPlaybackRate : null;

    private void StartPreviewPositionPoll()
    {
        _previewPositionPoll?.Dispose();
        _previewPositionPoll = System.Reactive.Linq.Observable.Interval(TimeSpan.FromMilliseconds(60))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (!IsPlaying) return;
                _previewPositionSeconds = _previewPlayer.PreviewPosition?.TotalSeconds;
                PreviewLengthSeconds = _previewPlayer.PreviewLength?.TotalSeconds ?? 0;
                RaisePreviewPositionChanged();
            });
    }

    private void RaisePreviewPositionChanged()
    {
        this.RaisePropertyChanged(nameof(PreviewPositionSeconds));
        this.RaisePropertyChanged(nameof(PreviewTimeDisplay));
        this.RaisePropertyChanged(nameof(ProgressA));
        this.RaisePropertyChanged(nameof(ProgressB));
        this.RaisePropertyChanged(nameof(OverlayPlayheadSeconds));
    }

    // ── Transition window (overlap region drawn on both waveforms) ──────────────────────
    /// <summary>The BPM the transition is timed in (the outgoing track's), 128 when unknown.</summary>
    public double ProjectBpm => OutgoingBpm > 0 ? OutgoingBpm : 128.0;

    public double TransitionWindowSeconds => LiveModel.DurationBeats * BeatSeconds(ProjectBpm);
    public double OutgoingRegionEndSeconds => EffectiveSourceTriggerSeconds + TransitionWindowSeconds;
    public double IncomingRegionEndSeconds => TargetTriggerSeconds + MixSeconds * IncomingPlaybackRate;
    public double OutgoingDurationSeconds => WaveformDataA?.DurationSeconds is > 0 and var d ? d : OutgoingTrack?.Model?.Duration is > 0 and var m ? m : _outStructure?.DurationSeconds ?? 0;
    public double IncomingDurationSeconds => WaveformDataB?.DurationSeconds is > 0 and var d ? d : IncomingTrack?.Model?.Duration is > 0 and var m ? m : _inStructure?.DurationSeconds ?? 0;
    public string TransitionWindowDisplay => NumFormat.Seconds(TransitionWindowSeconds);

    private void RaiseRegionChanged()
    {
        RebuildAutomationCurves(); // a loop's share of the mix depends on where the mix starts
        RefreshLoopOptions();
        this.RaisePropertyChanged(nameof(TransitionWindowSeconds));
        this.RaisePropertyChanged(nameof(OutgoingRegionEndSeconds));
        this.RaisePropertyChanged(nameof(IncomingRegionEndSeconds));
        this.RaisePropertyChanged(nameof(TransitionWindowDisplay));
        RefreshOverlay();
        RaiseChain();
    }

    public static double BeatSeconds(double bpm) => bpm > 0 ? 60.0 / bpm : 0.25;

    // ── Tempo ─────────────────────────────────────────────────────────────────────────────
    /// <summary>Incoming tempo relative to outgoing, e.g. "+1.6%".</summary>
    public string TempoDeltaDisplay => OutgoingBpm > 0 && IncomingBpm > 0
        ? NumFormat.SignedPercent((IncomingBpm - OutgoingBpm) / OutgoingBpm * 100)
        : "-";

    /// <summary>The exact varispeed ratio shared by live playback, the overlay and offline preview.</summary>
    public double IncomingPlaybackRate => AudioPlayerService.TempoSyncRatio(OutgoingBpm, IncomingBpm);

    public string TempoSyncDisplay => OutgoingBpm <= 0 || IncomingBpm <= 0
        ? "Tempo sync unavailable · set both BPM values"
        : HasTempoWarning
            ? $"B at {NumFormat.F(IncomingPlaybackRate, 3)}× · outside the ±6% sync range"
            : $"B at {NumFormat.F(IncomingPlaybackRate, 3)}× · preview and MIX synchronized";

    /// <summary>Outside live playback's ±6% sync range: B intentionally remains at native tempo.</summary>
    public bool HasTempoWarning => OutgoingBpm > 0 && IncomingBpm > 0 &&
        Math.Abs(IncomingPlaybackRate - 1.0) < 0.000001 &&
        Math.Abs(IncomingBpm - OutgoingBpm) / OutgoingBpm > 0.06;

    private void RaiseTempoChanged()
    {
        this.RaisePropertyChanged(nameof(TempoDeltaDisplay));
        this.RaisePropertyChanged(nameof(HasTempoWarning));
        this.RaisePropertyChanged(nameof(IncomingPlaybackRate));
        this.RaisePropertyChanged(nameof(TempoSyncDisplay));
        this.RaisePropertyChanged(nameof(ProjectBpm));
        this.RaisePropertyChanged(nameof(PreviewLeadInSeconds));
        RaiseRegionChanged();
    }

    // ── Saved / dirty state ──────────────────────────────────────────────────────────────
    private int _loadGeneration;
    private string? _baselineSnapshot;

    private bool _hasSavedTransition;
    /// <summary>A transition is stored for this pair (playback uses it instead of the Auto plan).</summary>
    public bool HasSavedTransition
    {
        get => _hasSavedTransition;
        private set { this.RaiseAndSetIfChanged(ref _hasSavedTransition, value); RaiseSaveStateChanged(); }
    }

    private bool _thisPlaylistOnly;
    /// <summary>
    /// Epic #517 / FO1d (#521): when true, saving writes UseAsPairDefault = false so the transition
    /// applies only here and won't be reused for the same track pair in other playlists.
    /// </summary>
    public bool ThisPlaylistOnly
    {
        get => _thisPlaylistOnly;
        set
        {
            if (_thisPlaylistOnly != value)
            {
                this.RaiseAndSetIfChanged(ref _thisPlaylistOnly, value);
                RefreshDirtyState();
            }
        }
    }

    private bool _isDirty;
    /// <summary>The editor differs from what was loaded (the saved transition, or the Auto plan).</summary>
    public bool IsDirty
    {
        get => _isDirty;
        private set { this.RaiseAndSetIfChanged(ref _isDirty, value); RaiseSaveStateChanged(); }
    }

    public bool IsSavedAndClean => HasSavedTransition && !IsDirty;
    public bool IsAutoPlan => !HasSavedTransition && !IsDirty;

    public string SaveStateText => IsDirty ? "Unsaved changes"
        : HasSavedTransition ? "Saved"
        : "Not saved · playback uses the Auto plan";

    private string? _saveBlockedReason;
    /// <summary>Set by the host when this pair can't be saved yet (e.g. a bridge track that isn't in
    /// the playlist). Null = saving allowed.</summary>
    public string? SaveBlockedReason
    {
        get => _saveBlockedReason;
        set { this.RaiseAndSetIfChanged(ref _saveBlockedReason, value); this.RaisePropertyChanged(nameof(IsSaveBlocked)); }
    }

    public bool IsSaveBlocked => !string.IsNullOrEmpty(SaveBlockedReason);

    /// <summary>Raised after a save or a forget succeeds, so hosts can refresh their saved markers.</summary>
    public event EventHandler? SavedStateChanged;

    private void RaiseSaveStateChanged()
    {
        this.RaisePropertyChanged(nameof(IsSavedAndClean));
        this.RaisePropertyChanged(nameof(IsAutoPlan));
        this.RaisePropertyChanged(nameof(SaveStateText));
    }

    internal string BuildSnapshot() => string.Join("|",
        SelectedPreset, DurationBars,
        EffectiveSourceTriggerSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
        TargetTriggerSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
        IsCustomMode ? string.Join(",", CustomEchoDecayFactor, CustomFilterStartFrequency, CustomFilterEndFrequency, CustomWaveDuckDepth,
            CustomFilterSweepRising, CustomEqSwapLow, CustomEqSwapMid, CustomEqSwapHigh, CustomEqLowCrossoverHz, CustomEqHighCrossoverHz,
            CustomLoopEnabled, CustomLoopBars, CustomLoopRepeats) : string.Empty,
        string.Join(",", _djFaderIncomingStartGain, _djFaderRiseStart, _djFaderRiseEnd, _djFaderBassSwap, _djFaderOutgoingFadeStart), _holdLoop);

    private void RefreshDirtyState()
    {
        if (_baselineSnapshot == null || !HasLoadedPair) { IsDirty = false; return; }
        IsDirty = !string.Equals(_baselineSnapshot, BuildSnapshot(), StringComparison.Ordinal);
    }

    // ── Missing cues / needs attention ───────────────────────────────────────────────────
    private string _missingCuesMessage = string.Empty;
    /// <summary>"No cues on X yet" when a deck has nothing to pick a mix point from.</summary>
    public string MissingCuesMessage { get => _missingCuesMessage; private set => this.RaiseAndSetIfChanged(ref _missingCuesMessage, value); }
    public bool OutgoingHasNoCues => HasLoadedPair && OutgoingEditor.Session.Cues.Count == 0;
    public bool IncomingHasNoCues => HasLoadedPair && IncomingEditor.Session.Cues.Count == 0;

    private string _attentionMessage = string.Empty;
    /// <summary>What is wrong with either deck's analysis/cues, or empty when both are usable.</summary>
    public string AttentionMessage
    {
        get => _attentionMessage;
        private set
        {
            this.RaiseAndSetIfChanged(ref _attentionMessage, value);
            this.RaisePropertyChanged(nameof(HasAttention));
        }
    }

    public bool HasAttention => !string.IsNullOrEmpty(AttentionMessage);
    public bool OutgoingNeedsAttention => HasLoadedPair && OutgoingTrack != null && (OutgoingTrack.NeedsAnalysis || OutgoingHasNoCues);
    public bool IncomingNeedsAttention => HasLoadedPair && IncomingTrack != null && (IncomingTrack.NeedsAnalysis || IncomingHasNoCues);

    private string _missingDropsMessage = string.Empty;
    /// <summary>Says when the outgoing track has no second drop or the incoming one no first: the drops a
    /// drop mix lines up. Empty when both are there, or a track has no cues at all (that has its own message).</summary>
    public string MissingDropsMessage { get => _missingDropsMessage; private set => this.RaiseAndSetIfChanged(ref _missingDropsMessage, value); }

    /// <summary>"Set Drop 2 on outgoing", or null when it has two drops.</summary>
    public string? SetOutgoingDropText { get; private set; }
    /// <summary>"Set Drop 1 on incoming", or null when it has one.</summary>
    public string? SetIncomingDropText { get; private set; }
    public bool CanSetOutgoingDrop => SetOutgoingDropText != null;
    public bool CanSetIncomingDrop => SetIncomingDropText != null;

    /// <summary>Puts the missing drop at the deck's playhead and opens its cue tools, where it is saved.</summary>
    public ReactiveCommand<string, Unit> SetMissingDropCommand { get; }

    private void SetMissingDrop(string side)
    {
        var deck = side == "out" ? OutgoingDeck : IncomingDeck;
        double at = deck.PlayPosition;
        IsCueEditMode = true;
        (side == "out" ? deck.Session.SetDrop2AtCommand : deck.Session.SetDrop1AtCommand).Execute(at).Subscribe();
    }

    /// <summary>The drop's own number counts ("[DROP 2]" alone is a second drop, not a first), else its place.</summary>
    private static bool HasDrop(CueEditorSession session, int number) =>
        session.Cues.Where(c => !c.IsLoop && c.Role == CueRole.Drop).OrderBy(c => c.Timestamp)
            .Select((c, i) => SLSKDONET.Engine.Cueing.DropCountdownCues.DropNumber(c.Name) ?? i + 1).Contains(number);

    private void RefreshMissingDrops()
    {
        bool outgoing = HasLoadedPair && !OutgoingHasNoCues && !HasDrop(OutgoingEditor.Session, 2);
        bool incoming = HasLoadedPair && !IncomingHasNoCues && !HasDrop(IncomingEditor.Session, 1);
        var parts = new List<string>();
        if (outgoing) parts.Add($"Outgoing \"{OutgoingTrack?.Title}\" has no second drop.");
        if (incoming) parts.Add($"Incoming \"{IncomingTrack?.Title}\" has no first drop.");
        if (parts.Count > 0) parts.Add("Move the playhead to it, then set it, so the mix can line up on the right drop.");
        SetOutgoingDropText = outgoing ? "Set Drop 2 on outgoing" : null;
        SetIncomingDropText = incoming ? "Set Drop 1 on incoming" : null;
        MissingDropsMessage = string.Join(" ", parts);
        foreach (var name in new[] { nameof(SetOutgoingDropText), nameof(SetIncomingDropText), nameof(CanSetOutgoingDrop), nameof(CanSetIncomingDrop) })
            this.RaisePropertyChanged(name);
    }

    private void RefreshMissingCues()
    {
        RefreshMissingDrops();
        this.RaisePropertyChanged(nameof(OutgoingHasNoCues));
        this.RaisePropertyChanged(nameof(IncomingHasNoCues));
        var missing = new List<string>();
        if (OutgoingHasNoCues && OutgoingTrack != null) missing.Add(OutgoingTrack.Title);
        if (IncomingHasNoCues && IncomingTrack != null) missing.Add(IncomingTrack.Title);
        MissingCuesMessage = missing.Count == 0 ? string.Empty
            : $"No cues on {string.Join(" and ", missing)} yet. Generate cues to pick mix points on phrases.";

        RefreshAttention();
    }

    private void RefreshAttention()
    {
        this.RaisePropertyChanged(nameof(OutgoingNeedsAttention));
        this.RaisePropertyChanged(nameof(IncomingNeedsAttention));

        var parts = new List<string>();
        if (OutgoingTrack != null)
        {
            var issues = DescribeAttention(OutgoingTrack, OutgoingHasNoCues);
            if (issues != null) parts.Add($"Outgoing \"{OutgoingTrack.Title}\": {issues}");
        }
        if (IncomingTrack != null)
        {
            var issues = DescribeAttention(IncomingTrack, IncomingHasNoCues);
            if (issues != null) parts.Add($"Incoming \"{IncomingTrack.Title}\": {issues}");
        }

        AttentionMessage = parts.Count == 0 ? string.Empty : string.Join(" · ", parts) + ".";
    }

    private static string? DescribeAttention(PlaylistTrackViewModel track, bool noCues)
    {
        var issues = new List<string>();
        if (track.NeedsAnalysis) issues.Add("analysis missing or incomplete");
        if (noCues) issues.Add("no cues");
        return issues.Count == 0 ? null : string.Join(" and ", issues);
    }

    // ── Presets ──────────────────────────────────────────────────────────────────────────
    public string SelectedPresetDescription => _autoPickedPreset
        ? $"Auto picked {PresetDisplayName(SelectedPreset)} from both tracks' cues: {DescribePreset(SelectedPreset)}"
        : DescribePreset(SelectedPreset);

    /// <summary>How a preset is named in the UI: the dropdown's names, not the stored ones.</summary>
    public static string PresetDisplayName(string preset) => preset switch
    {
        "EchoOut" or "Melt" => "Echo-out",
        "Fade" => "Crossfade",
        "Rise" => "Filter sweep",
        "Blend" => "EQ swap",
        _ => preset,
    };

    public static string DescribePreset(string preset) => preset switch
    {
        "Auto" => "Planned from both tracks' structure (phrases, drops, vocals).",
        "Drop Handover" => "B comes in at 85 % without bass, gets louder halfway, takes the bass three quarters in; A plays on at full level until B's first drop.",
        "Rolling" => "B's drop lands as A's main section ends. B comes in at 85 % without bass and is at full level by its drop; A plays at full level until then, the bass swaps on the drop, and A fades out over the bars after it.",
        "Relaxed" => "Bass and mids hand over together, gently.",
        "Drop Sync" => "Both drops land together. B comes in at 85 % without bass and is at full level by the drop; A plays at full level until then, the bass swaps on the drop, and A fades out over the bars after it.",
        "1-Bar Drop Swap" => "Holds the bass to the last bar, then swaps hard into B's drop.",
        "Fade" => "Plain equal-power crossfade.",
        "Rise" => "Filter sweep into the incoming track.",
        "Blend" => "EQ bass swap: lows hand over, mids and highs blend.",
        "Wave" => "Rhythmic gain dip on every downbeat.",
        "Melt" or "EchoOut" => "Echo out the outgoing track.",
        "Custom" => "Your own echo, filter, EQ-swap and loop settings.",
        _ => string.Empty,
    };

    /// <summary>Publishes the current pair-specific trigger as a reusable track-level memory cue.
    /// Explicit by design: another playlist using this track keeps its own saved transition timing.</summary>
    private async Task ShareMixPointAsync(bool isOutgoing)
    {
        if (!HasLoadedPair) return;
        var editor = isOutgoing ? OutgoingEditor : IncomingEditor;
        var role = isOutgoing ? CueRole.MixOut : CueRole.MixIn;
        double seconds = isOutgoing ? EffectiveSourceTriggerSeconds : TargetTriggerSeconds;
        var cue = editor.Session.SetMixMarker(role, seconds);
        if (cue == null || !await editor.Session.SaveAsync())
        {
            StatusMessage = $"Couldn't save the shared {(isOutgoing ? "Mix-Out" : "Mix-In")} cue.";
            return;
        }

        // Use the snapped cue position for this pair too, so the marker and audible transition agree.
        if (isOutgoing)
        {
            NudgeSeconds = 0;
            SourceTriggerSeconds = cue.Timestamp;
        }
        else
        {
            TargetTriggerSeconds = cue.Timestamp;
        }
        RefreshCueViews();
        StatusMessage = $"{cue.Name} saved at {FormatTimestamp(cue.Timestamp)} · reusable in Cue Forge";
    }

    private async Task SaveAsync()
    {
        if (OutgoingTrack == null || IncomingTrack == null) return;

        var transition = new PlaylistTrackTransition
        {
            PlaylistId = _playlistId,
            OutgoingPlaylistTrackId = OutgoingTrack.Id,
            IncomingPlaylistTrackId = IncomingTrack.Id,
            PresetName = SelectedPreset,
            Type = LiveModel.Type,
            DurationBars = DurationBars,
            EchoDecayFactor = IsCustomMode ? CustomEchoDecayFactor : null,
            FilterStartFrequency = IsCustomMode ? CustomFilterStartFrequency : null,
            FilterEndFrequency = IsCustomMode ? CustomFilterEndFrequency : null,
            WaveDuckDepth = IsCustomMode ? CustomWaveDuckDepth : null,
            FilterSweepRising = IsCustomMode ? CustomFilterSweepRising : null,
            EqSwapLow = IsCustomMode ? CustomEqSwapLow : null,
            EqSwapMid = IsCustomMode ? CustomEqSwapMid : null,
            EqSwapHigh = IsCustomMode ? CustomEqSwapHigh : null,
            EqLowCrossoverHz = IsCustomMode ? CustomEqLowCrossoverHz : null,
            EqHighCrossoverHz = IsCustomMode ? CustomEqHighCrossoverHz : null,
            LoopBars = IsCustomMode ? CustomLoopBars : null,
            LoopRepeats = IsCustomMode ? CustomLoopRepeats : null,
            DjFaderIncomingStartGain = _djFaderIncomingStartGain,
            DjFaderRiseStart = _djFaderRiseStart,
            DjFaderRiseEnd = _djFaderRiseEnd,
            DjFaderBassSwap = _djFaderBassSwap,
            DjFaderOutgoingFadeStart = _djFaderOutgoingFadeStart,
            SourceTriggerSeconds = EffectiveSourceTriggerSeconds,
            TargetTriggerSeconds = TargetTriggerSeconds,
            UseAsPairDefault = !ThisPlaylistOnly,
        };
        if (_holdLoop != null) transition.HoldLoop = _holdLoop;

        try
        {
            await _store.UpsertTransitionAsync(transition);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save transition {Outgoing}->{Incoming}", transition.OutgoingPlaylistTrackId, transition.IncomingPlaylistTrackId);
            StatusMessage = "Couldn't save the transition — see log.";
            return;
        }
        _baselineSnapshot = BuildSnapshot();
        HasSavedTransition = true;
        await OutgoingEditor.RefreshCueSetProtectionAsync();
        await IncomingEditor.RefreshCueSetProtectionAsync();
        RefreshDirtyState();
        StatusMessage = "Transition saved · generating cues won't replace the ones it uses.";
        SavedStateChanged?.Invoke(this, EventArgs.Empty);
        if (OutgoingTrack != null && IncomingTrack != null)
            _eventBus.Publish(new SLSKDONET.Events.MixTransitionSavedEvent(OutgoingTrack.Id, IncomingTrack.Id));
    }

    /// <summary>Deletes this pair's saved transition, so playback goes back to the Auto plan, and
    /// re-plans the editor the same way.</summary>
    private async Task ForgetSavedTransitionAsync()
    {
        if (OutgoingTrack == null || IncomingTrack == null) return;
        try
        {
            await _store.DeleteTransitionAsync(OutgoingTrack.Id, IncomingTrack.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete transition {Outgoing}->{Incoming}", OutgoingTrack.Id, IncomingTrack.Id);
            StatusMessage = "Couldn't remove the saved transition — see log.";
            return;
        }
        HasSavedTransition = false;
        SelectedPreset = "Auto";
        _baselineSnapshot = BuildSnapshot();
        RefreshDirtyState();
        StatusMessage = "Saved transition removed · playback uses the Auto plan.";
        SavedStateChanged?.Invoke(this, EventArgs.Empty);
        if (OutgoingTrack != null && IncomingTrack != null)
            _eventBus.Publish(new SLSKDONET.Events.MixTransitionSavedEvent(OutgoingTrack.Id, IncomingTrack.Id));
    }

    private async Task SaveBpmAsync(bool isOutgoing)
    {
        var track = isOutgoing ? OutgoingTrack : IncomingTrack;
        var bpm = isOutgoing ? OutgoingBpm : IncomingBpm;
        var hash = track?.Model?.TrackUniqueHash;
        if (string.IsNullOrWhiteSpace(hash) || bpm <= 0) return;

        try
        {
            await _trackRepository.UpdateBpmAsync(hash, bpm);
            track!.ApplyBpmUpdate(bpm);
            // Other live views of this same track (a Flow Builder card, the main track list) hold
            // their own separate PlaylistTrackViewModel instance for it — see LoadPairAsync, which
            // constructs OutgoingTrack/IncomingTrack fresh each time — so they need this event to
            // pick up the change rather than the direct ApplyBpmUpdate call above.
            _eventBus.Publish(new TrackMetadataUpdatedEvent(hash));
            StatusMessage = $"{(isOutgoing ? "Outgoing" : "Incoming")} track BPM updated.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save BPM for {Hash}", hash);
            StatusMessage = "Couldn't save BPM — see log.";
        }
    }

    internal async Task OpenTrackInCueForgeAsync(PlaylistTrackViewModel? track, bool startFullAnalysis = false, double? focusSeconds = null)
    {
        var hash = track?.Model?.TrackUniqueHash;
        if (string.IsNullOrWhiteSpace(hash)) return;

        // Cue Forge loads the stored cues, so save the decks' edits first (see CueSessionRegistry).
        await FlushCueEditsAsync();
        var cueForgeViewModel = _serviceProvider.GetRequiredService<CueForgeViewModel>();
        await cueForgeViewModel.LoadTrackAsync(hash, track!.Title, track.Artist);
        // Cue Forge opens on the playing track by default; this link deliberately targets another
        // side of the mix, so it keeps that track for this visit.
        cueForgeViewModel.KeepLoadedTrack();
        // "Edit in Cue Forge" on a specific cue lands on that cue.
        if (focusSeconds is { } focus) cueForgeViewModel.FocusCueAt(focus);

        // Gives Cue Forge a "← Back to Mix Transition" link instead of a dead end — both
        // OutgoingTrack/IncomingTrack are already loaded regardless of which side's "Fix in Cue
        // Forge" button was clicked.
        // The host decides where "Back" goes: Flow Builder returns to the same playlist and
        // transition; the Library Mix sidepanel reopens its pair.
        var returnPoint = CueForgeReturnFactory?.Invoke();
        if (returnPoint != null)
            cueForgeViewModel.SetReturnPoint(returnPoint);
        else if (OutgoingTrack != null && IncomingTrack != null)
            cueForgeViewModel.SetMixTransitionOrigin(_playlistId, OutgoingTrack.Id, IncomingTrack.Id,
                $"mix · {OutgoingTrack.Title} → {IncomingTrack.Title}");

        // The "Fix and analyse" path: Cue Forge now has the track loaded, so a full analysis can
        // be queued immediately — its own pending banner then tracks the run and reloads on completion.
        if (startFullAnalysis)
            await cueForgeViewModel.StartFullAnalysisAsync();

        _eventBus.Publish(new NavigateToPageEvent("CueForge"));
    }

    private void PreviewSeekTrack(PlaylistTrackViewModel? track, double seconds)
    {
        var path = track?.Model?.ResolvedFilePath;
        if (string.IsNullOrEmpty(path)) return;

        // Only one audio source at a time — the real crossfade preview must stop if the user
        // starts auditioning an arbitrary waveform point instead.
        if (IsPlaying) _previewPlayer.StopPreview();

        var deck = track == OutgoingTrack ? OutgoingEditor : IncomingEditor;
        if (IsCueEditMode) deck.Audition(seconds);
        else _libraryPreviewPlayer?.RequestPreview(path, track!.Model?.BPM, seconds);
        deck.LastAuditionSeconds = seconds;
        IsPreviewSeekPlaying = true;
        PreviewSeekStatusText = $"Previewing {track?.Title} @ {FormatTimestamp(seconds)}";
    }

    private void StopPreviewSeek()
    {
        _libraryPreviewPlayer?.StopPreview();
        IsPreviewSeekPlaying = false;
        PreviewSeekStatusText = string.Empty;
    }
}
