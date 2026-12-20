using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// A damaged file that is downloaded again keeps its library row (CorruptFileRemediationService marks
/// it not on disk). When the new copy lands, the download's upsert must update that same row: the new
/// path, back to "on disk", and everything the user set by hand untouched.
/// </summary>
public class LibraryServiceReplacedFileUpsertTests
{
    [Fact]
    public async Task New_copy_of_a_replaced_file_fills_the_kept_row_and_keeps_what_the_user_set()
    {
        var hash = "replaced-" + Guid.NewGuid().ToString("N");
        await using (var db = new AppDbContext())
        {
            db.LibraryEntries.Add(new LibraryEntryEntity
            {
                UniqueHash = hash, Artist = "Bicep", Title = "Glue", FilePath = @"C:\music\old.mp3",
                Rating = 5, IsLiked = true, ColorTag = "#FF0000", PlayCount = 12, ManualEnergy = 8,
                Comments = "peak time", Label = "Ninja Tune",
                AvailabilityState = TrackAvailabilityState.Ghost, AnalysisStatus = AnalysisStatus.None,
            });
            await db.SaveChangesAsync();
        }

        try
        {
            await CreateLibraryService().SaveOrUpdateLibraryEntryAsync(new LibraryEntry
            {
                UniqueHash = hash, Artist = "Bicep", Title = "Glue", FilePath = @"C:\music\new.flac", Format = "flac",
            });

            await using var check = new AppDbContext();
            var row = await check.LibraryEntries.AsNoTracking().SingleAsync(e => e.UniqueHash == hash);
            Assert.Equal(@"C:\music\new.flac", row.FilePath);
            Assert.Equal(TrackAvailabilityState.LocalUnanalyzed, row.AvailabilityState);
            Assert.Equal((5, true, "#FF0000", 12, (int?)8), (row.Rating, row.IsLiked, row.ColorTag, row.PlayCount, row.ManualEnergy));
            // The download has no comment or label of its own: that must not wipe the ones already there.
            Assert.Equal(("peak time", "Ninja Tune"), (row.Comments, row.Label));
        }
        finally
        {
            await using var cleanup = new AppDbContext();
            await cleanup.LibraryEntries.Where(e => e.UniqueHash == hash).ExecuteDeleteAsync();
        }
    }

    private static LibraryService CreateLibraryService() => new(
        NullLogger<LibraryService>.Instance,
        new DatabaseService(
            NullLogger<DatabaseService>.Instance,
            new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance),
            new TrackRepository(NullLogger<TrackRepository>.Instance),
            new Mock<IFileWriteService>().Object),
        new AppConfig(),
        new EventBusService(),
        new LibraryCacheService());
}
