using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NAudio.Wave;
using SLSKDONET.Models;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services;
using SLSKDONET.Services.EditLab;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.EditLab;
using SLSKDONET.Views;
using Xunit;

namespace SLSKDONET.Tests.ViewModels.EditLab;

/// <summary>
/// Regression tests for #787 (SW02):
/// "Separate stems" / "Extract stems" must open Edit Lab with the track loaded (not empty, and not
/// routed to a hidden Workstation deck), handle already-separated tracks and separation failures,
/// and "Open Auto-Mix" must navigate directly to FlowBuilder without publishing AddToTimelineRequestEvent.
/// </summary>
public sealed class SeparateStemsRoutingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "orbit-stem-routing-tests", Guid.NewGuid().ToString("N"));

    public SeparateStemsRoutingTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* temp dir cleanup */ }
    }

    [Fact]
    public void SeparateStems_FromTrackInspector_DoesNotSetOpeningStemRackErrorMessage()
    {
        using var bus = new EventBusService();
        var openRequests = new List<OpenStemWorkspaceRequestEvent>();
        using var sub = bus.GetEvent<OpenStemWorkspaceRequestEvent>().Subscribe(openRequests.Add);

        using var track = new PlaylistTrackViewModel(new PlaylistTrack
        {
            PlaylistId = Guid.NewGuid(),
            TrackUniqueHash = "stem-route-hash",
            Artist = "Artist",
            Title = "Track",
            Status = TrackStatus.Downloaded,
            ResolvedFilePath = @"C:\Music\track.flac",
        }, bus);

        track.SeparateStems();

        var evt = Assert.Single(openRequests);
        Assert.True(evt.OpenStemRack);
        Assert.Same(track.Model, evt.Track);
        Assert.True(string.IsNullOrEmpty(track.ErrorMessage),
            $"Expected no leftover ErrorMessage on track, got '{track.ErrorMessage}'.");
    }

    [Fact]
    public void PlayerViewModel_OpenCurrentTrackFlow_NavigatesDirectlyToFlowBuilder_WithoutPublishingAddToTimeline()
    {
        using var bus = new EventBusService();
        var timelineRequests = new List<AddToTimelineRequestEvent>();
        using var sub = bus.GetEvent<AddToTimelineRequestEvent>().Subscribe(timelineRequests.Add);

        var nav = new Mock<INavigationService>();
        var player = CreateUninitializedPlayer(nav.Object, bus);
        var track = new PlaylistTrackViewModel(new PlaylistTrack
        {
            PlaylistId = Guid.NewGuid(),
            TrackUniqueHash = "flow-route-hash",
            Artist = "Artist",
            Title = "Track",
            Status = TrackStatus.Downloaded,
            ResolvedFilePath = @"C:\Music\track.flac",
        }, bus);
        SetProperty(player, nameof(PlayerViewModel.CurrentTrack), track);

        player.OpenCurrentTrackFlowCommand.Execute(null);

        nav.Verify(n => n.NavigateTo("FlowBuilder"), Times.Once);
        Assert.Empty(timelineRequests);
    }

    [Fact]
    public void PlayerViewModel_SeparateCurrentTrackStems_PublishesOpenStemWorkspaceRequest_WithOpenStemRack()
    {
        using var bus = new EventBusService();
        var openRequests = new List<OpenStemWorkspaceRequestEvent>();
        using var sub = bus.GetEvent<OpenStemWorkspaceRequestEvent>().Subscribe(openRequests.Add);

        var nav = new Mock<INavigationService>();
        var player = CreateUninitializedPlayer(nav.Object, bus);
        var track = new PlaylistTrackViewModel(new PlaylistTrack
        {
            PlaylistId = Guid.NewGuid(),
            TrackUniqueHash = "player-stem-hash",
            Artist = "Artist",
            Title = "Track",
            Status = TrackStatus.Downloaded,
            ResolvedFilePath = WriteWav("player-stem"),
        }, bus);
        SetProperty(player, nameof(PlayerViewModel.CurrentTrack), track);

        player.SeparateCurrentTrackStemsCommand.Execute(null);

        var evt = Assert.Single(openRequests);
        Assert.True(evt.OpenStemRack);
        Assert.Same(track.Model, evt.Track);
    }

    [Fact]
    public async Task OpenAndSeparateTrackAsync_LoadsTrackInEditLab_AndCompletesSeparation()
    {
        var sources = new FakeSources(_dir);
        var notifications = new Mock<INotificationService>();
        using var editLab = CreateEditLab(sources, notifications.Object);

        await editLab.OpenAndSeparateTrackAsync("hash-sep", "Track One", "Artist One", WriteWav("hash-sep"));

        var item = Assert.Single(editLab.Sources);
        Assert.Equal("hash-sep", item.Hash);
        Assert.Equal(1, sources.SeparateCalls);
        Assert.Equal(StemAvailability.Ready, item.Stems);
        Assert.Contains("Stems ready", editLab.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAndSeparateTrackAsync_WhenTrackAlreadyHasStems_LoadsTrackWithoutReSeparating()
    {
        var sources = new FakeSources(_dir) { PreseedStems = true };
        var notifications = new Mock<INotificationService>();
        using var editLab = CreateEditLab(sources, notifications.Object);

        await editLab.OpenAndSeparateTrackAsync("hash-ready", "Ready Track", "Artist Ready", WriteWav("hash-ready"));

        var item = Assert.Single(editLab.Sources);
        Assert.Equal("hash-ready", item.Hash);
        Assert.Equal(0, sources.SeparateCalls);
        Assert.Equal(StemAvailability.Ready, item.Stems);
        Assert.Contains("already ready", editLab.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAndSeparateTrackAsync_WhenSeparationFails_ShowsErrorStatusAndNotification()
    {
        var sources = new FakeSources(_dir) { SeparationError = new InvalidOperationException("Demucs crashed") };
        var notifications = new Mock<INotificationService>();
        using var editLab = CreateEditLab(sources, notifications.Object);

        await editLab.OpenAndSeparateTrackAsync("hash-fail", "Fail Track", "Artist Fail", WriteWav("hash-fail"));

        var item = Assert.Single(editLab.Sources);
        Assert.Equal("hash-fail", item.Hash);
        Assert.Equal(1, sources.SeparateCalls);
        Assert.Equal(StemAvailability.NotSeparated, item.Stems);
        Assert.Contains("Demucs crashed", editLab.Status, StringComparison.Ordinal);
        notifications.Verify(
            n => n.Show("Stem separation failed", "Demucs crashed", NotificationType.Error, null, null),
            Times.Once);
    }

    [Fact]
    public async Task OpenAndSeparateTrackAsync_WhenSeparatorUnavailable_ShowsReasonAndWarning()
    {
        var sources = new FakeSources(_dir)
        {
            SeparatorAvailable = false,
            UnavailableReason = "Model missing",
        };
        var notifications = new Mock<INotificationService>();
        using var editLab = CreateEditLab(sources, notifications.Object);

        await editLab.OpenAndSeparateTrackAsync("hash-unavail", "Unavail Track", "Artist Unavail", WriteWav("hash-unavail"));

        var item = Assert.Single(editLab.Sources);
        Assert.Equal("hash-unavail", item.Hash);
        Assert.Equal(0, sources.SeparateCalls);
        Assert.Contains("Model missing", editLab.Status, StringComparison.Ordinal);
        notifications.Verify(
            n => n.Show("Stem separation unavailable", "Model missing", NotificationType.Warning, null, null),
            Times.Once);
    }

    private EditLabViewModel CreateEditLab(EditLabSourceService sources, INotificationService notifications) =>
        new(
            new EditProjectStore(rootDirectory: _dir),
            sources,
            new EditPreviewEngine(() => new FakeDevice()),
            new FakeGate(),
            notifications,
            ui: a => { a(); return Task.CompletedTask; });

    private string WriteWav(string name)
    {
        var path = Path.Combine(_dir, name + ".wav");
        if (File.Exists(path)) return path;
        using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        var block = new float[44100 * 2];
        w.WriteSamples(block, 0, block.Length);
        return path;
    }

    private static PlayerViewModel CreateUninitializedPlayer(INavigationService nav, IEventBus bus)
    {
        var sut = (PlayerViewModel)RuntimeHelpers.GetUninitializedObject(typeof(PlayerViewModel));
        SetField(sut, "_navigationService", nav);
        SetField(sut, "_eventBus", bus);
        SetField(sut, "_rightPanelService", new RightPanelService());
        SetField(sut, $"<{nameof(PlayerViewModel.OpenCurrentTrackFlowCommand)}>k__BackingField",
            new RelayCommand(() =>
            {
                var m = typeof(PlayerViewModel).GetMethod("OpenCurrentTrackFlow", BindingFlags.Instance | BindingFlags.NonPublic)!;
                m.Invoke(sut, null);
            }));
        SetField(sut, $"<{nameof(PlayerViewModel.SeparateCurrentTrackStemsCommand)}>k__BackingField",
            new RelayCommand(() =>
            {
                var m = typeof(PlayerViewModel).GetMethod("SeparateCurrentTrackStems", BindingFlags.Instance | BindingFlags.NonPublic)!;
                m.Invoke(sut, null);
            }));
        return sut;
    }

    private static void SetField(object instance, string name, object value)
    {
        var field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field not found: {name}");
        field.SetValue(instance, value);
    }

    private static void SetProperty(object instance, string name, object value)
    {
        var property = instance.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Property not found: {name}");
        property.SetValue(instance, value);
    }

    private sealed class FakeSources : EditLabSourceService
    {
        private readonly string _dir;
        public bool SeparatorAvailable { get; set; } = true;
        public string UnavailableReason { get; set; } = "Unavailable";
        public bool PreseedStems { get; set; }
        public Exception? SeparationError { get; set; }
        public int SeparateCalls { get; private set; }

        public FakeSources(string dir) : base(null, null, null) => _dir = dir;

        public override bool CanSeparate => SeparatorAvailable;
        public override string SeparatorUnavailableReason => UnavailableReason;

        private string Wav(string name)
        {
            var path = Path.Combine(_dir, name + ".wav");
            if (File.Exists(path)) return path;
            using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
            var block = new float[44100 * 2];
            w.WriteSamples(block, 0, block.Length);
            return path;
        }

        public override Task<EditSource> LoadSourceAsync(string trackHash, string? title = null, string? artist = null, string? knownFilePath = null, CancellationToken ct = default)
        {
            var src = new EditSource
            {
                TrackHash = trackHash,
                Title = title ?? trackHash,
                Artist = artist ?? "",
                FilePath = knownFilePath ?? Wav(trackHash),
                Bpm = 124,
                Key = "8A",
                DurationSeconds = 40,
                SampleRate = 44100,
            };

            if (PreseedStems)
            {
                foreach (var stem in new[] { EditStem.Vocals, EditStem.Drums, EditStem.Bass, EditStem.Other })
                    src.StemPaths[stem] = Wav($"{trackHash}-{stem}");
            }

            return Task.FromResult(src);
        }

        public override Task<bool> RefreshStemsAsync(EditSource source, CancellationToken ct = default) =>
            Task.FromResult(HasAllStems(source));

        public override Task<IReadOnlyDictionary<EditStem, string>> SeparateAsync(EditSource source, IProgress<float>? progress, CancellationToken ct)
        {
            SeparateCalls++;
            if (SeparationError != null) throw SeparationError;

            progress?.Report(0.5f);
            var map = new Dictionary<EditStem, string>();
            foreach (var stem in new[] { EditStem.Vocals, EditStem.Drums, EditStem.Bass, EditStem.Other })
                map[stem] = Wav($"{source.TrackHash}-{stem}");
            foreach (var (k, v) in map) source.StemPaths[k] = v;
            progress?.Report(1.0f);
            return Task.FromResult<IReadOnlyDictionary<EditStem, string>>(map);
        }

        public override string? ResolvePlayablePath(EditSource source, EditStem stem) => EditRenderPlan.DefaultAudioPath(source, stem);
    }

    private sealed class FakeGate : IEditLabPlayerGate
    {
        private readonly BehaviorSubject<bool> _playing = new(false);
        public bool IsPlaying => _playing.Value;
        public IObservable<bool> IsPlayingChanged => _playing;
        public void Pause() { }
    }

    private sealed class FakeDevice : IWavePlayer
    {
        public PlaybackState PlaybackState => PlaybackState.Stopped;
        public float Volume { get => 1f; set { } }
        public WaveFormat OutputWaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) { }
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
