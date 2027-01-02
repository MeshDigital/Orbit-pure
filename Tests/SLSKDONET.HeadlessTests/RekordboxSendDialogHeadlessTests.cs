using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Rekordbox;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Dialogs;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>"Send to Rekordbox" without a Rekordbox on this computer: the window still opens, compares and makes the import file.</summary>
[Collection("HeadlessMainWindow")]
public sealed class RekordboxSendDialogHeadlessTests
{
    [Fact]
    public void Window_Compares_Sends_AndShowsWhatIsLeftToDo() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        string dir = Path.Combine(Path.GetTempPath(), "rb-send-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var library = s.Provider.GetRequiredService<RekordboxLibraryService>();
        var send = s.Provider.GetRequiredService<RekordboxSendService>();
        var (database, target) = (library.DatabasePathOverride, send.ImportFilePath);
        try
        {
            // Never this computer's own Rekordbox.
            (library.DatabasePathOverride, send.ImportFilePath) = (Path.Combine(dir, "none", "master.db"), Path.Combine(dir, "send.xml"));
            s.WaitFor(s.Provider.GetRequiredService<CrashRecoveryJournal>().InitAsync()); // the app does this at startup; file writes need it
            string file = Path.Combine(dir, "a.flac");
            File.WriteAllText(file, "x");
            var tracks = new[]
            {
                new PlaylistTrack { Title = "Here", Artist = "A", TrackUniqueHash = "rb-ui-1", ResolvedFilePath = file, ActualDurationSeconds = 200 },
                new PlaylistTrack { Title = "Gone", Artist = "A", TrackUniqueHash = "rb-ui-2", ResolvedFilePath = "" },
            };
            using var vm = new RekordboxSendViewModel(send, "Friday", tracks, NullLogger.Instance);
            var dialog = new RekordboxSendDialog { DataContext = vm };
            dialog.Show();
            Wait(() => !vm.IsBusy);

            Assert.True(vm.IsChoosing, vm.Problem);
            Assert.Single(dialog.FindControl<ListBox>("TrackList")!.GetVisualDescendants().OfType<ListBoxItem>());
            Assert.Equal("Not sent: 1 track not downloaded yet, or the file is gone", vm.LeftOutText);
            var button = dialog.FindControl<Button>("SendButton")!;
            Assert.Equal("Make import file", button.Content);
            Assert.True(button.IsEffectivelyEnabled);

            var whileSending = new List<string>();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.LeftOutText) && vm.IsBusy) whileSending.Add(vm.LeftOutText); };
            button.Command!.Execute(null);
            Wait(() => vm.IsDone || vm.HasProblem);
            Assert.True(vm.IsDone, vm.Problem);
            Assert.NotEmpty(whileSending);
            Assert.All(whileSending, text => Assert.Equal("", text)); // "can't be sent" above a busy window looked like a failure
            Assert.StartsWith("Left out: 1 track", dialog.FindControl<TextBlock>("LeftOutText")!.Text);
            Assert.True(File.Exists(send.ImportFilePath));
            Assert.Contains(send.ImportFilePath, dialog.FindControl<SelectableTextBlock>("StepsText")!.Text);
            Assert.False(button.IsVisible);
            dialog.Close();
        }
        finally
        {
            (library.DatabasePathOverride, send.ImportFilePath) = (database, target);
            Directory.Delete(dir, recursive: true);
        }

        void Wait(Func<bool> done)
        {
            for (int i = 0; i < 2000 && !done(); i++) { s.PumpUi(1); Thread.Sleep(5); }
            Assert.True(done());
            s.PumpUi(5);
        }
    });

    [Fact]
    public void CueForge_HasTheButton() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        s.Navigation.NavigateTo("CueForge");
        s.PumpUi(20);
        var page = s.Window.GetVisualDescendants().OfType<CueForgePage>().Single();
        var button = page.FindControl<Button>("SendToRekordboxButton")!;
        Assert.True(button.IsVisible);
        Assert.NotNull(button.Command);
        s.Reset();
    });
}
