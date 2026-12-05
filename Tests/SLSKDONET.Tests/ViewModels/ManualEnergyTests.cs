using System;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Repositories;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>
/// Energy set by hand (#697 step 4): the Library's "Set energy" menu writes
/// PlaylistTrackViewModel.ManualEnergy, which saves it for every copy of the track and shows it
/// instead of the measured energy. These hand ratings are also what the new energy score is
/// tuned against, so a lost or silently unsaved value matters.
/// </summary>
public class ManualEnergyTests
{
    private static (PlaylistTrackViewModel Vm, Mock<ILibraryService> Library) BuildVm(int? initial = null, double? measured = null)
    {
        var library = new Mock<ILibraryService>();
        var track = new PlaylistTrack
        {
            TrackUniqueHash = "hash-energy",
            Title = "Test Track",
            Artist = "Test Artist",
            ManualEnergy = initial,
            Energy = measured,
        };
        return (new PlaylistTrackViewModel(track, libraryService: library.Object), library);
    }

    [Fact]
    public void Setting_ShowsItInsteadOfTheMeasuredEnergy_AndSavesIt()
    {
        var (vm, library) = BuildVm(measured: 0.83);
        Assert.Equal("8", vm.EnergyRating);
        Assert.False(vm.HasManualEnergy);

        vm.ManualEnergy = 3;

        Assert.Equal(3, vm.Model.ManualEnergy);
        Assert.Equal("3", vm.EnergyRating);
        Assert.True(vm.HasManualEnergy);
        library.Verify(s => s.UpdateManualEnergyAsync("hash-energy", 3), Times.Once);
    }

    [Fact]
    public void Clearing_GoesBackToTheMeasuredEnergy_AndSavesNull()
    {
        var (vm, library) = BuildVm(initial: 9, measured: 0.55);

        vm.ManualEnergy = null;

        Assert.Equal("5", vm.EnergyRating);
        Assert.False(vm.HasManualEnergy);
        library.Verify(s => s.UpdateManualEnergyAsync("hash-energy", null), Times.Once);
    }

    [Fact]
    public void SameValue_IsNotSavedAgain()
    {
        var (vm, library) = BuildVm(initial: 6);

        vm.ManualEnergy = 6;

        library.Verify(s => s.UpdateManualEnergyAsync(It.IsAny<string>(), It.IsAny<int?>()), Times.Never);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(11, 10)]
    public void OutOfRange_IsClampedToOneToTen(int input, int expected)
    {
        var (vm, library) = BuildVm();

        vm.ManualEnergy = input;

        Assert.Equal(expected, vm.ManualEnergy);
        library.Verify(s => s.UpdateManualEnergyAsync("hash-energy", expected), Times.Once);
    }

    [Fact]
    public void SaveFailure_RaisesAnErrorToast()
    {
        var bus = new Mock<IEventBus>();
        var library = new Mock<ILibraryService>();
        library.Setup(s => s.UpdateManualEnergyAsync("hash-energy", 7))
            .ThrowsAsync(new InvalidOperationException("database locked"));
        using var vm = new PlaylistTrackViewModel(new PlaylistTrack
        {
            TrackUniqueHash = "hash-energy",
            Title = "Test Track",
            Artist = "Test Artist",
        }, bus.Object, library.Object);

        vm.ManualEnergy = 7;

        bus.Verify(b => b.Publish(It.Is<ToastRequestedEvent>(e =>
            e.Type == SLSKDONET.Views.NotificationType.Error &&
            e.Title.Contains("energy"))), Times.Once);
    }

    [Fact]
    public void LoadingATrack_KeepsItsHandSetEnergy()
    {
        // EntityToPlaylistTrack used to drop ManualEnergy, so a value never showed, and the next
        // whole-row save (PlaylistTrackToEntity maps it) wrote the missing value back as null.
        var sut = (LibraryService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LibraryService));
        var entity = new PlaylistTrackEntity
        {
            Id = Guid.NewGuid(),
            PlaylistId = Guid.NewGuid(),
            Artist = "Artist",
            Title = "Title",
            TrackUniqueHash = "hash",
            ManualEnergy = 4,
        };

        var method = typeof(LibraryService).GetMethod("EntityToPlaylistTrack", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var model = (PlaylistTrack)method.Invoke(sut, new object[] { entity })!;

        Assert.Equal(4, model.ManualEnergy);
    }
}

/// <summary>The save itself, against the isolated test database (synthetic hashes, no user data).</summary>
public class TrackRepositoryManualEnergyTests
{
    private readonly TrackRepository _sut = new(NullLogger<TrackRepository>.Instance);

    [Fact]
    public async Task Update_WritesTheLibraryEntry_AndNullClearsIt()
    {
        var hash = Guid.NewGuid().ToString("N");
        await using (var db = new AppDbContext())
        {
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = hash, Artist = "Test", Title = "Test" });
            await db.SaveChangesAsync();
        }

        try
        {
            await _sut.UpdateManualEnergyAsync(hash, 2);
            await using (var verify = new AppDbContext())
                Assert.Equal(2, (await verify.LibraryEntries.FindAsync(hash))!.ManualEnergy);

            await _sut.UpdateManualEnergyAsync(hash, null);
            await using (var verify = new AppDbContext())
                Assert.Null((await verify.LibraryEntries.FindAsync(hash))!.ManualEnergy);
        }
        finally
        {
            await using var cleanup = new AppDbContext();
            var entry = await cleanup.LibraryEntries.FindAsync(hash);
            if (entry != null)
            {
                cleanup.LibraryEntries.Remove(entry);
                await cleanup.SaveChangesAsync();
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public async Task Update_RefusesValuesOutsideOneToTen(int energy)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.UpdateManualEnergyAsync(Guid.NewGuid().ToString("N"), energy));
    }
}
