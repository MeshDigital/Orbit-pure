using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Library;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Lines between playlists in the Library sidebar, on the real database.</summary>
[Collection("HeadlessMainWindow")]
public sealed class PlaylistDividersHeadlessTests
{
    [Fact]
    public void ADivider_IsStored_Shown_Moved_AndNeverAPlaylist() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        var store = s.Provider.GetRequiredService<ILibraryService>();
        var tag = "div-" + Guid.NewGuid().ToString("N")[..8];
        PlaylistFolder folder = null!;
        var made = new List<Guid>();
        PlaylistJob? line = null;
        try
        {
            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);
            Do(async () =>
            {
                folder = await store.CreatePlaylistFolderAsync(tag, null);
                foreach (var name in new[] { "one", "two" })
                {
                    var job = await store.CreateEmptyPlaylistAsync($"{tag} {name}");
                    made.Add(job.Id);
                    await store.MovePlaylistToFolderAsync(job.Id, folder.Id);
                }
                line = new PlaylistJob { Id = Guid.NewGuid(), SourceTitle = tag + " House", SourceType = PlaylistJob.DividerSourceType, FolderId = folder.Id, ManualSortOrder = int.MaxValue };
                await store.SavePlaylistDividerAsync(line);
                await library.LoadProjectsAsync();
            });

            // On screen between the playlists, and no playlist anywhere else.
            Do(() => library.Projects.ReorderPlaylistAsync(made[1], made[0], insertAfter: true));
            Do(() => library.Projects.ReorderPlaylistAsync(line!.Id, made[0], insertAfter: true));
            Assert.Equal(new[] { $"{tag} one", $"{tag} House", $"{tag} two" }, InFolder());
            Do(() => library.LoadProjectsAsync()); // as after a restart
            Assert.Equal(new[] { $"{tag} one", $"{tag} House", $"{tag} two" }, InFolder());
            Assert.DoesNotContain(library.Projects.AllProjects, p => p.Id == line!.Id);
            Do(async () =>
            {
                Assert.DoesNotContain(await store.LoadAllPlaylistJobsAsync(), p => p.Id == line!.Id);
                Assert.DoesNotContain(await store.GetHistoricalJobsAsync(), p => p.Id == line!.Id);
                // Home reads the newest ones itself. A smart playlist has only rules, so it would be an empty card there too.
                var rules = new PlaylistJob { Id = Guid.NewGuid(), SourceTitle = tag + " smart", SourceType = PlaylistJob.SmartSourceType, FolderId = folder.Id };
                await store.SavePlaylistJobWithTracksAsync(rules);
                made.Add(rules.Id);
                var home = await s.Provider.GetRequiredService<DashboardService>().GetRecentPlaylistsAsync(1000);
                Assert.Contains(home, p => p.Id == made[0]);
                Assert.DoesNotContain(home, p => p.Id == line!.Id || p.Id == rules.Id);
            });

            // What goes to Rekordbox.
            RekordboxListNode sent = null!;
            Do(async () => sent = await library.Projects.ReadFolderAsync(folder));
            Assert.Equal((tag, 3, RekordboxListKind.Divider), (sent.Name, sent.Nodes.Count, sent.Nodes[1].Kind));

            // The row is there to right-click, and its menu does something.
            var tree = s.Window.GetVisualDescendants().OfType<TreeView>().Single(t => t.Name == "PlaylistTreeView");
            foreach (var item in tree.GetVisualDescendants().OfType<TreeViewItem>().Where(i => i.DataContext is PlaylistTreeFolderNodeViewModel).ToList()) item.IsExpanded = true;
            s.PumpUi(10); s.Window.UpdateLayout();
            var row = tree.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == $"{tag} House");
            var menu = row.GetVisualAncestors().OfType<Border>().First(b => b.ContextMenu != null).ContextMenu!;
            menu.Open(row.GetVisualAncestors().OfType<Border>().First(b => b.ContextMenu != null));
            s.PumpUi(5);
            var items = menu.Items.OfType<MenuItem>().ToDictionary(i => (string)i.Header!);
            Assert.All(items.Values, i => Assert.NotNull(i.Command));
            items["Remove divider"].Command!.Execute(items["Remove divider"].CommandParameter);
            menu.Close();
            for (int i = 0; i < 400 && InFolder().Count > 2; i++) { s.PumpUi(1); Thread.Sleep(5); }
            Assert.Equal(new[] { $"{tag} one", $"{tag} two" }, InFolder());
            Do(async () => Assert.DoesNotContain(await store.LoadPlaylistDividersAsync(), d => d.Id == line!.Id));
        }
        finally
        {
            Do(async () =>
            {
                foreach (var id in made) await store.DeletePlaylistJobAsync(id);
                if (line != null) await store.DeletePlaylistDividerAsync(line.Id);
                if (folder != null) await store.DeletePlaylistFolderAsync(folder.Id);
                await library.LoadProjectsAsync();
            });
            s.Reset();
        }

        void Do(Func<Task> work) { s.WaitFor(work()); s.PumpUi(10); }
        List<string> InFolder() => library.Projects.RootTreeNodes.OfType<PlaylistTreeFolderNodeViewModel>().Single(f => f.Folder.Id == folder.Id)
            .ChildNodes.Select(n => n.DisplayName).ToList();
    });
}
