using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.IO;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Downloads;
using SLSKDONET.ViewModels.Intake;
using SLSKDONET.ViewModels.Sets;
using SLSKDONET.ViewModels.Vault;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Empty pages offer real things to begin with, and a click on one does it.</summary>
[Collection("HeadlessMainWindow")]
public sealed class EmptyPagesHeadlessTests
{
    [Fact]
    public void EmptyPages_OfferDrivesPlaylistsAndMissingTracks_ThatWork() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var tag = "start-" + Guid.NewGuid().ToString("N")[..8];
        var list = Guid.NewGuid();
        var stick = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), tag)).FullName;
        File.WriteAllBytes(Path.Combine(stick, "a.mp3"), new byte[] { 1, 2, 3 });
        var drives = s.Provider.GetRequiredService<ConnectedDrives>();
        var sets = s.Provider.GetRequiredService<SetsViewModel>();
        using (var db = new AppDbContext())
        {
            db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = tag + "have", Artist = tag, Title = "have", FilePath = $"/{tag}.flac" });
            db.Projects.Add(new PlaylistJobEntity { Id = list, SourceTitle = tag, SourceType = "Manual", TotalTracks = 2, SuccessfulCount = 1, MissingCount = 1 });
            foreach (var (title, status) in new[] { ("have", TrackStatus.Downloaded), ("miss", TrackStatus.Missing) })
                db.PlaylistTracks.Add(new PlaylistTrackEntity { Id = Guid.NewGuid(), PlaylistId = list, Artist = tag, Title = title, TrackUniqueHash = tag + title, Status = status, ResolvedFilePath = "", AddedAt = DateTime.UtcNow.AddYears(5) });
            db.SaveChanges();
        }
        // The stick stands in for a drive. It lies in the user's folder here, which GetAsync leaves out only by its root.
        drives.Source = () => new[] { new ConnectedDrive(stick, "GIG STICK", 5_000_000_000, 8_000_000_000) };
        Guid? madeSet = null;
        var config = s.Provider.GetRequiredService<SLSKDONET.Configuration.AppConfig>();
        var labs = config.LabsEnabled;
        config.LabsEnabled = true; // Sets is a Labs page
        try
        {
            s.Navigation.NavigateTo("Search");
            Assert.StartsWith(tag, Offered(s, "miss").Detail);

            s.Navigation.NavigateTo("Projects");
            var downloads = s.Provider.GetRequiredService<DownloadCenterViewModel>();
            s.WaitFor(downloads.RefreshMissingPlaylistsAsync());
            s.PumpUi(10);
            Assert.True(downloads.IsMissingPlaylistsExpanded); // open by itself, with nothing else on the page
            downloads.IsMissingPlaylistsExpanded = false;
            s.WaitFor(downloads.RefreshMissingPlaylistsAsync());
            Assert.False(downloads.IsMissingPlaylistsExpanded); // folding it lasts

            s.Navigation.NavigateTo("Vault");
            var vault = s.Provider.GetRequiredService<VaultViewModel>();
            var stickOption = Offered(s, "GIG STICK");
            // The offer must not lie over the page's own switch.
            var mode = s.Window.GetVisualDescendants().OfType<RadioButton>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Selected playlists");
            Avalonia.Visual? hit = null;
            // The page slides in first; until then a click meets its frame.
            WaitUntil(s, () =>
            {
                var centre = mode.TranslatePoint(new Avalonia.Point(mode.Bounds.Width / 2, mode.Bounds.Height / 2), s.Window)!.Value;
                hit = Avalonia.Input.InputExtensions.InputHitTest(s.Window, centre) as Avalonia.Visual;
                return hit == mode || mode.IsVisualAncestorOf(hit);
            }, () => $"{hit} covers the switch");
            stickOption.Command.Execute(null);
            WaitUntil(s, () => vault.HasVault);
            Assert.StartsWith(stick, vault.VaultPathText);
            Assert.False(Directory.Exists(vault.VaultPathText)); // nothing written until Back up

            s.Navigation.NavigateTo("Intake");
            var intake = s.Provider.GetRequiredService<IntakeViewModel>();
            Offered(s, "GIG STICK").Command.Execute(null);
            WaitUntil(s, () => intake.HasSession && !intake.IsBusy);
            intake.CloseSessionCommand.Execute(null);
            WaitUntil(s, () => intake.IsStart && intake.Sources.Options.Any(o => o.Detail.Contains("last checked")));

            s.Navigation.NavigateTo("Sets");
            Offered(s, tag).Command.Execute(null);
            WaitUntil(s, () => sets.Slots.Count == 1 && !sets.IsLoadingSets);
            madeSet = sets.SelectedSet!.Id;
            Assert.Equal((tag, false), (sets.SelectedSet.Name, sets.HasNoSets));
        }
        finally
        {
            drives.Source = Array.Empty<ConnectedDrive>;
            config.LabsEnabled = labs;
            using (var db = new AppDbContext())
            {
                db.PlaylistTracks.RemoveRange(db.PlaylistTracks.Where(t => t.PlaylistId == list));
                db.Projects.RemoveRange(db.Projects.Where(p => p.Id == list));
                db.LibraryEntries.RemoveRange(db.LibraryEntries.Where(e => e.Artist == tag));
                db.IntakeSessions.RemoveRange(db.IntakeSessions.Where(i => i.SourceRoot == stick));
                db.SaveChanges();
            }
            if (madeSet is { } id)
            {
                s.WaitFor(s.Provider.GetRequiredService<SLSKDONET.Services.Sets.ISetProjectService>().DeleteSetAsync(id));
                s.WaitFor(sets.LoadAsync());
            }
            Directory.Delete(stick, recursive: true);
            s.Reset();
        }
    });

    /// <summary>The option with this title, once its button is on screen.</summary>
    private static StartOption Offered(HeadlessSession s, string title)
    {
        StartOption? found = null;
        WaitUntil(s, () =>
        {
            s.Window.UpdateLayout();
            found = s.Window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("start-option"))
                .Select(b => b.DataContext).OfType<StartOption>().FirstOrDefault(o => o.Title == title);
            return found != null;
        });
        return found!;
    }

    private static void WaitUntil(HeadlessSession s, Func<bool> done, Func<string>? problem = null)
    {
        for (int i = 0; i < 300 && !done(); i++) { s.PumpUi(2); System.Threading.Thread.Sleep(10); }
        Assert.True(done(), problem?.Invoke());
    }
}
