using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Input;
using ReactiveUI;
using Xunit;

namespace SLSKDONET.Tests.UI;

/// <summary>
/// A XAML literal like CommandParameter="4" is a <see cref="string"/>. ReactiveCommand&lt;int, _&gt;
/// throws InvalidOperationException from ICommand.Execute for a string, which escapes into the UI
/// thread. The Flow Builder cue editor's Loop 4/8/16/off buttons did exactly that.
/// </summary>
public class XamlCommandParameterTypeTests
{
    [Fact]
    public void ReactiveIntCommand_RejectsStringParameter()
    {
        ICommand command = ReactiveCommand.Create<int>(_ => { });

        Assert.Throws<InvalidOperationException>(() => command.Execute("4"));
    }

    [Fact]
    public void TrackCueEditorStrip_LoopButtons_PassTypedIntegers()
    {
        var path = FindRepoFile(Path.Combine("Views", "Avalonia", "Controls", "TrackCueEditorStrip.axaml"));
        var xaml = File.ReadAllText(path);

        // The strip's loop buttons (1/2/4/8/16 bars) and Drop 1 / Drop 2 pass typed integers, and no button passes a
        // numeric string literal to any command.
        Assert.DoesNotMatch(new Regex(@"CommandParameter=""-?\d+"""), xaml);
        Assert.Equal(7, Regex.Matches(xaml, @"<x:Int32>\d+</x:Int32>").Count);
    }

    [Fact]
    public void ReactiveDoubleCommand_RejectsStringParameter()
    {
        ICommand command = ReactiveCommand.Create<double>(_ => { });

        Assert.Throws<InvalidOperationException>(() => command.Execute("1.5"));
    }

    [Fact]
    public void CueForge_NumericCommandParameters_AreTyped()
    {
        // The tools are controls of their own, shared by both looks of the page or V2's alone.
        var tools = new[] { "CueLoopTools", "CueLayerTools", "CueShowTools", "CueViewTools", "CueGridTools", "CueTempoTools", "CueRulesPanel", "CueListView", "CueStrip", "CueWorkbench", "CueForgeStageBar" };
        var xaml = File.ReadAllText(FindRepoFile(Path.Combine("Views", "Avalonia", "CueForgePage.axaml")))
                 + string.Concat(tools.Select(t => File.ReadAllText(FindRepoFile(Path.Combine("Views", "Avalonia", "Controls", t + ".axaml")))));

        // Waveform gain (double), beat jump (int), Drop 1 / Drop 2 (int) and quick-loop lengths (int) must never fall
        // back to XAML string literals: ReactiveCommand's explicit ICommand.Execute rejects them.
        Assert.DoesNotMatch(new Regex(@"CommandParameter=""-?\d+(?:\.\d+)?"""), xaml);
        // 19 since the Generate tab: the grid strip's duplicate beat-jump buttons are gone (the toolbar keeps them).
        Assert.Equal(19, Regex.Matches(xaml, @"<x:Int32>-?\d+</x:Int32>").Count);
        Assert.Equal(6, Regex.Matches(xaml, @"<x:Double>\d+(?:\.\d+)?</x:Double>").Count); // the layer menu and V2's Show row
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, relative)))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, relative);
    }
}
