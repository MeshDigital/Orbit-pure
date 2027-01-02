using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Export;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Library.Rekordbox;
using SLSKDONET.Utils;

namespace SLSKDONET.Services.Rekordbox;

/// <summary>What happens to a track's beat grid when it is sent.</summary>
public enum RekordboxGridChoice
{
    /// <summary>The grids agree, or Rekordbox has none: nothing to choose.</summary>
    Nothing,
    /// <summary>Rekordbox gets ORBIT's grid (through the import file; it isn't in Rekordbox's database).</summary>
    Orbit,
    /// <summary>ORBIT takes over Rekordbox's grid and places its automatic cues again.</summary>
    Rekordbox,
    /// <summary>Neither grid nor cues change.</summary>
    LeaveAlone,
}

/// <summary>One file of a send: what both sides have, and what will happen.</summary>
public sealed class RekordboxSendItem
{
    public required PlaylistTrack Track { get; init; }
    public required string Label { get; init; }
    /// <summary>Null for a track that isn't in Rekordbox yet.</summary>
    public RekordboxCollectionTrack? Known { get; init; }
    public IReadOnlyList<RekordboxBeat> TheirGrid { get; init; } = Array.Empty<RekordboxBeat>();
    public IReadOnlyList<RekordboxDbCue> TheirCues { get; init; } = Array.Empty<RekordboxDbCue>();
    public IReadOnlyList<RekordboxPlannedCue> OurCues { get; internal set; } = Array.Empty<RekordboxPlannedCue>();
    public GridVerdict Verdict { get; internal set; } = GridVerdict.Same;
    /// <summary>The user set or confirmed this grid in ORBIT, so it is never replaced.</summary>
    public bool GridIsUsers { get; init; }
    /// <summary>The cues in Rekordbox aren't the ones ORBIT sent last: the user's own work there, or an older write.</summary>
    public bool TheirCuesAreOwn { get; init; }
    public RekordboxGridChoice Grid { get; set; }

    public bool IsNew => Known is null;
    public bool CuesDiffer => OurCues.Count > 0 && !RekordboxSendService.SameCues(OurCues, TheirCues);
}

public sealed record RekordboxSendPlan(string? PlaylistName, IReadOnlyList<PlaylistTrack> Entries, IReadOnlyList<RekordboxSendItem> Items)
{
    /// <summary>Entries without a usable file, or in Rekordbox's collection twice.</summary>
    public IReadOnlyList<string> LeftOut { get; init; } = Array.Empty<string>();
    /// <summary>Tracks that are only in Rekordbox's playlist of this name.</summary>
    public IReadOnlyList<string> OnlyInTheirPlaylist { get; init; } = Array.Empty<string>();
    public bool PlaylistExists { get; init; }
    public bool PlaylistDiffers { get; init; }
    /// <summary>Rekordbox has several playlists of this name, so nothing says which one to change: it gets the tracks only.</summary>
    public bool PlaylistIsAmbiguous { get; init; }
    /// <summary>Set when a whole folder is sent; <see cref="PlaylistName"/> is null then.</summary>
    public RekordboxListNode? Folder { get; init; }
    /// <summary>What sending the folder would do to Rekordbox's playlists.</summary>
    public IReadOnlyList<RekordboxListChange> FolderChanges { get; init; } = Array.Empty<RekordboxListChange>();
    /// <summary>Why the folder can't be sent, such as two playlists of one name in it.</summary>
    public string? FolderProblem { get; init; }
    public bool FolderDiffers => Folder != null && FolderProblem == null && (ReadProblem != null || FolderChanges.Any(c => c.Any));
    /// <summary>The folder of a single playlist, by which Rekordbox's playlists of one name are told apart.</summary>
    internal string? InFolder { get; init; }
    /// <summary>When Rekordbox's library had last changed, as compared.</summary>
    internal DateTime? ComparedAt { get; init; }
    /// <summary>Why Rekordbox's library couldn't be read; everything then goes through the import file.</summary>
    public string? ReadProblem { get; init; }
}

public sealed record RekordboxSendOptions(bool ReplaceOwnCues, bool RemoveOthersFromPlaylist);

/// <param name="ImportFile">Set when Rekordbox still has to import something.</param>
public sealed record RekordboxSendResult(bool Success, string Message, string? ImportFile = null, string? ImportList = null, bool WroteDirectly = false)
{
    /// <summary>Nothing was sent: Rekordbox's library is no longer the one that was compared.</summary>
    public bool IsOutdated { get; init; }
}

/// <summary>
/// "Send to Rekordbox": compares a track or playlist with Rekordbox's library, lets the audio decide whose beat
/// grid is right (<see cref="GridReferee"/>), and brings Rekordbox up to date. With direct writing on, new tracks,
/// cues and the playlist go straight into its database (<see cref="RekordboxDbWriteService"/>, backed up first).
/// ORBIT's beat grids, and everything when direct writing is off, go into one import file.
/// </summary>
public sealed class RekordboxSendService
{
    private const double MaxListenSeconds = 20 * 60; // whole mixes: too much audio in memory, and no single grid
    /// <summary>Under this "file" the cue-sync table remembers what ORBIT last sent to Rekordbox's library.</summary>
    internal const string SnapshotKey = "rekordbox-library";

    /// <summary>How an entry of <see cref="RekordboxSendPlan.LeftOut"/> without a usable file ends.</summary>
    internal const string NoFile = ": no file";

    private readonly ILogger<RekordboxSendService> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly RekordboxLibraryService _library;
    private readonly RekordboxDbWriteService _writer;
    private readonly PlaylistExportService _export;
    private readonly MonoDecoder _decode;
    private readonly Func<string, CancellationToken, Task<CueRegenerationOutcome>> _regenerateCues;

    public RekordboxSendService(ILogger<RekordboxSendService> logger, IDbContextFactory<AppDbContext> dbFactory, RekordboxLibraryService library,
        RekordboxDbWriteService writer, PlaylistExportService export, AudioIngestionPipeline ingestion, AnalyzeTrackStructureJob cueJob)
        : this(logger, dbFactory, library, writer, export, (path, ct) => HalfBeatGridRepairService.DecodeAsync(ingestion, path, ct), cueJob.RegenerateCuesOnlyAsync)
    {
    }

    internal RekordboxSendService(ILogger<RekordboxSendService> logger, IDbContextFactory<AppDbContext> dbFactory, RekordboxLibraryService library,
        RekordboxDbWriteService writer, PlaylistExportService export, MonoDecoder decode, Func<string, CancellationToken, Task<CueRegenerationOutcome>> regenerateCues)
    {
        (_logger, _dbFactory, _library, _writer, _export) = (logger, dbFactory, library, writer, export);
        (_decode, _regenerateCues) = (decode, regenerateCues);
    }

    /// <summary>Always the same file, so it has to be picked in Rekordbox only once.</summary>
    public string ImportFilePath { get; internal set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ORBIT", "ORBIT to Rekordbox.xml");

    /// <summary>Copies ORBIT's library before a send changes beat grids in it. Replaceable in tests.</summary>
    internal Func<Task> BackupOrbitAsync { get; set; } = static () => SqliteBackupHelper.BackupWithRetryAsync(OrbitPaths.LibraryDbPath,
        Path.Combine(Path.GetDirectoryName(OrbitPaths.LibraryDbPath)!, "library.db.bak-before-rekordbox-grids"));

    public bool DirectWriteIsOn => _writer.IsEnabled;

    /// <summary>Whether this plan can go into the database, apart from ORBIT's beat grids.</summary>
    public bool CanWriteDirectly(RekordboxSendPlan plan) =>
        _writer.IsEnabled && _writer.IsAvailable && plan.ReadProblem is null && plan.Items.All(i => !i.IsNew || CanAddDirectly(i.Track.ResolvedFilePath));

    /// <summary>Why direct writing has to wait: Rekordbox is open. Empty when it isn't.</summary>
    public string RekordboxOpenText() => _writer.RunningBlockers() is { Count: > 0 } running ? OpenText(running) : "";

    private static string OpenText(IReadOnlyList<string> running) => running.Contains("rekordbox", StringComparer.OrdinalIgnoreCase)
        ? "Rekordbox is open. Close it first, and quit its icon in the system tray."
        : "Rekordbox is still running in the background. Right-click its icon in the system tray and quit it.";

    // ─── Compare ─────────────────────────────────────────────────────────────

    /// <param name="playlistName">Null sends the tracks without a playlist.</param>
    /// <param name="progress">Tracks listened to, of how many.</param>
    /// <param name="inFolder">The playlist's folder in ORBIT, if any.</param>
    public async Task<RekordboxSendPlan> PlanAsync(string? playlistName, IReadOnlyList<PlaylistTrack> tracks,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default, string? inFolder = null) =>
        (await CompareAsync(playlistName, tracks, inFolder, progress, ct).ConfigureAwait(false)).Plan;

    /// <summary>Compares a whole folder: every track once, and all playlists with Rekordbox's.</summary>
    public async Task<RekordboxSendPlan> PlanFolderAsync(RekordboxListNode folder, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var (plan, collection) = await CompareAsync(null, folder.All.SelectMany(n => n.Tracks).ToList(), null, progress, ct).ConfigureAwait(false);
        plan = plan with { Folder = folder.Only(plan.Entries.ToHashSet()), LeftOut = plan.LeftOut.Distinct().ToList() };
        if (plan.ReadProblem != null) return plan;

        // The bridge works it out itself, the way it will write it. It has to know which tracks will be new.
        var added = plan.Items.Where(i => i.IsNew).Select(i => new RekordboxPlannedTrack(i.Track.ResolvedFilePath, i.Label, Array.Empty<RekordboxPlannedCue>())
            { New = new RekordboxNewTrack(i.Label, null, null, null, null, null, null, 0, 0, 0, 0, 0, 0, "", "") }).ToList();
        var preview = await _writer.PreviewAsync(added, RekordboxWriteMode.Replace, ct, folder: new RekordboxPlannedFolder(plan.Folder)).ConfigureAwait(false);
        if (!preview.Success) return plan with { FolderProblem = preview.Message };
        var titles = Titles(collection);
        return plan with
        {
            FolderChanges = preview.FolderChanges,
            OnlyInTheirPlaylist = preview.FolderChanges.SelectMany(c => c.Others.Select(id => $"{c.Name}: {titles.GetValueOrDefault(id, "?")}")).ToList(),
        };
    }

    private static Dictionary<string, string> Titles(RekordboxCollection collection) =>
        collection.Tracks.ToDictionary(t => t.Id, t => $"{t.Artist} - {t.Title}".Trim(' ', '-'), StringComparer.Ordinal);

    private async Task<(RekordboxSendPlan Plan, RekordboxCollection Collection)> CompareAsync(string? playlistName, IReadOnlyList<PlaylistTrack> tracks, string? inFolder,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        playlistName = string.IsNullOrWhiteSpace(playlistName) ? null : playlistName.Trim();
        var comparedAt = _library.LastChange; // before reading: a change halfway counts as one
        var collectionRead = await _library.ReadCollectionAsync(ct).ConfigureAwait(false);
        var cueRead = collectionRead.Success ? await _library.ReadCuesAsync(ct).ConfigureAwait(false) : RekordboxReadResult.Fail(collectionRead.Message);
        string? problem = collectionRead.Success && cueRead.Success ? null : cueRead.Message;
        var collection = problem == null ? collectionRead.Collection : RekordboxCollection.Empty;
        var cuesById = (problem == null ? cueRead.Tracks : Array.Empty<RekordboxDbTrack>()).ToDictionary(t => t.Id, t => t.Cues, StringComparer.Ordinal);

        var leftOut = new List<string>();
        var entries = new List<PlaylistTrack>();
        foreach (var track in tracks)
        {
            if (string.IsNullOrWhiteSpace(track.ResolvedFilePath) || !File.Exists(track.ResolvedFilePath)) leftOut.Add(LabelOf(track) + NoFile);
            else if (collection.IsAmbiguous(track.ResolvedFilePath)) leftOut.Add($"{LabelOf(track)}: twice in Rekordbox's collection");
            else entries.Add(track);
        }

        var unique = entries.GroupBy(t => RekordboxLibraryService.NormalizePath(t.ResolvedFilePath), StringComparer.Ordinal).Select(g => g.First()).ToList();
        var ours = await LoadOursAsync(unique, ct).ConfigureAwait(false);
        var items = new List<RekordboxSendItem>();
        var toHear = new List<(RekordboxSendItem Item, double[] Ours, double[] Theirs)>();
        foreach (var track in unique)
        {
            ct.ThrowIfCancellationRequested();
            var hash = track.TrackUniqueHash ?? "";
            ours.Features.TryGetValue(hash, out var features);
            var known = collection.Find(track.ResolvedFilePath);
            var theirCues = known != null && cuesById.TryGetValue(known.Id, out var c) ? c : Array.Empty<RekordboxDbCue>();
            var theirGrid = ReadGrid(collection, known);
            var item = new RekordboxSendItem
            {
                Track = track, Label = LabelOf(track), Known = known, TheirCues = theirCues, TheirGrid = theirGrid,
                OurCues = Cues(track, ours.Cues.GetValueOrDefault(hash), features),
                GridIsUsers = features != null && GridWriteRules.IsUserOwned(features),
                TheirCuesAreOwn = theirCues.Count > 0 && Signature(theirCues) != ours.LastSent.GetValueOrDefault(hash),
            };
            items.Add(item);

            var beats = features == null ? Array.Empty<double>() : BeatGridFitter.ParseTicks(features.BeatGridJson);
            var theirs = theirGrid.Select(b => b.TimeSeconds).ToArray();
            if (theirs.Length < 2) continue;
            // Without a grid of ORBIT's own its cues can't be on one either; Rekordbox's grid is all there is.
            if (beats.Length < 2) { if (features != null) item.Verdict = GridVerdict.Rekordbox; continue; }
            if (GridReferee.IsSame(beats, theirs) && !(item.GridIsUsers && !SameBarOne(features!.DownbeatOffsetSeconds, theirGrid))) continue;
            if (item.GridIsUsers) item.Verdict = GridVerdict.Orbit;
            else if (features!.GridSource == GridWriteRules.SourceRekordbox) item.Verdict = GridVerdict.Rekordbox; // edited there since ORBIT took it over
            else if (Duration(features, known) > MaxListenSeconds) item.Verdict = GridVerdict.Unclear;
            else toHear.Add((item, beats, theirs));
        }

        int heard = 0;
        progress?.Report((0, toHear.Count));
        await Parallel.ForEachAsync(toHear, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 4), CancellationToken = ct }, async (job, token) =>
        {
            try
            {
                var (mono, rate) = await _decode(job.Item.Track.ResolvedFilePath, token).ConfigureAwait(false);
                job.Item.Verdict = GridReferee.Decide(job.Ours, job.Theirs, mono, rate);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Send to Rekordbox: couldn't listen to {File}; its grid and cues are left alone", Path.GetFileName(job.Item.Track.ResolvedFilePath));
                job.Item.Verdict = GridVerdict.Unclear;
            }
            progress?.Report((Interlocked.Increment(ref heard), toHear.Count));
        }).ConfigureAwait(false);
        foreach (var item in items) item.Grid = Suggested(item);

        var sameName = playlistName == null ? new List<RekordboxPlaylist>()
            : collection.Playlists.Where(p => string.Equals(p.Name?.Trim(), playlistName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameName.Count > 1 && inFolder != null
            && sameName.Where(p => string.Equals(p.Folder?.Trim(), inFolder.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } here) sameName = here;
        bool ambiguous = sameName.Count > 1;
        var theirList = ambiguous ? null : sameName.FirstOrDefault();
        var ourIds = entries.Select(t => collection.Find(t.ResolvedFilePath)?.Id).ToList();
        var titles = Titles(collection);
        return (new RekordboxSendPlan(playlistName, entries, items)
        {
            InFolder = inFolder,
            LeftOut = leftOut,
            ReadProblem = problem,
            ComparedAt = comparedAt,
            PlaylistExists = theirList != null,
            PlaylistIsAmbiguous = ambiguous,
            PlaylistDiffers = playlistName != null && !ambiguous && (theirList == null || !theirList.Tracks.SequenceEqual(ourIds.Select(id => id ?? ""))),
            OnlyInTheirPlaylist = theirList == null ? Array.Empty<string>()
                : theirList.Tracks.Where(id => !ourIds.Contains(id)).Select(id => titles.GetValueOrDefault(id, "?")).ToList(),
        }, collection);
    }

    private static RekordboxGridChoice Suggested(RekordboxSendItem item) => item.Verdict switch
    {
        GridVerdict.Orbit => RekordboxGridChoice.Orbit,
        GridVerdict.Rekordbox => RekordboxGridChoice.Rekordbox,
        GridVerdict.Unclear => RekordboxGridChoice.LeaveAlone,
        _ => RekordboxGridChoice.Nothing,
    };

    // ─── Send ────────────────────────────────────────────────────────────────

    public async Task<RekordboxSendResult> SendAsync(RekordboxSendPlan plan, RekordboxSendOptions options, CancellationToken ct = default)
    {
        if (plan.FolderProblem != null) return new RekordboxSendResult(false, plan.FolderProblem);
        bool direct = CanWriteDirectly(plan);
        if (direct && _writer.RunningBlockers() is { Count: > 0 } running)
            return new RekordboxSendResult(false, $"{OpenText(running)} Nothing was sent.");
        // Whatever was changed in Rekordbox since the comparison must not be overwritten unseen.
        if (plan.ReadProblem is null && _library.LastChange != plan.ComparedAt)
            return new RekordboxSendResult(false, "Rekordbox's library changed since it was compared. Nothing was sent.") { IsOutdated = true };

        var takeOver = plan.Items.Where(i => i.Grid == RekordboxGridChoice.Rekordbox && !i.GridIsUsers).ToList();
        if (takeOver.Count > 0)
        {
            try
            {
                await BackupOrbitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger.LogError(ex, "Send to Rekordbox: backing up ORBIT's library failed; nothing was changed");
                return new RekordboxSendResult(false, $"ORBIT couldn't back up its own library, so nothing was sent: {ex.Message}");
            }
            foreach (var item in takeOver) await TakeTheirGridAsync(item, ct).ConfigureAwait(false);
        }

        bool SendsCues(RekordboxSendItem i) => i.OurCues.Count > 0 && i.Grid != RekordboxGridChoice.LeaveAlone
            && (i.TheirCues.Count == 0 || !i.TheirCuesAreOwn || options.ReplaceOwnCues) && (i.IsNew || i.CuesDiffer);

        string message = "";
        var importItems = plan.Items.ToList();
        string importList = plan.PlaylistName ?? plan.Folder?.Name ?? "ORBIT tracks";
        var importEntries = plan.Entries;
        if (direct)
        {
            // ORBIT's grid and the cues on it belong together, so those tracks wait for the import.
            var tracks = plan.Items.Where(i => i.IsNew || (i.Grid != RekordboxGridChoice.Orbit && SendsCues(i)))
                .Select(i => new RekordboxPlannedTrack(i.Track.ResolvedFilePath, i.Label, i.OurCues) { New = i.IsNew ? NewDetails(i.Track) : null }).ToList();
            var playlist = plan is { PlaylistName: not null, PlaylistDiffers: true }
                ? new RekordboxPlannedPlaylist(plan.PlaylistName, plan.Entries.Select(t => t.ResolvedFilePath).ToList(), Exact: true, KeepOthers: !options.RemoveOthersFromPlaylist, plan.InFolder)
                : null;
            var folder = plan.Folder != null && (plan.FolderDiffers || (options.RemoveOthersFromPlaylist && plan.OnlyInTheirPlaylist.Count > 0))
                ? new RekordboxPlannedFolder(plan.Folder, KeepOthers: !options.RemoveOthersFromPlaylist)
                : null;
            if (tracks.Count > 0 || playlist != null || folder != null)
            {
                var report = await _writer.WriteAsync(tracks, RekordboxWriteMode.Replace, ct, playlist, folder).ConfigureAwait(false);
                if (!report.Success) return new RekordboxSendResult(false, report.Message);
                await RememberSentAsync(plan.Items.Where(i => report.WrittenPaths.Contains(i.Track.ResolvedFilePath)), ct).ConfigureAwait(false);
                message = report.Message;
            }
            importItems = plan.Items.Where(i => !i.IsNew && i.Grid == RekordboxGridChoice.Orbit).ToList();
            if (importItems.Count == 0)
                return new RekordboxSendResult(true, message.Length > 0 ? message : "Rekordbox already has all of this.", WroteDirectly: true);
            var paths = importItems.Select(i => i.Track).ToHashSet();
            importEntries = plan.Entries.Where(paths.Contains).ToList();
            importList += " (beat grids)";
        }

        var file = new RekordboxImportFile(importItems.ToDictionary(i => i.Track.ResolvedFilePath, i => new RekordboxImportTrack(i.Known,
            Grid: i.Grid == RekordboxGridChoice.Orbit || i.TheirGrid.Count == 0 ? null : i.TheirGrid,
            Cues: i.IsNew || SendsCues(i) || (!i.CuesDiffer && i.TheirCues.Count == 0) ? null : i.TheirCues,
            Update: !i.IsNew && (i.Grid == RekordboxGridChoice.Orbit || SendsCues(i)))))
        {
            CopyPadsToMemory = _writer.CopiesPadsToMemory,
            Folder = direct ? null : plan.Folder,
        };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ImportFilePath)!);
            await _export.ExportToRekordboxXmlAsync(importList, importEntries, ImportFilePath, importFile: file).ConfigureAwait(false);
            File.SetLastWriteTime(ImportFilePath, DateTime.Now); // the safe write keeps the old file's time, as if nothing was sent
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RekordboxExportIntegrityException or InvalidDataException)
        {
            _logger.LogError(ex, "Send to Rekordbox: writing the import file failed");
            return new RekordboxSendResult(false, (message.Length > 0 ? message + " But the" : "The") + $" import file couldn't be written: {ex.Message}", WroteDirectly: message.Length > 0);
        }
        await RememberSentAsync(importItems.Where(SendsCues), ct).ConfigureAwait(false);
        return new RekordboxSendResult(true, message, ImportFilePath, importList, message.Length > 0);
    }

    /// <summary>Stores Rekordbox's grid in ORBIT and places the automatic cues again; cues the user made stay where they are.</summary>
    private async Task TakeTheirGridAsync(RekordboxSendItem item, CancellationToken ct)
    {
        var hash = item.Track.TrackUniqueHash ?? "";
        await using (var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var features = await db.AudioFeatures.FirstOrDefaultAsync(f => f.TrackUniqueHash == hash, ct).ConfigureAwait(false);
            if (features == null || !BeatGridFitter.WriteRekordboxGrid(features, item.TheirGrid, item.TheirGrid.Select(b => b.TimeSeconds).ToArray())) return;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (!await db.CuePoints.AsNoTracking().AnyAsync(c => c.TrackUniqueHash == hash && c.IsAutoGenerated, ct).ConfigureAwait(false)) return;
        }
        var outcome = await _regenerateCues(hash, ct).ConfigureAwait(false);
        if (outcome != CueRegenerationOutcome.Regenerated)
            _logger.LogInformation("Send to Rekordbox: {Track} has Rekordbox's grid now, its cues stayed ({Outcome})", item.Label, outcome);
        var ours = await LoadOursAsync(new[] { item.Track }, ct).ConfigureAwait(false);
        item.OurCues = Cues(item.Track, ours.Cues.GetValueOrDefault(hash), ours.Features.GetValueOrDefault(hash));
    }

    // ─── ORBIT's side ────────────────────────────────────────────────────────

    private sealed record Ours(Dictionary<string, List<CuePointEntity>> Cues, Dictionary<string, AudioFeaturesEntity> Features, Dictionary<string, string> LastSent);

    private async Task<Ours> LoadOursAsync(IReadOnlyList<PlaylistTrack> tracks, CancellationToken ct)
    {
        var hashes = tracks.Select(t => t.TrackUniqueHash).Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList();
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var cues = await db.CuePoints.AsNoTracking().Where(c => hashes.Contains(c.TrackUniqueHash)).ToListAsync(ct).ConfigureAwait(false);
        var features = await db.AudioFeatures.AsNoTracking().Where(f => hashes.Contains(f.TrackUniqueHash)).ToListAsync(ct).ConfigureAwait(false);
        var sent = await db.RekordboxExportCueSync.AsNoTracking().Where(s => s.TargetPath == SnapshotKey && hashes.Contains(s.TrackUniqueHash)).ToListAsync(ct).ConfigureAwait(false);
        return new Ours(
            cues.GroupBy(c => c.TrackUniqueHash).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal),
            features.GroupBy(f => f.TrackUniqueHash).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal),
            sent.GroupBy(s => s.TrackUniqueHash).ToDictionary(g => g.Key, g => g.First().CueSnapshot, StringComparer.Ordinal));
    }

    /// <summary>The cues as the XML export lays them out, without those past the end of the file.</summary>
    private List<RekordboxPlannedCue> Cues(PlaylistTrack track, List<CuePointEntity>? stored, AudioFeaturesEntity? features)
    {
        var all = RekordboxCueLayout.MergeCueSources(stored ?? new List<CuePointEntity>(), track.CuePointsJson, LabelOf(track), _logger);
        var seconds = RekordboxExportIntegrity.GetDurationSeconds(track, features);
        all.RemoveAll(c => RekordboxExportIntegrity.IsPastEnd(c.Timestamp, c.IsLoop, c.LoopEndSeconds, seconds));
        return RekordboxDbWriteService.ToPlannedCues(RekordboxCueLayout.Build(all, track.BPM ?? 0, _writer.CopiesPadsToMemory));
    }

    private async Task RememberSentAsync(IEnumerable<RekordboxSendItem> items, CancellationToken ct)
    {
        var sent = items.Where(i => !string.IsNullOrEmpty(i.Track.TrackUniqueHash)).GroupBy(i => i.Track.TrackUniqueHash!)
            .ToDictionary(g => g.Key, g => Signature(g.First().OurCues), StringComparer.Ordinal);
        if (sent.Count == 0) return;
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var hashes = sent.Keys.ToList();
            var rows = await db.RekordboxExportCueSync.Where(s => s.TargetPath == SnapshotKey && hashes.Contains(s.TrackUniqueHash)).ToListAsync(ct).ConfigureAwait(false);
            foreach (var (hash, cues) in sent)
            {
                var row = rows.FirstOrDefault(r => r.TrackUniqueHash == hash);
                if (row == null) db.RekordboxExportCueSync.Add(row = new RekordboxExportCueSyncEntity { TargetPath = SnapshotKey, TrackUniqueHash = hash });
                (row.CueSnapshot, row.UpdatedAtUtc) = (cues, DateTime.UtcNow);
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The cues are sent; next time ORBIT only asks once more before it replaces them.
            _logger.LogWarning(ex, "Send to Rekordbox: couldn't remember which cues were sent");
        }
    }

    // ─── Comparing ───────────────────────────────────────────────────────────

    /// <summary>Same pads, places (to 2 ms) and names. Colours don't count: an import rounds them to Rekordbox's own.</summary>
    internal static bool SameCues(IReadOnlyList<RekordboxPlannedCue> ours, IReadOnlyList<RekordboxDbCue> theirs)
    {
        if (ours.Count != theirs.Count) return false;
        var a = ours.OrderBy(c => c.Kind).ThenBy(c => c.InMsec).ToList();
        var b = theirs.OrderBy(c => c.Kind).ThenBy(c => c.InMsec).ToList();
        return a.Zip(b).All(p => p.First.Kind == p.Second.Kind && Math.Abs(p.First.InMsec - p.Second.InMsec) <= 2
            && (p.First.OutMsec > 0 ? Math.Abs(p.First.OutMsec - p.Second.OutMsec) <= 2 : !p.Second.IsLoop)
            && (p.First.Comment ?? "").Trim() == (p.Second.Comment ?? "").Trim());
    }

    private static string Signature(IEnumerable<RekordboxPlannedCue> cues) => Signature(cues.Select(c => (c.Kind, c.InMsec, c.OutMsec, c.Comment)));
    private static string Signature(IEnumerable<RekordboxDbCue> cues) => Signature(cues.Select(c => (c.Kind, c.InMsec, c.IsLoop ? c.OutMsec : -1, c.Comment)));
    private static string Signature(IEnumerable<(int Kind, long In, long Out, string? Name)> cues) =>
        string.Join("|", cues.OrderBy(c => c.Kind).ThenBy(c => c.In).Select(c => $"{c.Kind},{c.In},{c.Out},{(c.Name ?? "").Trim()}"));

    private static bool SameBarOne(double downbeat, IReadOnlyList<RekordboxBeat> theirs) => theirs.MinBy(b => Math.Abs(b.TimeSeconds - downbeat)).BeatInBar == 1;

    private IReadOnlyList<RekordboxBeat> ReadGrid(RekordboxCollection collection, RekordboxCollectionTrack? known)
    {
        if (known == null) return Array.Empty<RekordboxBeat>();
        try
        {
            return collection.ReadGrid(known);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Send to Rekordbox: couldn't read Rekordbox's grid of {Track}", known.Title);
            return Array.Empty<RekordboxBeat>();
        }
    }

    private static double Duration(AudioFeaturesEntity features, RekordboxCollectionTrack? known) => Math.Max(features.TrackDuration, known?.Length ?? 0);
    private static string LabelOf(PlaylistTrack t) => string.IsNullOrWhiteSpace(t.Artist) ? t.Title ?? "Unknown" : $"{t.Artist} - {t.Title}";

    // ─── New tracks ──────────────────────────────────────────────────────────

    /// <summary>Rekordbox's number for a file type (djmdContent.FileType); 0 = it can't play this.</summary>
    internal static int FileTypeOf(string path) => AudioFormats.RekordboxKind(path) switch
    {
        "MP3 File" => 1, "M4A File" => 4, "FLAC File" => 5, "WAV File" => 11, "AIFF File" => 12, _ => 0,
    };

    // The row needs the file system's own ID of the file, which ORBIT only reads on Windows.
    private static bool CanAddDirectly(string path) => OperatingSystem.IsWindows() && FileTypeOf(path) > 0;

    private static RekordboxNewTrack NewDetails(PlaylistTrack t)
    {
        var info = new FileInfo(t.ResolvedFilePath);
        return new RekordboxNewTrack(t.Title ?? Path.GetFileNameWithoutExtension(info.Name), t.Artist, t.Album, t.Genres, t.Label, t.MusicalKey, t.Comments,
            Math.Clamp(t.Rating, 0, 5), t.ReleaseDate?.Year ?? 0, Math.Max(0, t.TrackNumber), (int)RekordboxExportIntegrity.GetDurationSeconds(t, null),
            info.Length, FileTypeOf(t.ResolvedFilePath), WindowsFileId(t.ResolvedFilePath), info.CreationTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    internal static string WindowsFileId(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException($"Windows gave no file ID for {Path.GetFileName(path)}.");
        return (((ulong)info.FileIndexHigh << 32) | info.FileIndexLow).ToString(CultureInfo.InvariantCulture);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
}
