using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>The playlist panel opens under the mouse and closes behind it, once you have folded it by hand a few times.</summary>
[Collection("HeadlessMainWindow")]
public sealed class LibraryPanelHoverHeadlessTests
{
    [Fact]
    public void FoldedPanel_OpensUnderTheMouse_AndClosesBehindIt() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var config = s.Provider.GetRequiredService<AppConfig>();
        var library = s.Provider.GetRequiredService<LibraryViewModel>();
        var enabled = config.LibraryNavigationAutoHideEnabled;
        config.LibraryNavigationAutoHideEnabled = true;
        try
        {
            s.Navigation.NavigateTo("Library");
            s.PumpUi(20);
            s.Window.MouseMove(new Point(2, 2));
            for (var i = 0; i < 20 && !(library.IsNavigationHoverAutoHideArmed && library.IsNavigationCollapsed); i++)
            {
                library.ToggleNavigationCommand.Execute(null);
                s.PumpUi(2);
            }
            Assert.True(library.IsNavigationHoverAutoHideArmed && library.IsNavigationCollapsed);

            var pane = s.Window.GetVisualDescendants().OfType<LibraryPage>().Single(p => p.IsEffectivelyVisible).FindControl<Border>("NavigationPane")!;
            s.Window.MouseMove(pane.TranslatePoint(new Point(10, pane.Bounds.Height / 2), s.Window)!.Value);
            s.PumpUi(5);
            Assert.False(library.IsNavigationCollapsed);

            s.Window.MouseMove(new Point(2, 2));
            s.PumpUi(5);
            Assert.True(library.IsNavigationCollapsed);
        }
        finally
        {
            if (library.IsNavigationCollapsed) library.ToggleNavigationCommand.Execute(null);
            config.LibraryNavigationAutoHideEnabled = enabled;
            s.PumpUi(5);
        }
    });
}
