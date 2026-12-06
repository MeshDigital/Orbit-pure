using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Intake;
using SLSKDONET.Services.Vault;
using SLSKDONET.ViewModels.Intake;
using SLSKDONET.ViewModels.Vault;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;

// Everything happens under a temp folder: never the user's library, config or Vault.
var output = Path.GetFullPath(args.Length > 0 ? args[0] : "ui-snapshots");
Directory.CreateDirectory(output);
var temp = Path.Combine(Path.GetTempPath(), $"orbit-ui-snapshot-{Guid.NewGuid():N}");
Directory.CreateDirectory(temp);
Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(temp, "library.db"));

AppBuilder.Configure<SLSKDONET.App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .UseReactiveUI() // as the app does: ReactiveUI's main-thread scheduler is Avalonia's UI thread
    .SetupWithoutStarting();

int width = 1440, height = 900;
if (Environment.GetEnvironmentVariable("SNAP_WIDTH") is { } w) width = int.Parse(w);

try
{
    var only = Environment.GetEnvironmentVariable("SNAP_ONLY");
    if (only is null or "intake") Intake(output, temp, width, height);
    if (only is null or "vault") Vault(output, temp, width, height);
    if (only is null or "components") Components(output, temp, width, height);
    // Opt-in: builds ORBIT's real services on a throwaway profile (slow).
    if (only == "workstation") WorkstationSnapshots.Run(output, temp, width, height, Save, Pump);
    if (only == "transitions") TransitionsSnapshots.Run(output, temp, width, height, Save, Pump);
    if (only == "vocals") VocalsSnapshots.Run(temp);
    if (only == "lyrics") LyricsSnapshots.Run(output, temp, width, height, Save, Pump);
    if (only is null or "cueforge")
    {
        CueForgeSnapshots.Render(output, width, height, (c, t, p, w, h, a, p2) => Snap(c, t, p, w, h, a, p2));
        CueForgeSnapshots.Render(output, 1920, 1080, (c, t, p, w, h, a, p2) => Snap(c, t, p, w, h, a, p2));
    }
    Console.WriteLine($"Snapshots written to {output}");
}
finally
{
    SqliteConnection.ClearAllPools();
    try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
}

static void Intake(string output, string temp, int width, int height)
{
    // Start state.
    var (vm, options) = IntakeVm();
    Snap(new IntakePage(vm), vm.LoadAsync(), Path.Combine(output, "intake-1-start.png"), width, height);

    // Review state with a realistic mix of lanes.
    (vm, options) = IntakeVm();
    SeedReview(options);
    Snap(new IntakePage(vm), vm.LoadAsync(), Path.Combine(output, "intake-2-review.png"), width, height);

    // Same, filtered to Suspicious.
    (vm, options) = IntakeVm();
    SeedReview(options);
    var page = new IntakePage(vm);
    Snap(page, vm.LoadAsync(), null, width, height, after: () =>
    {
        vm.LaneFilters.Single(f => f.Lane == IntakeLane.Suspicious).SelectCommand!.Execute(null);
    }, path2: Path.Combine(output, "intake-3-suspicious.png"));

    // A check that was paused.
    (vm, options) = IntakeVm();
    using (var db = new AppDbContext(options))
    {
        var s = new IntakeSessionEntity { SourceRoot = @"E:\", Label = "SAMSUNG T7 (E:)", Status = IntakeSessionStatus.Scanning };
        db.IntakeSessions.Add(s);
        for (int i = 0; i < 40; i++)
            db.IntakeItems.Add(new IntakeItemEntity { SessionId = s.Id, SourcePath = $@"E:\Music\{i}.flac", RelativePath = $"Music/{i}.flac", Extension = ".flac", Status = i < 15 ? IntakeItemStatus.Scanned : IntakeItemStatus.Pending, Lane = i < 15 ? IntakeLane.Good : IntakeLane.Pending });
        db.SaveChanges();
    }
    Snap(new IntakePage(vm), vm.LoadAsync(), Path.Combine(output, "intake-4-paused.png"), width, height);

    // Choosing the folders to check (#691): the real start flow on a generated folder tree.
    var drive = Path.Combine(temp, "DJ SSD");
    foreach (var (dir, n) in new[] { ("", 3), ("House", 24), ("House/Deep", 41), ("House/Tech", 18), ("Drum & Bass/Liquid", 63), ("Drum & Bass/Neuro", 37), ("Samples/Vocals", 12), ("A folder with a very long name that doesn't fit in the space there is for it on a normal sized window, so it has to be cut off", 5) })
    {
        Directory.CreateDirectory(Path.Combine(drive, dir));
        for (int i = 0; i < n; i++) File.WriteAllBytes(Path.Combine(drive, dir, $"{i:00}.mp3"), new byte[20_000 + i * 900]);
    }
    var dialogs = new Moq.Mock<IDialogService>();
    dialogs.Setup(d => d.OpenFolderDialogAsync(Moq.It.IsAny<string>())).Returns(Task.FromResult<string?>(drive));
    (vm, _) = IntakeVm(dialogs: dialogs.Object);
    Snap(new IntakePage(vm), vm.LoadAsync(), null, width, height, after: () =>
    {
        vm.ChooseSourceCommand.Execute(null);
        for (int i = 0; i < 20 && vm.FolderChoice == null; i++) Pump();
        vm.FolderChoice!.Rows.Single(r => r.Name == "Samples").IsChecked = false;
        vm.FolderChoice.Rows.Single(r => r.Name == "House").ToggleCommand.Execute(null);
        vm.FolderChoice.Rows.Single(r => r.Name == "Deep").IsChecked = false;
    }, path2: Path.Combine(output, "intake-6-folders.png"));

    // Comparing a better copy with the library's (#653).
    (vm, options) = IntakeVm(new FixedCompare());
    SeedReview(options);
    page = new IntakePage(vm);
    Snap(page, vm.LoadAsync(), null, width, height, after: () =>
    {
        vm.Rows.First(r => r.CanCompare).CompareCommand!.Execute(null);
        Thread.Sleep(300);
    }, path2: Path.Combine(output, "intake-5-compare.png"));
}

static (IntakeViewModel, DbContextOptions<AppDbContext>) IntakeVm(IIntakeCompareService? compare = null, IDialogService? dialogs = null)
{
    var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"snap-{Guid.NewGuid():N}").Options;
    var factory = new Factory(options);
    var scan = new IntakeScanService(factory, new NoInspector(), NullLogger<IntakeScanService>.Instance);
    var apply = new IntakeApplyService(factory, new NoWriter(), NullLogger<IntakeApplyService>.Instance);
    var vm = new IntakeViewModel(scan, apply, factory, dialogs ?? Null<IDialogService>(), NullLogger<IntakeViewModel>.Instance, compare: compare);
    return (vm, options);
}

static void SeedReview(DbContextOptions<AppDbContext> options)
{
    using var db = new AppDbContext(options);
    var s = new IntakeSessionEntity { SourceRoot = @"E:\", Label = "SAMSUNG T7 (E:)", Status = IntakeSessionStatus.Ready, JunkCount = 312 };
    db.IntakeSessions.Add(s);
    var archive = Path.Combine(Path.GetTempPath(), "orbit-ui-snapshot-archive", "DJ Archive");
    Directory.CreateDirectory(archive);
    db.LibraryFolders.Add(new LibraryFolderEntity { FolderPath = archive });
    var rows = new (string Rel, string? Artist, string? Title, string Ext, int Kbps, int Sec, IntakeVerdict V, IntakeMatchKind M)[]
    {
        ("DnB/Netsky - Rio.flac", "Netsky", "Rio", ".flac", 912, 271, IntakeClassifier.Classify(F(".flac", 912, 271), null), IntakeMatchKind.None),
        ("DnB/Sub Focus - Solar System (Extended Mix).flac", "Sub Focus", "Solar System (Extended Mix)", ".flac", 1004, 364, IntakeClassifier.Classify(F(".flac", 1004, 364), new IntakeLibraryMatch("x", "D:\\m.mp3", "mp3", 192, IntakeMatchKind.Metadata)), IntakeMatchKind.Metadata),
        ("House/Fisher - Losing It.mp3", "Fisher", "Losing It", ".mp3", 320, 391, IntakeClassifier.Classify(F(".mp3", 320, 391), new IntakeLibraryMatch("y", "D:\\l.flac", "flac", 900, IntakeMatchKind.Metadata)), IntakeMatchKind.Metadata),
        ("House/Fisher - Losing It (copy).mp3", "Fisher", "Losing It", ".mp3", 320, 391, new IntakeVerdict(IntakeLane.Duplicate, IntakeAction.Skip, "Another copy on this drive is used instead: House/Fisher - Losing It.mp3"), IntakeMatchKind.None),
        ("Techno/Amelie Lens - Hypnotized.flac", "Amelie Lens", "Hypnotized", ".flac", 870, 402, IntakeClassifier.Classify(F(".flac", 870, 402, AudioAuthenticityVerdict.TranscodedMediumBitrate, 16000), null), IntakeMatchKind.None),
        ("Old rips/track03.mp3", null, null, ".mp3", 128, 233, IntakeClassifier.Classify(new IntakeFacts(".mp3", true, null, null, 233, 128, 0, null, 0, null), null), IntakeMatchKind.None),
        ("Old rips/Basement Jaxx - Where's Your Head At.mp3", "Basement Jaxx", "Where's Your Head At", ".mp3", 192, 286, IntakeClassifier.Classify(F(".mp3", 192, 286, null), null), IntakeMatchKind.None),
        ("Promos/Preview - Unknown ID.mp3", "Unknown", "ID", ".mp3", 320, 30, IntakeClassifier.Classify(F(".mp3", 320, 30), null), IntakeMatchKind.None),
        ("Broken/Pendulum - Watercolour.flac", "Pendulum", "Watercolour", ".flac", 980, 305, IntakeClassifier.Classify(F(".flac", 980, 305, decodeErrors: 37), null), IntakeMatchKind.None),
        ("DnB/Wilkinson - Afterglow.wav", "Wilkinson", "Afterglow", ".wav", 1411, 248, IntakeClassifier.Classify(F(".wav", 1411, 248), null), IntakeMatchKind.None),
        ("DnB/Chase & Status - Blind Faith.aiff", "Chase & Status", "Blind Faith", ".aiff", 1411, 298, IntakeClassifier.Classify(F(".aiff", 1411, 298), null), IntakeMatchKind.None),
        ("Edits/Camo & Krooked - Ember (VIP).flac", "Camo & Krooked", "Ember (VIP)", ".flac", 905, 296, IntakeClassifier.Classify(F(".flac", 905, 296), null), IntakeMatchKind.None),
    };
    foreach (var r in rows)
        db.IntakeItems.Add(new IntakeItemEntity
        {
            SessionId = s.Id, SourcePath = @"E:\" + r.Rel.Replace('/', '\\'), RelativePath = r.Rel, Extension = r.Ext,
            Artist = r.Artist, Title = r.Title, BitrateKbps = r.Kbps, DurationSeconds = r.Sec, Status = IntakeItemStatus.Scanned,
            Lane = r.V.Lane, Action = r.V.Action, Reason = r.V.Reason, MatchKind = r.M, MatchedTrackHash = r.M == IntakeMatchKind.None ? null : "lib",
        });
    db.IntakeItems.Add(new IntakeItemEntity
    {
        SessionId = s.Id, SourcePath = @"E:\Locked\x.flac", RelativePath = "Locked/x.flac", Extension = ".flac",
        Status = IntakeItemStatus.Failed, Lane = IntakeLane.Pending, Error = "Access to the path is denied.",
    });
    db.SaveChanges();
}

static IntakeFacts F(string ext, int kbps, int sec, AudioAuthenticityVerdict? spectral = AudioAuthenticityVerdict.GenuineLossless, double? cutoff = 22000, int decodeErrors = 0) =>
    new(ext, true, "A", "T", sec, kbps, decodeErrors, spectral, 0.9, cutoff);

static void Vault(string output, string temp, int width, int height)
{
    var dbPath = Path.Combine(temp, "library.db");
    var music = Path.Combine(temp, "Music");
    Directory.CreateDirectory(music);
    using (var c = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
    {
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE LibraryEntries (UniqueHash TEXT); CREATE TABLE Projects (Id TEXT); CREATE TABLE CuePoints (Id TEXT);"
            + string.Concat(Enumerable.Range(0, 120).Select(i => $"INSERT INTO LibraryEntries VALUES ('t{i}');"))
            + string.Concat(Enumerable.Range(0, 900).Select(i => $"INSERT INTO CuePoints VALUES ('c{i}');"))
            + "INSERT INTO Projects VALUES ('p1'),('p2'),('p3');";
        cmd.ExecuteNonQuery();
    }
    var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"snap-vault-{Guid.NewGuid():N}").Options;
    using (var db = new AppDbContext(options))
    {
        db.LibraryFolders.Add(new LibraryFolderEntity { FolderPath = music });
        for (int i = 0; i < 6; i++)
        {
            var p = Path.Combine(music, "Artist", $"Track {i}.flac");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, new byte[4096 + i]);
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = $"h{i}", FilePath = p, AvailabilityState = TrackAvailabilityState.Ready });
        }
        db.SaveChanges();
    }
    var factory = new Factory(options);

    // No Vault yet.
    var local = new VaultLocalState(NullLogger<VaultLocalState>.Instance);
    var vault = new VaultService(factory, local, NullLogger<VaultService>.Instance);
    var vm = new VaultViewModel(vault, local, Null<IDialogService>(), NullLogger<VaultViewModel>.Instance);
    Snap(new VaultPage(vm), vm.LoadAsync(), Path.Combine(output, "vault-1-start.png"), width, height);

    // After a backup.
    var vaultRoot = VaultService.ResolveVaultRoot(Path.Combine(temp, "BackupDrive"));
    vault.BackupAsync(vaultRoot).GetAwaiter().GetResult();
    vault.BackupAsync(vaultRoot).GetAwaiter().GetResult(); // a second run: the first snapshot moves into the history
    File.Delete(Path.Combine(music, "Artist", "Track 2.flac"));
    vm = new VaultViewModel(vault, local, Null<IDialogService>(), NullLogger<VaultViewModel>.Instance);
    Snap(new VaultPage(vm), vm.LoadAsync(), Path.Combine(output, "vault-2-ready.png"), width, height);

    // Restore preview open.
    vm = new VaultViewModel(vault, local, Null<IDialogService>(), NullLogger<VaultViewModel>.Instance);
    var page = new VaultPage(vm);
    Snap(page, vm.LoadAsync(), null, width, height, after: () => Wait(vm.PlanRestoreCommand.ExecuteAsync(null)),
        path2: Path.Combine(output, "vault-3-restore-preview.png"));

    // The same Vault opened on another computer: its music folder has no place here yet.
    var otherComputer = new VaultLocalState(Path.Combine(temp, "other-computer", "vault-device.json"), NullLogger<VaultLocalState>.Instance);
    otherComputer.RememberVault(vaultRoot);
    var otherVault = new VaultService(factory, otherComputer, NullLogger<VaultService>.Instance);
    vm = new VaultViewModel(otherVault, otherComputer, Null<IDialogService>(), NullLogger<VaultViewModel>.Instance);
    page = new VaultPage(vm);
    Snap(page, vm.LoadAsync(), null, width, height, after: () => Wait(vm.PlanRestoreCommand.ExecuteAsync(null)),
        path2: Path.Combine(output, "vault-4-other-computer.png"));

    // Selected playlists (#727): a USB stick chosen, two playlists ticked, one song not downloaded yet.
    var usb = Directory.CreateDirectory(Path.Combine(temp, "USB")).FullName;
    PlaylistTrack T(int i, bool downloaded = true) => new()
    {
        Id = Guid.NewGuid(), TrackUniqueHash = $"h{i}", Artist = "Artist", Title = $"Track {i}", SortOrder = i,
        ResolvedFilePath = downloaded ? Path.Combine(music, "Artist", $"Track {i}.flac") : string.Empty,
        Status = downloaded ? TrackStatus.Downloaded : TrackStatus.Missing,
    };
    var lists = new[]
    {
        (Job: new PlaylistJob { SourceTitle = "Friday warm-up", TotalTracks = 3 }, Tracks: new List<PlaylistTrack> { T(0), T(1), T(9, downloaded: false) }),
        (Job: new PlaylistJob { SourceTitle = "Peak time", TotalTracks = 2 }, Tracks: new List<PlaylistTrack> { T(3), T(4) }),
        (Job: new PlaylistJob { SourceTitle = "Sunday chill", TotalTracks = 1 }, Tracks: new List<PlaylistTrack> { T(5) }),
    };
    var library = FuncProxy.Create<ILibraryService>(new()
    {
        ["LoadAllPlaylistJobsAsync"] = _ => Task.FromResult(lists.Select(l => l.Job).ToList()),
        ["LoadPlaylistTracksAsync"] = a => Task.FromResult(lists.First(l => l.Job.Id == (Guid)a![0]!).Tracks),
    });
    var dialogs = FuncProxy.Create<IDialogService>(new() { ["OpenFolderDialogAsync"] = _ => Task.FromResult<string?>(usb) });
    var copy = new DriveCopyService(library, NullLogger<DriveCopyService>.Instance);
    vm = new VaultViewModel(vault, local, dialogs, NullLogger<VaultViewModel>.Instance, null, copy);
    page = new VaultPage(vm);
    Snap(page, vm.LoadAsync(), null, width, height, after: () =>
    {
        vm.IsPlaylists = true;
        Wait(vm.DriveCopy!.LoadAsync());
        Wait(vm.DriveCopy.ChooseDriveCommand.ExecuteAsync(null));
        vm.DriveCopy.Rows[0].IsChecked = true;
        vm.DriveCopy.Rows[1].IsChecked = true;
        Pump();
        Thread.Sleep(300);
        Pump();
    }, path2: Path.Combine(output, "vault-5-selected-playlists.png"));

    // Gig edits (#632 phase 2): the laptop restored from this Vault and edited at a gig...
    var gigDir = Path.Combine(temp, "gig");
    Directory.CreateDirectory(gigDir);
    var seeded = Path.Combine(gigDir, "seed.db");
    var sqlite = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={seeded};Pooling=False").Options;
    using (var db = new AppDbContext(sqlite))
    {
        db.Database.EnsureCreated();
        var playlist = Guid.NewGuid();
        db.Projects.Add(new PlaylistJobEntity { Id = playlist, SourceTitle = "Saturday warm-up", SourceType = "User", DestinationFolder = string.Empty });
        var tracks = new[] { ("Bicep", "Glue"), ("Overmono", "So U Kno"), ("Fred again..", "Delilah"), ("Floating Points", "LesAlpx") };
        for (int i = 0; i < tracks.Length; i++)
        {
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = $"g{i}", Artist = tracks[i].Item1, Title = tracks[i].Item2, FilePath = $@"C:\Music\{i}.flac", Format = "flac" });
            db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = $"g{i}", Bpm = 130f, BeatGridJson = "[0.5,0.96]", DownbeatOffsetSeconds = 0.5, GridSource = "Analysis" });
            db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = playlist, TrackUniqueHash = $"g{i}", Artist = "", Title = "", Album = "", SortOrder = i });
        }
        db.SaveChanges();
    }
    SqliteConnection.ClearAllPools();
    string GigCopy(string name)
    {
        var dir = Path.Combine(gigDir, name);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "library.db");
        File.Copy(seeded, path, overwrite: true);
        return path;
    }
    void GigSql(string db, string sql)
    {
        using var c = new SqliteConnection($"Data Source={db};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    var laptopDb = GigCopy("laptop");
    VaultGigEditService.KeepBase(laptopDb, laptopDb, Path.Combine(vaultRoot, VaultService.SnapshotFile));
    GigSql(laptopDb, "UPDATE LibraryEntries SET Rating = 5, ManualEnergy = 8 WHERE UniqueHash = 'g0'; UPDATE LibraryEntries SET Rating = 2 WHERE UniqueHash = 'g1';"
        + "UPDATE audio_features SET Bpm = 65, GridSource = 'User', GridVerified = 1 WHERE TrackUniqueHash = 'g2';"
        + "UPDATE PlaylistTracks SET SortOrder = 9 WHERE TrackUniqueHash = 'g0';");
    var laptopState = new VaultLocalState(Path.Combine(gigDir, "laptop", "vault-device.json"), NullLogger<VaultLocalState>.Instance);
    laptopState.RememberVault(vaultRoot);
    var laptopGig = new VaultGigEditService(laptopState, new NoApplier(), NullLogger<VaultGigEditService>.Instance, () => laptopDb);
    vm = new VaultViewModel(new VaultService(factory, laptopState, NullLogger<VaultService>.Instance), laptopState, Null<IDialogService>(),
        NullLogger<VaultViewModel>.Instance, null, () => laptopDb, driveCopy: null, gigEdits: laptopGig);
    Snap(new VaultPage(vm), vm.LoadAsync(), Path.Combine(output, "vault-5-laptop-edits.png"), width, height);
    laptopGig.SendAsync(vaultRoot).GetAwaiter().GetResult();

    // ...and the main computer, which rated one of the same tracks meanwhile, reviews them.
    var mainDb = GigCopy("main");
    GigSql(mainDb, "UPDATE LibraryEntries SET Rating = 4 WHERE UniqueHash = 'g1';");
    var mainGig = new VaultGigEditService(local, new NoApplier(), NullLogger<VaultGigEditService>.Instance, () => mainDb);
    vm = new VaultViewModel(vault, local, Null<IDialogService>(), NullLogger<VaultViewModel>.Instance, null, () => mainDb, driveCopy: null, gigEdits: mainGig);
    page = new VaultPage(vm);
    Snap(page, vm.LoadAsync(), null, width, height, after: () => Wait(vm.GigEdits!.ReviewCommand.ExecuteAsync(null)),
        path2: Path.Combine(output, "vault-6-review-edits.png"));
}


/// <summary>Settings → Components with this PC's real catalog (sandbox profile), then a download that fails.</summary>
static void Components(string output, string temp, int width, int height)
{
    Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", Path.Combine(temp, "profile-components"));
    var catalog = SLSKDONET.Services.Components.ComponentCatalog.Build(new SLSKDONET.Services.Platform.DefaultToolLocator(), ffmpeg: null);
    var manager = new SLSKDONET.Services.Components.ComponentManager(catalog, handler: new NotFoundHandler());
    var vm = new SLSKDONET.ViewModels.Components.ComponentsViewModel(manager, postToUi: a => a());
    var view = new ScrollViewer { Padding = new Thickness(24), Content = new SLSKDONET.Views.Avalonia.Controls.ComponentsList { DataContext = vm } };
    Snap(view, Task.CompletedTask, Path.Combine(output, "components-1-list.png"), width, height,
        after: () => Wait(vm.Rows.First(r => r.Id == "fpcalc").InstallAsync()),
        path2: Path.Combine(output, "components-2-failed-download.png"));

    // A real download through the same code (Chromaprint, 2 MB, from GitHub) into the sandbox profile.
    var realManager = new SLSKDONET.Services.Components.ComponentManager(SLSKDONET.Services.Components.ComponentCatalog.Build(new SLSKDONET.Services.Platform.DefaultToolLocator(), ffmpeg: null));
    var realVm = new SLSKDONET.ViewModels.Components.ComponentsViewModel(realManager, postToUi: a => a());
    var fpcalc = realVm.Rows.First(r => r.Id == "fpcalc");
    Wait(fpcalc.InstallAsync());
    Console.WriteLine($"fpcalc: {fpcalc.StatusText}; message: {fpcalc.Message ?? "-"}; file: {new SLSKDONET.Services.Platform.DefaultToolLocator().Locate(SLSKDONET.Services.Platform.ExternalTool.Fpcalc)}");
    Snap(new ScrollViewer { Padding = new Thickness(24), Content = new SLSKDONET.Views.Avalonia.Controls.ComponentsList { DataContext = realVm } },
        Task.CompletedTask, Path.Combine(output, "components-3-installed.png"), width, height);

    // Real downloads of the re-downloadable included models (ORBIT's release) and of FFmpeg for Linux
    // (martin-riedl.de): download, checksum and unpacking checked here; the Linux binary isn't run.
    var genre = realManager.Find("genre-models")!;
    var genreResult = realManager.InstallAsync(genre).GetAwaiter().GetResult();
    Console.WriteLine($"genre-models: {genreResult.Success} {genreResult.Message} files: {Directory.GetFiles(SLSKDONET.Services.Components.ComponentCatalog.ModelsDirectory).Length}");
    var linuxCatalog = SLSKDONET.Services.Components.ComponentCatalog.Build(new SLSKDONET.Services.Platform.DefaultToolLocator(rid: "linux-x64", isWindows: false, isMacOS: false), ffmpeg: null);
    var linuxFfmpeg = linuxCatalog.Single(c => c.Id == "ffmpeg");
    var ffResult = new SLSKDONET.Services.Components.ComponentManager(linuxCatalog).InstallAsync(linuxFfmpeg).GetAwaiter().GetResult();
    var ffPath = Path.Combine(linuxFfmpeg.InstallDirectory!, "ffmpeg");
    Console.WriteLine($"ffmpeg linux-x64: {ffResult.Success} {ffResult.Message} size: {(File.Exists(ffPath) ? new FileInfo(ffPath).Length : -1)}");
}

static void Snap(Control content, Task load, string? path, int width, int height, Action? after = null, string? path2 = null)
{
    var window = new Window { Width = width, Height = height, Content = content };
    window.Show();
    Wait(load);
    Pump();
    if (path != null) Save(window, path);
    if (after != null)
    {
        after();
        Pump();
        if (path2 != null) Save(window, path2);
    }
    window.Close();
}

static void Save(Window window, string path)
{
    var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame rendered.");
    frame.Save(path);
    Console.WriteLine(path);
}

static void Pump()
{
    for (int i = 0; i < 20; i++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Thread.Sleep(15);
    }
}

static void Wait(Task t)
{
    var until = DateTime.UtcNow.AddSeconds(20);
    while (!t.IsCompleted && DateTime.UtcNow < until)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(10);
    }
    t.GetAwaiter().GetResult();
}

static T Null<T>() where T : class => DispatchProxy.Create<T, NullProxy>();

public class NullProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var rt = method?.ReturnType;
        if (rt == null || rt == typeof(void)) return null;
        if (rt == typeof(Task)) return Task.CompletedTask;
        if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = rt.GetGenericArguments()[0];
            var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, new[] { value });
        }
        return rt.IsValueType ? Activator.CreateInstance(rt) : null;
    }
}

/// <summary>An interface whose named methods run the given functions; everything else answers like <see cref="NullProxy"/>.</summary>
public class FuncProxy : NullProxy
{
    private Dictionary<string, Func<object?[]?, object?>> _calls = new();

    public static T Create<T>(Dictionary<string, Func<object?[]?, object?>> calls) where T : class
    {
        var proxy = DispatchProxy.Create<T, FuncProxy>();
        ((FuncProxy)(object)proxy)._calls = calls;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method != null && _calls.TryGetValue(method.Name, out var call) ? call(args) : base.Invoke(method, args);
}

sealed class Factory : IDbContextFactory<AppDbContext>
{
    private readonly DbContextOptions<AppDbContext> _options;
    public Factory(DbContextOptions<AppDbContext> options) => _options = options;
    public AppDbContext CreateDbContext() => new(_options);
}

sealed class NoInspector : IIntakeFileInspector
{
    public Task<IntakeInspection> InspectAsync(string path, bool deep, CancellationToken ct) => throw new NotSupportedException();
}

sealed class NoWriter : IIntakeLibraryWriter
{
    public string LibraryRoot => Path.GetTempPath();
    public string TargetPathFor(IntakeItemEntity item) => throw new NotSupportedException();
    public Task<int> ImportFilesAsync(IReadOnlyList<string> paths, CancellationToken ct) => throw new NotSupportedException();
    public Task<string> ReplaceAsync(IntakeItemEntity item, string newFile, CancellationToken ct) => throw new NotSupportedException();
    public Task<int> QueueUpgradesAsync(string title, IReadOnlyList<IntakeItemEntity> items, CancellationToken ct) => throw new NotSupportedException();
    public Task<int> SyncFolderPlaylistsAsync(string group, IReadOnlyList<IntakeFolderPlaylist> playlists, CancellationToken ct) => throw new NotSupportedException();
}

sealed class FixedCompare : IIntakeCompareService
{
    public Task<IntakeComparison?> CompareAsync(string itemId, CancellationToken ct = default) =>
        Task.FromResult<IntakeComparison?>(new IntakeComparison(
            new IntakeCompareSide(@"D:\Music\DnB\Sub Focus - Solar System.mp3", true, "mp3", 192, 44100, 0, 8_700_000, 364, 16000, "TranscodedMediumBitrate"),
            new IntakeCompareSide(@"E:\DnB\Sub Focus - Solar System (Extended Mix).flac", true, "flac", 1004, 44100, 16, 45_600_000, 364, 21800, "GenuineLossless"),
            new[] { "DnB Peak", "Liquid Warmup", "Fabric set 2026" }, 9, 0.026));
}


/// <summary>Every request 404s: shows how a failed download reads (nothing is fetched).</summary>
sealed class NotFoundHandler : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
}

sealed class NoApplier : IGigEditApplier
{
    public Task<string?> ApplyAsync(GigEdit edit, CancellationToken ct) => Task.FromResult<string?>(null);
}
