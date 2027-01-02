using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Library;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.Services.Rekordbox;

/// <summary>
/// "Send to Rekordbox" against a plain SQLite library with Rekordbox's own tables, through the real bridge.
/// </summary>
[Collection(NonParallelCollection.Name)]
public sealed class RekordboxSendServiceTests : IAsyncLifetime
{
    private const int Rate = 22050;
    private const double First = 0.1, Length = 60;
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly string _dir;
    private readonly string _db;
    private readonly AppConfig _config = new() { EnableRekordboxDbWrite = true };
    private readonly List<string> _regenerated = new();
    private readonly RekordboxDbWriteService _writer;
    private readonly RekordboxSendService _send;
    private int _listened, _backups;
    private IReadOnlyList<string> _running = Array.Empty<string>();

    public RekordboxSendServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "rb-send-" + _run);
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "master.db");
        Execute(Schema);
        var library = new RekordboxLibraryService(NullLogger<RekordboxLibraryService>.Instance)
        {
            BridgePath = RekordboxDbWriteServiceTests.FindBridge(), DatabasePathOverride = _db, PlainDatabaseForTests = true,
        };
        var factory = new Mock<IDbContextFactory<AppDbContext>>();
        factory.Setup(f => f.CreateDbContext()).Returns(() => new AppDbContext());
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new AppDbContext());
        var files = new Mock<IFileWriteService>();
        files.Setup(f => f.WriteAtomicAsync(It.IsAny<string>(), It.IsAny<Func<string, Task>>(), It.IsAny<Func<string, Task<bool>>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string path, Func<string, Task> write, Func<string, Task<bool>>? _, CancellationToken _) => { await write(path); return true; });
        _writer = new RekordboxDbWriteService(NullLogger<RekordboxDbWriteService>.Instance, factory.Object, library, _config)
        {
            BackupRoot = Path.Combine(_dir, "backups"), RunningBlockers = () => _running,
        };
        _send = new RekordboxSendService(NullLogger<RekordboxSendService>.Instance, factory.Object, library, _writer,
            new PlaylistExportService(NullLogger<PlaylistExportService>.Instance, factory.Object, files.Object),
            (_, _) => { Interlocked.Increment(ref _listened); return Task.FromResult((Kicks(), Rate)); },
            (hash, _) => { _regenerated.Add(hash); return Task.FromResult(CueRegenerationOutcome.Regenerated); })
        {
            ImportFilePath = Path.Combine(_dir, "import", "ORBIT to Rekordbox.xml"),
            BackupOrbitAsync = () => { _backups++; return Task.CompletedTask; },
        };
    }

    // ── What happens to each track ───────────────────────────────────────

    [Fact]
    public async Task Grids_TheMusicDecides_AndYourOwnGridAlwaysWins()
    {
        var same = await TrackAsync("same", ours: 0, theirs: 0);
        var orbit = await TrackAsync("orbit", ours: 0, theirs: 0.5);
        var rekordbox = await TrackAsync("rekordbox", ours: 0.5, theirs: 0);
        var mine = await TrackAsync("mine", ours: 0.5, theirs: 0, f => f.GridVerified = true);
        var takenOver = await TrackAsync("taken", ours: 0, theirs: 0.5, f => f.GridSource = GridWriteRules.SourceRekordbox);
        var mix = await TrackAsync("mix", ours: 0, theirs: 0.5, f => f.TrackDuration = 3600);

        var plan = await _send.PlanAsync(null, new[] { same, orbit, rekordbox, mine, takenOver, mix });

        Assert.Equal(new[] { RekordboxGridChoice.Nothing, RekordboxGridChoice.Orbit, RekordboxGridChoice.Rekordbox, RekordboxGridChoice.Orbit, RekordboxGridChoice.Rekordbox, RekordboxGridChoice.LeaveAlone },
            plan.Items.Select(i => i.Grid));
        Assert.Equal(2, _listened); // only where nothing else settles it
        var rows = plan.Items.Select(i => new RekordboxSendRow(i, () => { }, () => false)).ToList();
        Assert.False(rows[0].HasChoice);
        Assert.DoesNotContain(rows[3].Options, o => o.Choice == RekordboxGridChoice.Rekordbox); // your grid isn't up for replacing
        Assert.Contains("by ear", rows[5].What);
    }

    [Fact]
    public async Task Direct_WritesCuesAndTheExactPlaylist_WithRepeats_AndASecondSendChangesNothing()
    {
        var a = await TrackAsync("a", 0, 0);
        var b = await TrackAsync("b", 0, 0);
        await TrackAsync("theirs", 0, 0);
        Playlist("pl", "Friday", "id-theirs", "id-b", "id-a");
        var list = new[] { a, b, a };

        var plan = await _send.PlanAsync("Friday", list);
        Assert.True(plan.PlaylistDiffers);
        Assert.Single(plan.OnlyInTheirPlaylist);
        var result = await _send.SendAsync(plan, new RekordboxSendOptions(false, RemoveOthersFromPlaylist: false));

        Assert.True(result.Success, result.Message);
        Assert.Null(result.ImportFile);
        Assert.Equal(new[] { "id-a", "id-b", "id-a", "id-theirs" }, ListOf("pl")); // tracks of your own stay, at the end
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdCue WHERE ContentID = 'id-a' AND Kind = 1 AND InMsec = 20000"));

        result = await _send.SendAsync(await _send.PlanAsync("Friday", list), new RekordboxSendOptions(false, RemoveOthersFromPlaylist: true));
        Assert.True(result.Success, result.Message);
        Assert.Contains("removed 1 track", result.Message);
        Assert.Equal(new[] { "id-a", "id-b", "id-a" }, ListOf("pl"));

        plan = await _send.PlanAsync("Friday", list);
        Assert.False(plan.PlaylistDiffers);
        Assert.All(plan.Items, i => Assert.False(i.CuesDiffer));
        Assert.All(plan.Items, i => Assert.False(i.TheirCuesAreOwn)); // ORBIT knows it sent them
    }

    [Fact]
    public async Task CuesMadeInRekordbox_StayUnlessYouSayReplace()
    {
        var a = await TrackAsync("a", 0, 0);
        Execute("INSERT INTO djmdCue (ID, ContentID, InMsec, InFrame, OutMsec, Kind, Color, ColorTableIndex, ContentUUID, UUID, created_at, updated_at) VALUES ('own', 'id-a', 5000, 750, -1, 1, 255, 22, 'uuid-a', 'u', '2025-01-01', '2025-01-01')");

        var plan = await _send.PlanAsync(null, new[] { a });
        Assert.True(plan.Items[0].TheirCuesAreOwn);
        Assert.True((await _send.SendAsync(plan, new RekordboxSendOptions(false, false))).Success);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdCue WHERE ID = 'own'"));

        Assert.True((await _send.SendAsync(plan, new RekordboxSendOptions(ReplaceOwnCues: true, false))).Success);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdCue WHERE ID = 'own'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdCue"));
    }

    [Fact]
    public async Task OrbitsGrid_GoesThroughTheImportFile_WithRekordboxsOwnDetails()
    {
        var a = await TrackAsync("a", 0, 0.5);
        Execute("UPDATE djmdContent SET Title = 'My own title', Commnt = 'note', Rating = 4 WHERE ID = 'id-a'");

        var result = await _send.SendAsync(await _send.PlanAsync("Friday", new[] { a }), new RekordboxSendOptions(false, false));

        Assert.True(result.Success, result.Message);
        Assert.True(result.WroteDirectly); // the playlist
        Assert.Equal("Friday (beat grids)", result.ImportList);
        var track = XDocument.Load(result.ImportFile!).Descendants("TRACK").First(t => t.Attribute("Location") != null);
        Assert.Equal(("My own title", "note", "204"), ((string)track.Attribute("Name")!, (string)track.Attribute("Comments")!, (string)track.Attribute("Rating")!));
        Assert.Equal(First, (double)track.Elements("TEMPO").First().Attribute("Inizio")!, 2);
        Assert.Equal(20, (double)track.Elements("POSITION_MARK").Single().Attribute("Start")!, 2);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdCue")); // cues wait for the grid they belong to
    }

    [Fact]
    public async Task RekordboxsGrid_IsTakenOver_AfterABackup_AndCuesArePlacedAgain()
    {
        var a = await TrackAsync("a", 0.5, 0);
        Assert.True((await _send.SendAsync(await _send.PlanAsync(null, new[] { a }), new RekordboxSendOptions(false, false))).Success);

        await using var db = new AppDbContext();
        var f = await db.AudioFeatures.SingleAsync(x => x.TrackUniqueHash == a.TrackUniqueHash);
        Assert.Equal(GridWriteRules.SourceRekordbox, f.GridSource);
        Assert.Equal(First, f.DownbeatOffsetSeconds, 2);
        Assert.Equal(new[] { a.TrackUniqueHash }, _regenerated);
        Assert.Equal(1, _backups);
    }

    [Fact]
    public async Task DirectWritingOff_EverythingGoesInTheImportFile_AndNothingIsWritten()
    {
        _config.EnableRekordboxDbWrite = false;
        var known = await TrackAsync("a", 0, 0);
        var other = await TrackAsync("new", 0, theirs: null);
        var result = await _send.SendAsync(await _send.PlanAsync("Friday", new[] { known, other }), new RekordboxSendOptions(false, false));

        Assert.True(result.Success, result.Message);
        Assert.Equal(("Friday", false), (result.ImportList, result.WroteDirectly));
        var lists = XDocument.Load(result.ImportFile!).Descendants("NODE").Where(n => (string?)n.Attribute("Type") == "1")
            .Select(n => $"{(string?)n.Attribute("Name")}:{(string?)n.Attribute("Entries")}");
        Assert.Equal(new[] { "Friday:2", "Friday (update these tracks):1" }, lists);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdPlaylist"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdCue"));
    }

    [Fact]
    public async Task RekordboxOpen_NothingIsSent()
    {
        _running = new[] { "rekordbox" };
        var a = await TrackAsync("a", 0.5, 0);
        var result = await _send.SendAsync(await _send.PlanAsync("Friday", new[] { a }), new RekordboxSendOptions(false, false));
        Assert.False(result.Success);
        Assert.Contains("Rekordbox is open", result.Message);
        Assert.Empty(_regenerated);
        Assert.False(Directory.Exists(Path.Combine(_dir, "backups")));
    }

    [Fact]
    public async Task TwoPlaylistsWithThisName_StayAsTheyAre_TheCuesStillGo()
    {
        var a = await TrackAsync("a", 0, 0);
        Playlist("p1", "Friday");
        Playlist("p2", "Friday");
        var plan = await _send.PlanAsync("Friday", new[] { a });
        Assert.True(plan.PlaylistIsAmbiguous);
        var result = await _send.SendAsync(plan, new RekordboxSendOptions(false, false));
        Assert.True(result.Success, result.Message);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdSongPlaylist"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdCue"));
    }

    [Fact]
    public async Task PadsCopiedToMemory_IsHonoured_OnBothRoutes()
    {
        _config.RekordboxDuplicateHotCuesAsMemory = true;
        var a = await TrackAsync("a", 0, 0);
        var b = await TrackAsync("b", 0, 0.5);
        var result = await _send.SendAsync(await _send.PlanAsync(null, new[] { a, b }), new RekordboxSendOptions(false, false));
        Assert.True(result.Success, result.Message);
        Assert.Equal(2L, Scalar("SELECT count(*) FROM djmdCue WHERE ContentID = 'id-a'"));
        Assert.Equal(2, XDocument.Load(result.ImportFile!).Descendants("POSITION_MARK").Count());
    }

    // ── New tracks ───────────────────────────────────────────────────────

    [Fact]
    public async Task ANewTrack_IsStoredLikeOneRekordboxHasntAnalysedYet()
    {
        await TrackAsync("a", 0, 0); // a library has at least one track
        Execute("INSERT INTO djmdKey (ID, ScaleName, Seq, UUID, created_at, updated_at) VALUES ('k1', 'Am', 1, 'uk', '2025-01-01', '2025-01-01'); INSERT INTO djmdArtist (ID, Name, UUID, created_at, updated_at) VALUES ('ar1', 'Artist', 'ua', '2025-01-01', '2025-01-01')");
        string path = Path.Combine(_dir, "new.flac");
        await File.WriteAllTextAsync(path, "x");
        var details = new RekordboxNewTrack("Title", "Artist", "Album", "Neurofunk", null, "Am", "hi", 3, 2026, 2, 240, 1234, 5, "4503599627370497", "2026-12-30");
        var report = await _writer.WriteAsync(new[] { new RekordboxPlannedTrack(path, "New", new[] { new RekordboxPlannedCue(1, 1000, -1, 22, "Drop") }) { New = details } },
            RekordboxWriteMode.Replace, default, new RekordboxPlannedPlaylist("Friday", new[] { path }, Exact: true));

        Assert.True(report.Success, report.Message);
        Assert.Contains("added 1 new track", report.Message);
        Assert.Equal(1L, Scalar("""
            SELECT count(*) FROM djmdContent WHERE Title = 'Title' AND ArtistID = 'ar1' AND KeyID = 'k1' AND FileType = 5 AND FileSize = 1234 AND Rating = 3
              AND BPM = 0 AND Analysed = 0 AND AnalysisDataPath = '' AND ContentLink = 14 AND MasterSongID = ID AND MasterDBID = 'db' AND DeviceID = 'dev'
              AND rb_file_id = '4503599627370497' AND rb_local_usn > 500
            """));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdSongPlaylist s JOIN djmdContent c ON c.ID = s.ContentID WHERE c.Title = 'Title' AND s.TrackNo = 1"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdCue q JOIN djmdContent c ON c.ID = q.ContentID AND c.UUID = q.ContentUUID WHERE c.Title = 'Title'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdGenre WHERE Name = 'Neurofunk'"));
    }

    [Fact]
    public async Task ANewTrack_NeedsNoImport_OnWindows()
    {
        await TrackAsync("a", 0, 0);
        var other = await TrackAsync("new", 0, theirs: null);
        var plan = await _send.PlanAsync("Friday", new[] { other });
        Assert.True(plan.Items[0].IsNew);
        Assert.Equal(OperatingSystem.IsWindows(), _send.CanWriteDirectly(plan));
        var result = await _send.SendAsync(plan, new RekordboxSendOptions(false, false));
        Assert.True(result.Success, result.Message);
        Assert.Equal(OperatingSystem.IsWindows(), result.ImportFile == null);
        Assert.Equal(OperatingSystem.IsWindows() ? 2L : 1L, Scalar("SELECT count(*) FROM djmdContent"));
    }

    // ── The window ───────────────────────────────────────────────────────

    [Fact]
    public async Task Window_SaysWhatWillHappen_AndHasNothingToSendAfterwards()
    {
        var a = await TrackAsync("a", 0, 0);
        using (var vm = new RekordboxSendViewModel(_send, "Friday", new[] { a }, NullLogger.Instance))
        {
            await vm.LoadAsync();
            Assert.Equal("1 track: 1 with new cues. The playlist is new in Rekordbox.", vm.Summary);
            Assert.Equal(("Back up and send", "Cancel", true), (vm.SendLabel, vm.CloseLabel, vm.CanSend));
            await vm.SendAsync();
            Assert.True(vm.IsDone, vm.Problem);
            Assert.False(vm.HasSteps);
        }
        using var again = new RekordboxSendViewModel(_send, "Friday", new[] { a }, NullLogger.Instance);
        await again.LoadAsync();
        Assert.False(again.CanSend);
        Assert.Equal("1 track: nothing to change. The playlist is already the same.", again.Summary);
    }

    [Fact]
    public async Task Window_WaitsForRekordboxToClose_ThenComparesAgain()
    {
        var a = await TrackAsync("a", 0, 0);
        _running = new[] { "rekordbox", "rekordboxAgent" };
        using var vm = new RekordboxSendViewModel(_send, "Friday", new[] { a }, NullLogger.Instance);
        string shown = ""; // what the window's text shows
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.RekordboxOpen)) shown = vm.RekordboxOpen; };
        await vm.LoadAsync();
        Assert.Contains("Rekordbox is open", shown);
        Assert.True(vm.IsRekordboxOpen);
        Assert.False(vm.CanSend);

        _running = new[] { "rekordboxAgent" };
        await vm.CheckRekordboxAsync();
        Assert.Contains("system tray", vm.RekordboxOpen);
        Assert.False(vm.CanSend);

        OwnCue(); // made in Rekordbox while the window was open
        _running = Array.Empty<string>();
        await vm.CheckRekordboxAsync();
        Assert.True(vm.CanSend, vm.Problem);
        Assert.True(vm.HasOwnCues); // seen, so it's asked about

        _running = new[] { "rekordbox" }; // and opened again later
        await vm.CheckRekordboxAsync();
        Assert.False(vm.CanSend);
    }

    [Fact]
    public async Task ChangedInRekordboxSinceTheComparison_NothingIsSent_AndItComparesAgain()
    {
        var a = await TrackAsync("a", 0, 0);
        using var vm = new RekordboxSendViewModel(_send, null, new[] { a }, NullLogger.Instance);
        await vm.LoadAsync();
        OwnCue();
        await vm.SendAsync();
        Assert.False(vm.IsDone);
        Assert.Contains("nothing was sent", vm.Problem);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdCue WHERE ID = 'own'"));
        Assert.True(vm.HasOwnCues);
    }

    [Fact]
    public async Task RekordboxOpenedDuringTheBackup_NothingIsWritten()
    {
        var a = await TrackAsync("a", 0, 0);
        var plan = await _send.PlanAsync(null, new[] { a });
        _writer.RunningBlockers = () => Directory.Exists(Path.Combine(_dir, "backups")) ? new[] { "rekordbox" } : Array.Empty<string>();
        var result = await _send.SendAsync(plan, new RekordboxSendOptions(false, false));
        Assert.False(result.Success);
        Assert.Contains("opened while", result.Message);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdCue"));
    }

    // ── Whole folders ────────────────────────────────────────────────────

    private static readonly RekordboxSendOptions Keep = new(false, false);
    private const string Line = "\u2500\u2500\u2500\u2500";

    /// <summary>"name(track, track)" for everything in a folder, in Rekordbox's order; checks the numbering.</summary>
    private List<string> InFolder(string folderName)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.Name || CASE WHEN p.Attribute = 1 THEN '/' ELSE '(' || coalesce((SELECT group_concat(t, ',') FROM (SELECT ContentID t FROM djmdSongPlaylist WHERE PlaylistID = p.ID ORDER BY TrackNo)), '') || ')' END, p.Seq
            FROM djmdPlaylist p JOIN djmdPlaylist f ON f.ID = p.ParentID AND f.Attribute = 1 AND f.Name = '{folderName}' ORDER BY p.Seq
            """;
        using var r = cmd.ExecuteReader();
        var names = new List<string>();
        while (r.Read()) { names.Add(r.GetString(0)); Assert.Equal(names.Count, r.GetInt32(1)); }
        return names;
    }

    [Fact]
    public async Task AFolder_GoesInOneSend_WithItsPlaylistsDividersAndOrder()
    {
        var (a, b) = (await TrackAsync("a", 0, 0), await TrackAsync("b", 0, 0));
        Playlist("900", "Warm up", "id-b");      // sent by itself before: moves into the folder
        Playlist("901", "Elsewhere", "id-a");    // not in this folder: stays
        File.WriteAllText(Path.Combine(_dir, "masterPlaylists6.xml"), """
            <?xml version="1.0" encoding="UTF-8"?>

            <MASTER_PLAYLIST Version="3.0.0" AutomaticSync="0">
              <PLAYLISTS>
                <NODE Id="384" ParentId="0" Attribute="0" Timestamp="1" Lib_Type="0" CheckType="0"/>
              </PLAYLISTS>
            </MASTER_PLAYLIST>
            """);
        RekordboxListNode Sets(params RekordboxListNode[] nodes) => RekordboxListNode.Folder("Sets", nodes);
        var folder = Sets(RekordboxListNode.Folder("Old", new[] { RekordboxListNode.Playlist("2025", new[] { a }) }),
            RekordboxListNode.Playlist("Peak", new[] { a, b }), RekordboxListNode.Divider("House"), RekordboxListNode.Playlist("Warm up", new[] { a, b }),
            RekordboxListNode.Divider(null), RekordboxListNode.Divider(""));

        var plan = await _send.PlanFolderAsync(folder);
        Assert.Null(plan.FolderProblem);
        Assert.True(plan.FolderDiffers);
        Assert.Equal(2, plan.Items.Count); // every track once
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdPlaylist WHERE Attribute = 1")); // comparing writes nothing
        var result = await _send.SendAsync(plan, Keep);

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "Old/", "Peak(id-a,id-b)", $"{Line} House {Line}()", "Warm up(id-a,id-b)", new string('\u2500', 16) + "()", new string('\u2500', 17) + "()" }, InFolder("Sets"));
        Assert.Equal(new[] { "2025(id-a)" }, InFolder("Old"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdPlaylist WHERE Name = 'Warm up'"));
        Assert.Equal(1L, Scalar("SELECT Seq FROM djmdPlaylist WHERE ID = '901'"));
        Assert.Equal(Scalar("SELECT max(rb_local_usn) FROM djmdPlaylist UNION SELECT max(rb_local_usn) FROM djmdSongPlaylist ORDER BY 1 DESC LIMIT 1"),
            Scalar("SELECT int_1 FROM agentRegistry WHERE registry_id = 'localUpdateCount'"));
        Assert.Single(Directory.GetDirectories(Path.Combine(_dir, "backups")));

        // Rekordbox's own list of playlists says the same.
        var xml = XDocument.Load(Path.Combine(_dir, "masterPlaylists6.xml")).Descendants("NODE").ToDictionary(n => (string)n.Attribute("Id")!);
        string sets = Scalar("SELECT ID FROM djmdPlaylist WHERE Name = 'Sets'").ToString("X");
        Assert.Equal(("0", "1"), ((string?)xml[sets].Attribute("ParentId"), (string?)xml[sets].Attribute("Attribute")));
        Assert.Equal(sets, (string?)xml["384"].Attribute("ParentId"));
        Assert.Equal(8, xml.Count(n => n.Key != "385"));

        // Again: nothing left to do. Then other names and places in ORBIT, and a playlist Rekordbox alone has.
        plan = await _send.PlanFolderAsync(folder);
        Assert.False(plan.FolderDiffers, string.Join("; ", plan.FolderChanges.Where(c => c.Any)));
        Execute($"INSERT INTO djmdPlaylist (ID, Seq, Name, Attribute, ParentID, UUID, created_at, updated_at) VALUES ('902', 7, 'Mine', 0, '{Scalar("SELECT ID FROM djmdPlaylist WHERE Name = 'Sets'")}', 'u', '2025-01-01', '2025-01-01')");
        folder = Sets(RekordboxListNode.Playlist("Warm up", new[] { b }), RekordboxListNode.Divider("Techno"), RekordboxListNode.Playlist("Peak", new[] { a, b }));
        plan = await _send.PlanFolderAsync(folder);
        Assert.Equal(new[] { "Warm up: a" }, plan.OnlyInTheirPlaylist);
        Assert.True((await _send.SendAsync(plan, new RekordboxSendOptions(false, RemoveOthersFromPlaylist: true))).Success);
        Assert.Equal(new[] { "Warm up(id-b)", $"{Line} Techno {Line}()", "Peak(id-a,id-b)", "Old/", "Mine()" }, InFolder("Sets"));
        Assert.Equal(6, XDocument.Load(Path.Combine(_dir, "masterPlaylists6.xml")).Descendants("NODE").Count(n => (string?)n.Attribute("Id") != "386"));
    }

    [Fact]
    public async Task ATrackThatIsNew_IsInTheFoldersPlaylistsAtOnce()
    {
        if (!OperatingSystem.IsWindows()) return; // new tracks only go in directly on Windows
        var (a, b) = (await TrackAsync("a", 0, 0), await TrackAsync("new", 0, theirs: null));
        var plan = await _send.PlanFolderAsync(RekordboxListNode.Folder("Sets", new[] { RekordboxListNode.Playlist("Peak", new[] { b, a }) }));
        Assert.Equal(2, plan.FolderChanges.Single(c => c.Name == "Peak").TracksAdded);
        var result = await _send.SendAsync(plan, Keep);
        Assert.True(result.Success, result.Message);
        Assert.Equal(2L, Scalar("SELECT count(*) FROM djmdSongPlaylist"));
    }

    [Fact]
    public async Task AFolderWithOneNameTwice_IsNotSent_AndSaysWhy()
    {
        var a = await TrackAsync("a", 0, 0);
        Execute("INSERT INTO djmdPlaylist (ID, Seq, Name, Attribute, ParentID, UUID, created_at, updated_at) VALUES ('800', 1, 'Sets', 1, 'root', 'u', '2025-01-01', '2025-01-01')");
        Playlist("801", "Peak");
        Playlist("802", "Peak");
        Execute("UPDATE djmdPlaylist SET ParentID = '800' WHERE Name = 'Peak'");
        var folder = RekordboxListNode.Folder("Sets", new[] { RekordboxListNode.Playlist("Peak", new[] { a }) });
        using var vm = new RekordboxSendViewModel(_send, folder, NullLogger.Instance);
        await vm.LoadAsync();
        Assert.Contains("more than one playlist called 'Peak'", vm.Problem);
        Assert.False(vm.CanSend);
        Assert.False((await _send.SendAsync(await _send.PlanFolderAsync(folder), Keep)).Success);
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdSongPlaylist"));
    }

    [Fact]
    public async Task AFolderInsideItself_IsNeverMade()
    {
        var a = await TrackAsync("a", 0, 0);
        var plan = await _send.PlanFolderAsync(RekordboxListNode.Folder("Sets", new[] { RekordboxListNode.Folder("Sets", new[] { RekordboxListNode.Playlist("Peak", new[] { a }) }) }));
        Assert.True((await _send.SendAsync(plan, Keep)).Success);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdPlaylist WHERE Name = 'Sets' AND ParentID = 'root'"));
        Assert.Equal(1L, Scalar("SELECT count(*) FROM djmdPlaylist i JOIN djmdPlaylist o ON o.ID = i.ParentID WHERE i.Name = 'Sets' AND o.Name = 'Sets'"));
        plan = await _send.PlanFolderAsync(RekordboxListNode.Folder("Sets", new[] { RekordboxListNode.Folder("Sets", new[] { RekordboxListNode.Playlist("Peak", new[] { a }) }) }));
        Assert.False(plan.FolderDiffers);
    }

    [Fact]
    public async Task WithoutDirectWriting_TheImportFileHasTheFolder()
    {
        _config.EnableRekordboxDbWrite = false;
        var (a, b) = (await TrackAsync("a", 0, 0), await TrackAsync("b", 0, theirs: null));
        var folder = RekordboxListNode.Folder("Sets", new[]
        {
            RekordboxListNode.Folder("Old", new[] { RekordboxListNode.Playlist("2025", new[] { a }) }),
            RekordboxListNode.Playlist("Peak", new[] { a, b }), RekordboxListNode.Divider("House"), RekordboxListNode.Playlist("Empty", Array.Empty<PlaylistTrack>()),
        });
        var result = await _send.SendAsync(await _send.PlanFolderAsync(folder), Keep);
        Assert.True(result.Success, result.Message);
        var xml = XDocument.Load(result.ImportFile!);
        Assert.Equal(2, xml.Descendants("COLLECTION").Single().Elements("TRACK").Count());
        var sets = xml.Descendants("NODE").Single(n => (string?)n.Attribute("Name") == "Sets");
        Assert.Equal(new[] { "Old:0:", "Peak:1:2", $"{Line} House {Line}:1:0", "Empty:1:0" },
            sets.Elements("NODE").Select(n => $"{(string?)n.Attribute("Name")}:{(string?)n.Attribute("Type")}:{(string?)n.Attribute("Entries")}"));
        Assert.Contains(xml.Descendants("NODE"), n => (string?)n.Attribute("Name") == "Sets (update these tracks)");
        Assert.Equal(0L, Scalar("SELECT count(*) FROM djmdPlaylist"));
    }

    [Fact]
    public async Task OnePlaylist_WhoseNameIsThereTwice_IsTheOneInItsOwnFolder()
    {
        var a = await TrackAsync("a", 0, 0);
        Execute("INSERT INTO djmdPlaylist (ID, Seq, Name, Attribute, ParentID, UUID, created_at, updated_at) VALUES ('800', 1, 'Sets', 1, 'root', 'u', '2025-01-01', '2025-01-01')");
        Playlist("p1", "Friday");
        Playlist("p2", "Friday");
        Execute("UPDATE djmdPlaylist SET ParentID = '800' WHERE ID = 'p2'");
        Assert.True((await _send.PlanAsync("Friday", new[] { a })).PlaylistIsAmbiguous);
        var plan = await _send.PlanAsync("Friday", new[] { a }, inFolder: "Sets");
        Assert.False(plan.PlaylistIsAmbiguous);
        var result = await _send.SendAsync(plan, Keep);
        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "id-a" }, ListOf("p2"));
        Assert.Empty(ListOf("p1"));
    }

    private void OwnCue()
    {
        Execute("INSERT INTO djmdCue (ID, ContentID, InMsec, InFrame, OutMsec, Kind, Color, ColorTableIndex, ContentUUID, UUID, created_at, updated_at) VALUES ('own', 'id-a', 5000, 750, -1, 1, 255, 22, 'uuid-a', 'u', '2025-01-01', '2025-01-01')");
        File.SetLastWriteTimeUtc(_db, DateTime.UtcNow.AddSeconds(5));
    }

    // ── Made-up music and library ────────────────────────────────────────

    private static double[] Grid(double shift) =>
        Enumerable.Range(0, (int)((Length - First) / (60 / 126.0)) - 5).Select(k => Math.Round(First + (k + shift) * 60 / 126.0, 3)).ToArray();

    /// <summary>Kick on every beat, clap on 2 and 4, hi-hat between, at 126 BPM.</summary>
    private static float[] Kicks()
    {
        var x = new float[(int)(Rate * Length)];
        var noise = new Random(1);
        void Hit(double beat, double hz, double level, double decay, double noisy)
        {
            int at = (int)((First + beat * 60 / 126.0) * Rate);
            for (int i = 0; i < Rate / 6 && at + i < x.Length; i++)
                x[at + i] += (float)(level * Math.Exp(-i / (Rate * decay)) * ((1 - noisy) * Math.Sin(2 * Math.PI * hz * i / Rate) + noisy * (noise.NextDouble() * 2 - 1)));
        }
        for (int beat = 0; beat < 120; beat++)
        {
            Hit(beat, 55, 0.7, 0.05, 0.05);
            if (beat % 2 == 1) Hit(beat, 220, 0.5, 0.04, 0.5);
            Hit(beat + 0.5, 5000, 0.05, 0.01, 1);
        }
        return x;
    }

    /// <summary>A track with one cue in ORBIT. Shifts are in beats; no <paramref name="theirs"/> = not in Rekordbox.</summary>
    private async Task<PlaylistTrack> TrackAsync(string name, double ours, double? theirs, Action<AudioFeaturesEntity>? change = null)
    {
        string file = Path.Combine(_dir, name + ".flac"), hash = _run + name;
        await File.WriteAllTextAsync(file, "x");
        var grid = Grid(ours);
        var features = new AudioFeaturesEntity
        {
            TrackUniqueHash = hash, Bpm = 126, BeatGridJson = JsonSerializer.Serialize(grid), DownbeatOffsetSeconds = grid[0], TrackDuration = Length,
            GridSource = GridWriteRules.SourceAnalysis, GridConfidence = 0.9f,
        };
        change?.Invoke(features);
        await using (var db = new AppDbContext())
        {
            db.AudioFeatures.Add(features);
            db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = hash, TimestampInSeconds = 20, Label = "Drop", IsAutoGenerated = true, SlotIndex = 0 });
            await db.SaveChangesAsync();
        }
        if (theirs is { } shift)
        {
            var anlz = Path.Combine(_dir, "share", "PIONEER", name, "ANLZ0000.DAT");
            Directory.CreateDirectory(Path.GetDirectoryName(anlz)!);
            await File.WriteAllBytesAsync(anlz, Anlz(Grid(shift)));
            Execute($"INSERT INTO djmdContent (ID, FolderPath, Title, BPM, Length, AnalysisDataPath, MasterDBID, DeviceID, UUID, created_at, updated_at) VALUES ('id-{name}', '{file.Replace('\\', '/')}', '{name}', 12600, 60, '/PIONEER/{name}/ANLZ0000.DAT', 'db', 'dev', 'uuid-{name}', '2025-01-01', '2025-01-01')");
        }
        return new PlaylistTrack { Title = name, Artist = "Artist", TrackUniqueHash = hash, ResolvedFilePath = file, BPM = 126, ActualDurationSeconds = (int)Length };
    }

    private static byte[] Anlz(double[] beats)
    {
        var bytes = new List<byte>();
        void U32(uint v) => bytes.AddRange(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
        bytes.AddRange(Encoding.ASCII.GetBytes("PMAI"));
        uint tag = (uint)(24 + beats.Length * 8);
        U32(28); U32(28 + tag); U32(0); U32(0); U32(0); U32(0);
        bytes.AddRange(Encoding.ASCII.GetBytes("PQTZ"));
        U32(24); U32(tag); U32(0); U32(0x80000); U32((uint)beats.Length);
        for (int i = 0; i < beats.Length; i++) { U32((uint)((i % 4 + 1) << 16 | 12600)); U32((uint)Math.Round(beats[i] * 1000)); }
        return bytes.ToArray();
    }

    private void Playlist(string id, string name, params string[] tracks)
    {
        Execute($"INSERT INTO djmdPlaylist (ID, Seq, Name, Attribute, ParentID, UUID, created_at, updated_at) VALUES ('{id}', 1, '{name}', 0, 'root', 'u-{id}', '2025-01-01', '2025-01-01')");
        for (int i = 0; i < tracks.Length; i++)
            Execute($"INSERT INTO djmdSongPlaylist (ID, PlaylistID, ContentID, TrackNo, UUID, created_at, updated_at) VALUES ('{id}-{i}', '{id}', '{tracks[i]}', {i + 1}, 'u-{id}-{i}', '2025-01-01', '2025-01-01')");
    }

    private List<string> ListOf(string playlist)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT ContentID, TrackNo FROM djmdSongPlaylist WHERE PlaylistID = '{playlist}' ORDER BY TrackNo";
        using var r = cmd.ExecuteReader();
        var ids = new List<string>();
        while (r.Read()) { ids.Add(r.GetString(0)); Assert.Equal(ids.Count, r.GetInt32(1)); } // numbered 1..n
        return ids;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection($"Data Source={_db};Pooling=False");
        c.Open();
        return c;
    }

    private void Execute(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using (var db = new AppDbContext())
        {
            db.AudioFeatures.RemoveRange(db.AudioFeatures.Where(f => f.TrackUniqueHash.StartsWith(_run)));
            db.CuePoints.RemoveRange(db.CuePoints.Where(c => c.TrackUniqueHash.StartsWith(_run)));
            db.RekordboxExportCueSync.RemoveRange(db.RekordboxExportCueSync.Where(s => s.TrackUniqueHash.StartsWith(_run)));
            await db.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    // Rekordbox 7's own table definitions.
    private const string Schema = """
            CREATE TABLE `djmdAlbum` (`ID` VARCHAR(255) PRIMARY KEY, `Name` VARCHAR(255) DEFAULT NULL, `AlbumArtistID` VARCHAR(255) DEFAULT NULL, `ImagePath` VARCHAR(255) DEFAULT NULL, `Compilation` INTEGER DEFAULT NULL, `SearchStr` VARCHAR(255) DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdArtist` (`ID` VARCHAR(255) PRIMARY KEY, `Name` VARCHAR(255) DEFAULT NULL, `SearchStr` VARCHAR(255) DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdContent` (`ID` VARCHAR(255) PRIMARY KEY, `FolderPath` VARCHAR(255) DEFAULT NULL, `FileNameL` VARCHAR(255) DEFAULT NULL, `FileNameS` VARCHAR(255) DEFAULT NULL, `Title` VARCHAR(255) DEFAULT NULL, `ArtistID` VARCHAR(255) DEFAULT NULL, `AlbumID` VARCHAR(255) DEFAULT NULL, `GenreID` VARCHAR(255) DEFAULT NULL, `BPM` INTEGER DEFAULT NULL, `Length` INTEGER DEFAULT NULL, `TrackNo` INTEGER DEFAULT NULL, `BitRate` INTEGER DEFAULT NULL, `BitDepth` INTEGER DEFAULT NULL, `Commnt` TEXT DEFAULT NULL, `FileType` INTEGER DEFAULT NULL, `Rating` INTEGER DEFAULT NULL, `ReleaseYear` INTEGER DEFAULT NULL, `RemixerID` VARCHAR(255) DEFAULT NULL, `LabelID` VARCHAR(255) DEFAULT NULL, `OrgArtistID` VARCHAR(255) DEFAULT NULL, `KeyID` VARCHAR(255) DEFAULT NULL, `StockDate` VARCHAR(255) DEFAULT NULL, `ColorID` VARCHAR(255) DEFAULT NULL, `DJPlayCount` INTEGER DEFAULT NULL, `ImagePath` VARCHAR(255) DEFAULT NULL, `MasterDBID` VARCHAR(255) DEFAULT NULL, `MasterSongID` VARCHAR(255) DEFAULT NULL, `AnalysisDataPath` VARCHAR(255) DEFAULT NULL, `SearchStr` VARCHAR(255) DEFAULT NULL, `FileSize` INTEGER DEFAULT NULL, `DiscNo` INTEGER DEFAULT NULL, `ComposerID` VARCHAR(255) DEFAULT NULL, `Subtitle` VARCHAR(255) DEFAULT NULL, `SampleRate` INTEGER DEFAULT NULL, `DisableQuantize` INTEGER DEFAULT NULL, `Analysed` INTEGER DEFAULT NULL, `ReleaseDate` VARCHAR(255) DEFAULT NULL, `DateCreated` VARCHAR(255) DEFAULT NULL, `ContentLink` INTEGER DEFAULT NULL, `Tag` VARCHAR(255) DEFAULT NULL, `ModifiedByRBM` VARCHAR(255) DEFAULT NULL, `HotCueAutoLoad` VARCHAR(255) DEFAULT NULL, `DeliveryControl` VARCHAR(255) DEFAULT NULL, `DeliveryComment` VARCHAR(255) DEFAULT NULL, `CueUpdated` VARCHAR(255) DEFAULT NULL, `AnalysisUpdated` VARCHAR(255) DEFAULT NULL, `TrackInfoUpdated` VARCHAR(255) DEFAULT NULL, `Lyricist` VARCHAR(255) DEFAULT NULL, `ISRC` VARCHAR(255) DEFAULT NULL, `SamplerTrackInfo` INTEGER DEFAULT NULL, `SamplerPlayOffset` INTEGER DEFAULT NULL, `SamplerGain` FLOAT DEFAULT NULL, `VideoAssociate` VARCHAR(255) DEFAULT NULL, `LyricStatus` INTEGER DEFAULT NULL, `ServiceID` INTEGER DEFAULT NULL, `OrgFolderPath` VARCHAR(255) DEFAULT NULL, `Reserved1` TEXT DEFAULT NULL, `Reserved2` TEXT DEFAULT NULL, `Reserved3` TEXT DEFAULT NULL, `Reserved4` TEXT DEFAULT NULL, `ExtInfo` TEXT DEFAULT NULL, `rb_file_id` VARCHAR(255) DEFAULT NULL, `DeviceID` VARCHAR(255) DEFAULT NULL, `rb_LocalFolderPath` VARCHAR(255) DEFAULT NULL, `SrcID` VARCHAR(255) DEFAULT NULL, `SrcTitle` VARCHAR(255) DEFAULT NULL, `SrcArtistName` VARCHAR(255) DEFAULT NULL, `SrcAlbumName` VARCHAR(255) DEFAULT NULL, `SrcLength` INTEGER DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdGenre` (`ID` VARCHAR(255) PRIMARY KEY, `Name` VARCHAR(255) DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdKey` (`ID` VARCHAR(255) PRIMARY KEY, `ScaleName` VARCHAR(255) DEFAULT NULL, `Seq` INTEGER DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdLabel` (`ID` VARCHAR(255) PRIMARY KEY, `Name` VARCHAR(255) DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdCue` (`ID` VARCHAR(255) PRIMARY KEY, `ContentID` VARCHAR(255) DEFAULT NULL, `InMsec` INTEGER DEFAULT NULL, `InFrame` INTEGER DEFAULT NULL, `InMpegFrame` INTEGER DEFAULT NULL, `InMpegAbs` INTEGER DEFAULT NULL, `OutMsec` INTEGER DEFAULT NULL, `OutFrame` INTEGER DEFAULT NULL, `OutMpegFrame` INTEGER DEFAULT NULL, `OutMpegAbs` INTEGER DEFAULT NULL, `Kind` INTEGER DEFAULT NULL, `Color` INTEGER DEFAULT NULL, `ColorTableIndex` INTEGER DEFAULT NULL, `ActiveLoop` INTEGER DEFAULT NULL, `Comment` VARCHAR(255) DEFAULT NULL, `BeatLoopSize` INTEGER DEFAULT NULL, `CueMicrosec` INTEGER DEFAULT NULL, `InPointSeekInfo` VARCHAR(255) DEFAULT NULL, `OutPointSeekInfo` VARCHAR(255) DEFAULT NULL, `ContentUUID` VARCHAR(255) DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `agentRegistry` (`registry_id` VARCHAR(255) PRIMARY KEY, `id_1` VARCHAR(255) DEFAULT NULL, `id_2` VARCHAR(255) DEFAULT NULL, `int_1` BIGINT DEFAULT NULL, `int_2` BIGINT DEFAULT NULL, `str_1` VARCHAR(255) DEFAULT NULL, `str_2` VARCHAR(255) DEFAULT NULL, `date_1` DATETIME DEFAULT NULL, `date_2` DATETIME DEFAULT NULL, `text_1` TEXT DEFAULT NULL, `text_2` TEXT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdProperty` (`DBID` VARCHAR(255) PRIMARY KEY, `DBVersion` VARCHAR(255) DEFAULT NULL, `BaseDBDrive` VARCHAR(255) DEFAULT NULL, `CurrentDBDrive` VARCHAR(255) DEFAULT NULL, `DeviceID` VARCHAR(255) DEFAULT NULL, `Reserved1` TEXT DEFAULT NULL, `Reserved2` TEXT DEFAULT NULL, `Reserved3` TEXT DEFAULT NULL, `Reserved4` TEXT DEFAULT NULL, `Reserved5` TEXT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdPlaylist` (`ID` VARCHAR(255) PRIMARY KEY, `Seq` INTEGER DEFAULT NULL, `Name` VARCHAR(255) DEFAULT NULL, `ImagePath` VARCHAR(255) DEFAULT NULL, `Attribute` INTEGER DEFAULT 0, `ParentID` VARCHAR(255) DEFAULT NULL, `SmartList` TEXT DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE TABLE `djmdSongPlaylist` (`ID` VARCHAR(255) PRIMARY KEY, `PlaylistID` VARCHAR(255) DEFAULT NULL, `ContentID` VARCHAR(255) DEFAULT NULL, `TrackNo` INTEGER DEFAULT NULL, `UUID` VARCHAR(255) DEFAULT NULL, `rb_data_status` INTEGER DEFAULT 0, `rb_local_data_status` INTEGER DEFAULT 0, `rb_local_deleted` TINYINT(1) DEFAULT 0, `rb_local_synced` TINYINT(1) DEFAULT 0, `usn` BIGINT DEFAULT NULL, `rb_local_usn` BIGINT DEFAULT NULL, `created_at` DATETIME NOT NULL, `updated_at` DATETIME NOT NULL);
            CREATE INDEX `djmd_cue__content_i_d_rb_local_deleted` ON `djmdCue` (`ContentID`, `rb_local_deleted`);
            INSERT INTO djmdProperty VALUES ('1', '6000', '', '', 'dev', NULL, NULL, NULL, NULL, NULL, '2025-01-01', '2025-01-01');
            INSERT INTO agentRegistry (registry_id, int_1, created_at, updated_at) VALUES ('localUpdateCount', 500, '2025-01-01', '2025-01-01');
        """;
}
