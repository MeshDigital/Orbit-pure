using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels;

public sealed record RekordboxGridOption(RekordboxGridChoice Choice, string Text)
{
    public override string ToString() => Text;
}

/// <summary>One track in the "Send to Rekordbox" window.</summary>
public sealed class RekordboxSendRow : INotifyPropertyChanged
{
    private readonly Action _changed;
    private readonly Func<bool> _replacesOwn;
    private RekordboxGridOption? _choice;

    internal RekordboxSendRow(RekordboxSendItem item, Action changed, Func<bool> replacesOwn)
    {
        (Item, _changed, _replacesOwn) = (item, changed, replacesOwn);
        if (item.Verdict == GridVerdict.Same) return;
        var options = new List<RekordboxGridOption> { new(RekordboxGridChoice.LeaveAlone, "Change nothing") };
        // A grid the user made in ORBIT is never replaced; a track without a grid in ORBIT has none to send.
        if (!item.GridIsUsers) options.Insert(0, new(RekordboxGridChoice.Rekordbox, "Use Rekordbox's grid"));
        if (item.OurCues.Count > 0 || item.GridIsUsers || item.Verdict != GridVerdict.Rekordbox) options.Insert(0, new(RekordboxGridChoice.Orbit, "Use ORBIT's grid"));
        Options = options;
        _choice = options.FirstOrDefault(o => o.Choice == item.Grid);
    }

    public RekordboxSendItem Item { get; }
    public string Title => Item.Label;
    public IReadOnlyList<RekordboxGridOption> Options { get; } = Array.Empty<RekordboxGridOption>();
    internal bool ChangedByUser { get; private set; }
    public bool HasChoice => Options.Count > 0;

    public RekordboxGridOption? Choice
    {
        get => _choice;
        set
        {
            if (value is null || value == _choice) return;
            _choice = value;
            ChangedByUser = true;
            Item.Grid = value.Choice;
            Refresh();
            _changed();
        }
    }

    /// <summary>What will happen to this track, in words.</summary>
    public string What
    {
        get
        {
            string cues = CountFormat.Of(Item.OurCues.Count, "cue");
            if (Item.IsNew) return Item.OurCues.Count > 0 ? $"New in Rekordbox, with {cues}" : "New in Rekordbox, without cues";
            if (Item.Grid == RekordboxGridChoice.LeaveAlone)
                return Item.Verdict == GridVerdict.Unclear ? "Stays as it is. The music doesn't say whose beat grid is right: check it by ear" : "Stays as it is";
            bool keepsOwn = Item.CuesDiffer && Item.TheirCuesAreOwn && !_replacesOwn();
            string change = keepsOwn ? "its cues in Rekordbox stay" : Item.CuesDiffer ? Item.TheirCues.Count > 0 ? $"{cues}, replacing {Item.TheirCues.Count}" : cues : "same cues";
            return Item.Grid switch
            {
                RekordboxGridChoice.Orbit => $"{(Item.GridIsUsers ? "The beat grid you set in ORBIT" : "ORBIT's beat grid")}, {change}",
                RekordboxGridChoice.Rekordbox => keepsOwn ? $"ORBIT takes over Rekordbox's beat grid; {change}" : "ORBIT takes over Rekordbox's beat grid and places its automatic cues again",
                _ => Item.CuesDiffer ? char.ToUpperInvariant(change[0]) + change[1..] : "Already the same",
            };
        }
    }

    internal int Order => Item.Verdict == GridVerdict.Unclear ? 0 : HasChoice ? 1 : Item.IsNew ? 2 : Item.CuesDiffer ? 3 : 4;

    internal void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(What)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Choice)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>The "Send to Rekordbox" window: compares, shows what will change, sends, and says what is left to do.</summary>
public sealed class RekordboxSendViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly RekordboxSendService _service;
    private readonly ILogger _logger;
    private readonly string? _playlistName, _inFolder;
    private readonly RekordboxListNode? _folder;
    private readonly IReadOnlyList<PlaylistTrack> _tracks;
    private readonly CancellationTokenSource _cts = new();
    private RekordboxSendPlan? _plan;
    private bool _isBusy = true, _isDone, _replaceOwnCues, _removeOthers;
    private string _status = "Reading Rekordbox's library…", _problem = "", _result = "", _steps = "";
    private double _progress;

    /// <param name="playlistName">Null sends the tracks without a playlist.</param>
    /// <param name="inFolder">The playlist's folder in ORBIT, if any.</param>
    public RekordboxSendViewModel(RekordboxSendService service, string? playlistName, IReadOnlyList<PlaylistTrack> tracks, ILogger logger, string? inFolder = null)
    {
        (_service, _playlistName, _tracks, _logger, _inFolder) = (service, playlistName, tracks, logger, inFolder);
        SendCommand = new AsyncRelayCommand(SendAsync, () => CanSend);
    }

    /// <summary>Sends a whole folder with everything in it.</summary>
    public RekordboxSendViewModel(RekordboxSendService service, RekordboxListNode folder, ILogger logger)
        : this(service, null, folder.All.SelectMany(n => n.Tracks).ToList(), logger) => _folder = folder;

    public string Heading => _folder != null ? $"Send the folder \"{_folder.Name}\" to Rekordbox" : _playlistName != null ? $"Send \"{_playlistName}\" to Rekordbox"
        : _tracks.Count == 1 ? $"Send \"{_tracks[0].Title}\" to Rekordbox" : $"Send {CountFormat.Of(_tracks.Count, "track")} to Rekordbox";

    public ObservableCollection<RekordboxSendRow> Rows { get; } = new();
    public ICommand SendCommand { get; }

    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) Refresh(); } }
    public bool IsDone { get => _isDone; private set { if (Set(ref _isDone, value)) Refresh(); } }
    public bool IsChoosing => !IsBusy && !IsDone && _plan != null;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public double Progress { get => _progress; private set { if (Set(ref _progress, value)) Raise(nameof(HasProgress)); } }
    public bool HasProgress => _progress > 0;
    /// <summary>Why it can't be sent now; empty when it can.</summary>
    public string Problem { get => _problem; private set { if (Set(ref _problem, value)) Raise(nameof(HasProblem)); } }
    public bool HasProblem => _problem.Length > 0;
    public string Result { get => _result; private set => Set(ref _result, value); }
    /// <summary>What to do in Rekordbox; empty when nothing is left.</summary>
    public string Steps { get => _steps; private set { if (Set(ref _steps, value)) Raise(nameof(HasSteps)); } }
    public bool HasSteps => _steps.Length > 0;

    private string _rekordboxOpen = "";
    private bool _checking;
    /// <summary>Set while Rekordbox is open and ORBIT would write into its library.</summary>
    public string RekordboxOpen { get => _rekordboxOpen; private set { if (Set(ref _rekordboxOpen, value)) Refresh(); } }
    public bool IsRekordboxOpen => IsChoosing && Direct && HasWork && _rekordboxOpen.Length > 0;

    /// <summary>
    /// The window calls this every few seconds. Once Rekordbox is closed it compares again: Rekordbox saves
    /// its library when it closes, and cues may have been changed there meanwhile.
    /// </summary>
    public async Task CheckRekordboxAsync()
    {
        if (_checking || !IsChoosing || !Direct) return;
        _checking = true;
        try
        {
            var open = await Task.Run(_service.RekordboxOpenText);
            if (!IsChoosing) return;
            bool closed = RekordboxOpen.Length > 0 && open.Length == 0;
            RekordboxOpen = open;
            if (closed) await CompareAgainAsync("Rekordbox is closed. Comparing again…");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Send to Rekordbox: couldn't tell whether Rekordbox is open; sending checks it again");
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>Compares again and keeps the grids the user chose by hand.</summary>
    private async Task CompareAgainAsync(string status)
    {
        var chosen = Rows.Where(r => r.ChangedByUser).ToDictionary(r => r.Item.Track.ResolvedFilePath, r => r.Item.Grid);
        (Status, Progress, Problem) = (status, 0, "");
        IsBusy = true;
        Rows.Clear();
        _plan = null;
        await LoadAsync();
        foreach (var row in Rows)
            if (chosen.TryGetValue(row.Item.Track.ResolvedFilePath, out var grid) && row.Options.FirstOrDefault(o => o.Choice == grid) is { } option) row.Choice = option;
    }

    private bool Direct => _plan != null && _service.CanWriteDirectly(_plan);
    private bool SendsCues(RekordboxSendItem i) => !i.IsNew && i.CuesDiffer && i.Grid != RekordboxGridChoice.LeaveAlone && (!i.TheirCuesAreOwn || ReplaceOwnCues);
    private int OwnCueTracks => _plan?.Items.Count(i => i.TheirCuesAreOwn && i.CuesDiffer && i.Grid != RekordboxGridChoice.LeaveAlone) ?? 0;

    public bool HasOwnCues => IsChoosing && OwnCueTracks > 0;
    public string OwnCuesText => $"Replace the cues {CountFormat.Of(OwnCueTracks, "track")} already {(OwnCueTracks == 1 ? "has" : "have")} in Rekordbox";
    public bool ReplaceOwnCues
    {
        get => _replaceOwnCues;
        set { if (Set(ref _replaceOwnCues, value)) { foreach (var row in Rows) row.Refresh(); Refresh(); } }
    }

    public bool HasOthers => IsChoosing && Direct && _plan!.OnlyInTheirPlaylist.Count > 0;
    public string OthersText => $"Remove {CountFormat.Of(_plan?.OnlyInTheirPlaylist.Count ?? 0, "track")} from Rekordbox's {(_folder != null ? "playlists" : "playlist")} that {(_plan?.OnlyInTheirPlaylist.Count == 1 ? "isn't" : "aren't")} in ORBIT's";
    public string OthersTip => string.Join(Environment.NewLine, (_plan?.OnlyInTheirPlaylist ?? Array.Empty<string>()).Take(12));
    public bool RemoveOthers { get => _removeOthers; set { if (Set(ref _removeOthers, value)) Refresh(); } }

    /// <summary>The whole send in one or two sentences.</summary>
    public string Summary
    {
        get
        {
            if (_plan == null) return "";
            var parts = new List<string>();
            void Add(int n, string text) { if (n > 0) parts.Add($"{CountFormat.N(n)} {text}"); }
            Add(_plan.Items.Count(i => i.IsNew), "new");
            Add(_plan.Items.Count(SendsCues), "with new cues");
            Add(_plan.Items.Count(i => i.Grid == RekordboxGridChoice.Orbit), "with ORBIT's beat grid");
            Add(_plan.Items.Count(i => i.Grid == RekordboxGridChoice.Rekordbox), "where ORBIT takes over Rekordbox's grid");
            Add(_plan.Items.Count(i => i.Verdict == GridVerdict.Unclear && i.Grid == RekordboxGridChoice.LeaveAlone), "to check by ear");
            string list = _folder != null ? " " + FolderText : _plan.PlaylistName == null ? "" : _plan.PlaylistIsAmbiguous
                ? " Rekordbox has several playlists with this name, so ORBIT leaves them alone."
                : !_plan.PlaylistDiffers ? " The playlist is already the same." : _plan.PlaylistExists ? " The playlist gets ORBIT's order." : " The playlist is new in Rekordbox.";
            return $"{CountFormat.Of(_plan.Items.Count, "track")}: {(parts.Count > 0 ? string.Join(", ", parts) : "nothing to change")}.{list}";
        }
    }

    /// <summary>What happens to the folder's playlists, in a sentence.</summary>
    private string FolderText
    {
        get
        {
            var all = _folder!.All.ToList();
            string lists = CountFormat.Of(all.Count(n => n.Kind == RekordboxListKind.Playlist), "playlist");
            int lines = all.Count(n => n.Kind == RekordboxListKind.Divider);
            string with = lines > 0 ? $" and {CountFormat.Of(lines, "divider")}" : "";
            if (_plan!.FolderProblem != null) return "";
            if (_plan.ReadProblem != null) return $"The folder goes with {lists}{with}.";
            if (!_plan.FolderDiffers) return "The folder is already the same.";
            var changes = _plan.FolderChanges.Where(c => c.Kind == RekordboxListKind.Playlist).ToList();
            var parts = new List<string>();
            void Add(int n, string text) { if (n > 0) parts.Add($"{CountFormat.N(n)} {text}"); }
            Add(changes.Count(c => c.Created), "new");
            Add(changes.Count(c => c.Moved), "moved into the folder");
            Add(changes.Count(c => !c.Created && !c.Moved && c.TracksChanged), "changed");
            Add(changes.Count(c => !c.Created && !c.Moved && !c.TracksChanged), "with the same tracks");
            return $"The folder{(_plan.FolderChanges.Any(c => c is { Kind: RekordboxListKind.Folder, Created: true } && c.Name == _folder.Name) ? ", new in Rekordbox," : "")} gets {lists}{(parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "")}{with}, in ORBIT's order.";
        }
    }

    /// <summary>Every playlist of the folder with what happens to it.</summary>
    public string? SummaryTip => _plan is not { FolderChanges.Count: > 0 } ? null : string.Join(Environment.NewLine, _plan.FolderChanges
        .Where(c => c.Kind is RekordboxListKind.Playlist or RekordboxListKind.Divider)
        .Select(c => $"{c.Name}: {(c.Created ? "new" : c.Deleted ? "goes" : c.Moved ? "moves into the folder" : c.Renamed ? "new name" : c.TracksChanged ? "changes" : c.Touched ? "other place" : "stays as it is")}").Take(40));

    /// <summary>What stays behind and why. Not while sending: under "Sending…" it reads as if that went wrong.</summary>
    public string LeftOutText
    {
        get
        {
            if (IsBusy || _plan is not { LeftOut.Count: > 0 }) return "";
            int noFile = _plan.LeftOut.Count(l => l.EndsWith(RekordboxSendService.NoFile, StringComparison.Ordinal)), twice = _plan.LeftOut.Count - noFile;
            var parts = new List<string>();
            if (noFile > 0) parts.Add($"{CountFormat.Of(noFile, "track")} not downloaded yet, or the file is gone");
            if (twice > 0) parts.Add($"{CountFormat.Of(twice, "track")} twice in Rekordbox's collection");
            return $"{(IsDone ? "Left out" : "Not sent")}: {string.Join("; ", parts)}";
        }
    }
    public string LeftOutTip => string.Join(Environment.NewLine, (_plan?.LeftOut ?? Array.Empty<string>()).Take(20));
    public bool HasLeftOut => LeftOutText.Length > 0;

    /// <summary>How it gets there, said before the button is pressed.</summary>
    public string RouteText
    {
        get
        {
            if (_plan == null) return "";
            if (_plan.ReadProblem != null) return $"{_plan.ReadProblem} ORBIT makes a file you import in Rekordbox.";
            if (Direct)
                return "ORBIT backs up Rekordbox's library and writes straight into it; Rekordbox must be closed."
                    + (_plan.Items.Any(i => !i.IsNew && i.Grid == RekordboxGridChoice.Orbit) ? " Beat grids need one import in Rekordbox afterwards." : "")
                    + (_plan.Items.Any(i => i.IsNew) ? " Rekordbox makes the waveforms of new tracks when it analyses them." : "");
            return "ORBIT makes a file you import in Rekordbox."
                + (_service.DirectWriteIsOn ? "" : " To skip that step, turn on Settings → Advanced → Rekordbox library write.");
        }
    }

    private bool HasWork => _plan is { FolderProblem: null } && (_plan.PlaylistDiffers || _plan.FolderDiffers || (RemoveOthers && HasOthers)
        || _plan.Items.Any(i => i.IsNew || i.Grid is RekordboxGridChoice.Orbit or RekordboxGridChoice.Rekordbox || SendsCues(i)));
    public bool CanSend => IsChoosing && HasWork && !IsRekordboxOpen;
    public string SendLabel => Direct ? "Back up and send" : "Make import file";
    public string CloseLabel => IsDone || (IsChoosing && !HasWork) ? "Close" : "Cancel";

    /// <summary>Compares with Rekordbox. Never throws.</summary>
    public async Task LoadAsync()
    {
        try
        {
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                if (p.Total == 0 || !IsBusy) return;
                Status = $"Listening to the tracks whose beat grids differ: {p.Done} of {p.Total}";
                Progress = 100.0 * p.Done / p.Total;
            });
            var plan = await Task.Run(() => _folder != null ? _service.PlanFolderAsync(_folder, progress, _cts.Token)
                : _service.PlanAsync(_playlistName, _tracks, progress, _cts.Token, _inFolder), _cts.Token);
            _plan = plan;
            Problem = plan.FolderProblem ?? "";
            _rekordboxOpen = Direct ? await Task.Run(_service.RekordboxOpenText) : "";
            foreach (var row in plan.Items.Select(i => new RekordboxSendRow(i, Refresh, () => ReplaceOwnCues)).OrderBy(r => r.Order)) Rows.Add(row);
        }
        catch (OperationCanceledException)
        {
            return; // intentional: the window was closed while comparing.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Send to Rekordbox: comparing failed");
            Problem = $"Couldn't compare with Rekordbox: {ex.Message}";
        }
        IsBusy = false;
        Refresh();
    }

    internal async Task SendAsync()
    {
        if (!CanSend) return;
        Problem = "";
        (Status, Progress) = (Direct ? "Backing up and sending. A big folder can take a minute…" : "Making the import file…", 0);
        IsBusy = true;
        try
        {
            var options = new RekordboxSendOptions(ReplaceOwnCues, RemoveOthers);
            var plan = _plan!;
            // Not cancellable: closing the window mustn't stop a write halfway through its checks.
            var result = await Task.Run(() => _service.SendAsync(plan, options));
            if (result.IsOutdated)
            {
                await CompareAgainAsync("Rekordbox's library changed. Comparing again…");
                Problem = "Rekordbox's library changed after ORBIT compared it, so nothing was sent. This is the new comparison: check it and send again.";
                return;
            }
            if (!result.Success) { Problem = result.Message; return; }
            Steps = StepsFor(result, plan);
            Result = result.Message.Length > 0 ? result.Message : "The import file is ready.";
            IsDone = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Send to Rekordbox failed");
            Problem = $"Sending failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string StepsFor(RekordboxSendResult result, RekordboxSendPlan plan)
    {
        string newTracks = result.WroteDirectly && plan.Items.Any(i => i.IsNew)
            ? "Open Rekordbox. If the new tracks have no waveform yet, select them, right-click → Analyze Track." : "";
        if (result.ImportFile == null) return newTracks;
        if (newTracks.Length > 0) newTracks += Environment.NewLine + Environment.NewLine + "Then, for ORBIT's beat grids:" + Environment.NewLine;
        if (!result.WroteDirectly && plan.Folder is { } folder)
            return RekordboxImportHelp.FolderSteps(result.ImportFile, folder.Name, plan.Items.Any(i => !i.IsNew) ? folder.Name + Services.Library.Rekordbox.RekordboxImportFile.UpdateSuffix : null);
        if (result.WroteDirectly || result.ImportList != plan.PlaylistName) return newTracks + RekordboxImportHelp.TrackSteps(result.ImportFile!, result.ImportList!);
        return RekordboxImportHelp.Steps(result.ImportFile!);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    private void Refresh()
    {
        foreach (var name in new[] { nameof(IsChoosing), nameof(IsRekordboxOpen), nameof(RekordboxOpen), nameof(HasOwnCues), nameof(OwnCuesText), nameof(HasOthers), nameof(OthersText), nameof(OthersTip), nameof(Summary), nameof(SummaryTip),
                     nameof(LeftOutText), nameof(LeftOutTip), nameof(HasLeftOut), nameof(RouteText), nameof(CanSend), nameof(SendLabel), nameof(CloseLabel) }) Raise(name);
        (SendCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    public event PropertyChangedEventHandler? PropertyChanged;
}
