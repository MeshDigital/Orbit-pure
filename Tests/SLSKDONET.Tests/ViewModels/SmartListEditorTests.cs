using System;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Library;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

/// <summary>Editing a smart list changes what you change and keeps the rest.</summary>
[Collection(NonParallelCollection.Name)]
public class SmartListEditorTests
{
    [Fact]
    public void EditingASmartPlaylist_StartsFromItsRules()
    {
        var old = new SmartPlaylistCriteria
        {
            MinEnergy = 0.7, MaxEnergy = 0.9, MinValence = 0.2, MaxValence = 0.8, MinDanceability = 0.3, MaxDanceability = 0.6,
            MinBPM = 170, MaxBPM = 176, MinRating = 4, IsLiked = true, Genre = "liquid", YearRange = "1990-2000",
        };
        var vm = new CreateSmartPlaylistViewModel("Rollers", old);
        Assert.Equal("Rollers", vm.Name);

        SmartPlaylistCriteria? saved = null;
        vm.OnSave += (_, c) => saved = c;
        vm.SaveCommand.Execute(null);

        Assert.Equal(JsonSerializer.Serialize(old), JsonSerializer.Serialize(saved));
    }

    [Fact]
    public async Task EditingACrateMadeFromAGenre_KeepsTheGenre_UntilYouTypeAnother()
    {
        var service = new SmartCrateService(new Factory(), NullLogger<SmartCrateService>.Instance);
        var rules = new SmartCrateRules { OnlyInstrumental = true };
        var genre = new GenreKey(GenreBucket.DrumAndBass, null);
        rules.SetGenreKey(genre);
        var crate = await service.CreateCrateAsync("DnB", rules);

        var editor = new SmartCrateEditorViewModel(service, NullLogger<SmartCrateEditorViewModel>.Instance, crate) { MinBpm = 172 };
        Assert.Equal(genre.DisplayName, editor.SubGenre);
        var saved = JsonSerializer.Deserialize<SmartCrateRules>((await editor.SaveCommand.Execute())!.RulesJson)!;
        Assert.Equal((genre, true, 172.0), (saved.GetGenreKey(), saved.OnlyInstrumental, saved.MinBpm));

        editor.SubGenre = "Liquid funk";
        saved = JsonSerializer.Deserialize<SmartCrateRules>((await editor.SaveCommand.Execute())!.RulesJson)!;
        Assert.Null(saved.GetGenreKey());
        Assert.Equal("Liquid funk", saved.SubGenre);
        await service.DeleteCrateAsync(crate.Id);
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new();
    }
}
