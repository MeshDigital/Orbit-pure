using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels
{
    /// <summary>The Sync button (plan step CM6): one tempo from track to track, and mixes that start on the beat.
    /// What it says is what the engine measured for the armed mix (<see cref="Services.Audio.LiveMixPlan.Sync"/>).</summary>
    public partial class PlayerViewModel
    {
        private TrackStructure? _syncOutgoing;
        private TrackStructure? _syncIncoming;
        /// <summary>The pair the two structures above belong to: both tracks' hashes, once they have been read.</summary>
        private (string? Outgoing, string? Incoming) _syncPair;
        private int _syncGridVersion;

        /// <summary>On: next tracks within reach keep the tempo that is playing, and mixes start where the beats meet.</summary>
        public bool IsSyncEnabled
        {
            get => _playerService.SyncEnabled;
            set
            {
                if (_playerService.SyncEnabled == value) return;
                _playerService.SyncEnabled = value;
                OnPropertyChanged();
                PersistPlaybackSettings(c => c.PlaybackSyncEnabled = value);
                RefreshSync();
                if (value) _ = PushSyncGridsAsync();
            }
        }

        private ICommand? _toggleSyncCommand;
        public ICommand ToggleSyncCommand => _toggleSyncCommand ??= new RelayCommand(() => IsSyncEnabled = !IsSyncEnabled);

        private string _syncTempoText = string.Empty;
        /// <summary>The tempo Sync holds ("174.0"); empty while it is off or the BPM isn't known.</summary>
        public string SyncTempoText { get => _syncTempoText; private set => SetProperty(ref _syncTempoText, value); }

        private string _syncStatus = SyncOffText;
        /// <summary>What Sync does for the coming or playing mix, and why when it can't.</summary>
        public string SyncStatus { get => _syncStatus; private set => SetProperty(ref _syncStatus, value); }

        private bool _isInSync;
        /// <summary>The armed or playing mix has its beats together.</summary>
        public bool IsInSync { get => _isInSync; private set => SetProperty(ref _isInSync, value); }

        private bool _hasSyncProblem;
        /// <summary>Sync is on, and can't line this pair up (completely).</summary>
        public bool HasSyncProblem { get => _hasSyncProblem; private set => SetProperty(ref _hasSyncProblem, value); }

        private PlaylistTrackViewModel? _syncGridTrack;
        /// <summary>The track whose beat grid keeps this pair from being lined up; null when it isn't a grid.</summary>
        public PlaylistTrackViewModel? SyncGridTrack
        {
            get => _syncGridTrack;
            private set { if (SetProperty(ref _syncGridTrack, value)) OnPropertyChanged(nameof(CanCheckSyncGrid)); }
        }

        public bool CanCheckSyncGrid => SyncGridTrack != null;

        private ICommand? _checkSyncGridCommand;
        public ICommand CheckSyncGridCommand => _checkSyncGridCommand ??= new AsyncRelayCommand(async () =>
        {
            if (SyncGridTrack is { } track && MixTransitionVm is { } mix) await mix.OpenTrackInCueForgeAsync(track);
        });

        internal const string SyncOffText = "Sync is off. Each track goes back to its own tempo after a mix.";

        /// <summary>Reads both beat grids of the coming pair and gives them to the engine.</summary>
        private async Task PushSyncGridsAsync()
        {
            int version = ++_syncGridVersion;
            if (!IsSyncEnabled || _transitionPlanService is not { } plans || _preloadedQueueIndex is not int index
                || index < 0 || index >= Queue.Count || Queue[index].Model is not { ResolvedFilePath: { Length: > 0 } path } next) return;
            string? outHash = CurrentTrack?.Model?.TrackUniqueHash, inHash = next.TrackUniqueHash;
            try
            {
                var outgoing = string.IsNullOrEmpty(outHash) ? null : await plans.LoadStructureAsync(outHash);
                var incoming = string.IsNullOrEmpty(inHash) ? null : await plans.LoadStructureAsync(inHash);
                Dispatcher.UIThread.Post(() =>
                {
                    // Another pair, or a newer look at this one, came in between.
                    if (version != _syncGridVersion) return;
                    (_syncPair, _syncOutgoing, _syncIncoming) = ((outHash, inHash), outgoing, incoming);
                    _playerService.SetSyncGrids(path, outgoing is null ? null : SyncGrid.From(outgoing), incoming is null ? null : SyncGrid.From(incoming));
                    RefreshSync();
                });
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Sync] Couldn't read the beat grids of {Out} -> {In}", outHash, inHash);
            }
        }

        /// <summary>A grid was corrected (or a track analysed) while its pair is coming up.</summary>
        private void OnSyncTrackAnalysed(string hash)
        {
            if (IsSyncEnabled && (hash == CurrentTrack?.Model?.TrackUniqueHash || hash == DeckNextTrack?.Model?.TrackUniqueHash))
                _ = PushSyncGridsAsync();
        }

        private void RefreshSync()
        {
            bool on = IsSyncEnabled;
            double? bpm = on ? _playerService.SyncBpm : null;
            SyncTempoText = bpm is { } held ? held.ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;
            bool known = _syncPair.Outgoing != null && _syncPair.Outgoing == CurrentTrack?.Model?.TrackUniqueHash
                && _syncPair.Incoming == DeckNextTrack?.Model?.TrackUniqueHash;
            var info = DescribeSync(on, bpm, _playerService.LiveMix?.Sync,
                CurrentTrack?.Title, DeckNextTrack?.Title, known, known ? _syncOutgoing : null, known ? _syncIncoming : null,
                _playerService.LiveMix?.NudgeMilliseconds ?? 0);
            SyncStatus = info.Text;
            IsInSync = info.InSync;
            HasSyncProblem = info.Problem;
            SyncGridTrack = info.Grid switch { SyncSide.Outgoing => CurrentTrack, SyncSide.Incoming => DeckNextTrack, _ => null };
        }

        internal enum SyncSide { None, Outgoing, Incoming }

        internal readonly record struct SyncInfo(string Text, bool InSync = false, bool Problem = false, SyncSide Grid = SyncSide.None);

        /// <param name="mix">What the engine measured; null without a mix.</param>
        /// <param name="nudgeMilliseconds">How far you moved the incoming track off the plan the engine measured.</param>
        /// <param name="known">The pair's analysis has been read, so a missing structure means it has none.</param>
        internal static SyncInfo DescribeSync(bool on, double? heldBpm, MixSync? mix, string? outgoingTitle, string? incomingTitle,
            bool known, TrackStructure? outgoing, TrackStructure? incoming, double nudgeMilliseconds = 0)
        {
            if (!on) return new(SyncOffText);
            if (heldBpm is not { } bpm)
                return outgoingTitle is null
                    ? new("Sync is on. It takes over the tempo of the first track you play.")
                    : new($"Sync can't start: the BPM of {outgoingTitle} isn't known. Analyse it first.", Problem: true);
            string tempo = string.Create(CultureInfo.InvariantCulture, $"{bpm:0.0} BPM");
            if (incomingTitle is null) return new($"Sync holds {tempo}.");
            // Moved by ear on purpose: not a problem to solve, but the grids no longer say the beats are together.
            if (mix is MixSync.Bars or MixSync.Beats && Math.Abs(nudgeMilliseconds) > BeatSync.InSyncBeats * 60_000 / bpm)
                return new(string.Create(CultureInfo.InvariantCulture,
                    $"Nudged {nudgeMilliseconds:+0;-0} ms by ear at {tempo}: {incomingTitle} no longer follows the beat grids."));
            if (mix == MixSync.Bars) return new($"In sync at {tempo}: beats and bars line up.", InSync: true);
            if (mix == MixSync.Beats) return new($"In sync at {tempo}: the beats line up, the bars start on different beats.", InSync: true);
            if (mix == MixSync.Grids)
            {
                string? whose = !known || outgoing?.HitsHeard == incoming?.HitsHeard ? "these tracks" : outgoing is { HitsHeard: true } ? incomingTitle : outgoingTitle;
                return new($"Lined up on the beat grids at {tempo}. The drums of {whose} don't tell ORBIT clearly whether the hits meet too.");
            }
            if (!known) return new($"Sync holds {tempo}.");
            if (outgoing is null) return new($"Not in sync: {outgoingTitle} isn't analysed yet.", Problem: true);
            if (incoming is null) return new($"Not in sync: {incomingTitle} isn't analysed yet.", Problem: true);

            bool reachable = Math.Abs(TempoFold.Ratio(bpm, incoming.Bpm) - 1) <= Services.AudioPlayerService.MaxTempoSyncRatio;
            if (mix == MixSync.None || (mix is null && !reachable))
                return new(string.Create(CultureInfo.InvariantCulture,
                    $"Not in sync: {incomingTitle} is {incoming.Bpm:0.0} BPM, too far from {bpm:0.0}. Sync holds its tempo from there."), Problem: true);
            if (mix is null) return new($"{incomingTitle} will play at {tempo}. Turn on Mix to line up the beats too.");

            var side = !SyncGrid.From(outgoing).Trusted ? SyncSide.Outgoing : !SyncGrid.From(incoming).Trusted ? SyncSide.Incoming : SyncSide.None;
            return side == SyncSide.None
                ? new($"Tempo only, at {tempo}: the saved loop decides where this mix starts, and that is off the beat.", Problem: true)
                : new($"Tempo only, at {tempo}: check the beat grid of {(side == SyncSide.Outgoing ? outgoingTitle : incomingTitle)}.", Problem: true, Grid: side);
        }
    }
}
