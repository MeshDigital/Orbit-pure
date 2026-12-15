using System;
using System.IO;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>The listening EQ used to be flat again after every restart.</summary>
public sealed class ListeningEqPersistenceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"orbit-eq-{Guid.NewGuid():N}.ini");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public async Task ChangedEq_IsSaved_AndAppliedAfterARestart()
    {
        var manager = new ConfigManager(_path);
        CreatePlayer(manager, new AppConfig(), out _).ListeningEqLowDb = 4.5; // also switches the EQ on

        for (var i = 0; i < 100 && !File.Exists(_path); i++) await Task.Delay(100);
        var saved = new ConfigManager(_path).Load();
        Assert.Equal((true, 4.5, 0.0), (saved.ListeningEqEnabled, saved.ListeningEqLowDb, saved.ListeningEqHighDb));

        var restarted = CreatePlayer(manager, saved, out var audio);

        Assert.True(restarted.IsListeningEqActive);
        Assert.Equal(4.5, restarted.ListeningEqLowDb);
        audio.Verify(a => a.SetListeningEq(true, 4.5f, 0f, 0f), Times.Once);
    }

    private static PlayerViewModel CreatePlayer(ConfigManager manager, AppConfig config, out Mock<IAudioPlayerService> audio)
    {
        audio = new Mock<IAudioPlayerService>();
        return new PlayerViewModel(audio.Object, null!, new EventBusService(), null!,
            Mock.Of<INavigationService>(), Mock.Of<IRightPanelService>(), config: config, configManager: manager);
    }
}
