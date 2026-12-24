using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// The UI uplift moves controls around; it must not lose any. Architecture/Baselines/ui-actions.txt lists
/// every action a user could reach from a control when the uplift started. Moving one to another view, menu
/// or control is fine; removing the last control for it fails here. UiWiringGuardTests is weaker on this
/// point: a command that is still mentioned in C# passes there after its button is gone.
///
/// Removing a feature on purpose: delete its line from the baseline in the same commit and say why.
/// New actions need no entry. To add them, run the test with ORBIT_UPDATE_UI_ACTIONS=1 (it only adds lines).
/// </summary>
public class UiActionParityGuardTests
{
    private const string BaselinePath = "Tests/SLSKDONET.Tests/Architecture/Baselines/ui-actions.txt";

    private static readonly HashSet<string> Interactive = new(StringComparer.Ordinal)
    {
        "Button", "RepeatButton", "ToggleButton", "RadioButton", "CheckBox", "ToggleSwitch", "MenuItem",
        "DropDownButton", "SplitButton", "ToggleSplitButton", "Slider", "ComboBox", "NumericUpDown", "TextBox", "AutoCompleteBox",
        "ListBox", "TabControl", "KeyBinding", "Hyperlink", "HyperlinkButton"
    };

    /// <summary>The attributes through which a control does something, or changes a value.</summary>
    private static readonly string[] ActionAttributes =
        { "Command", "IsChecked", "Value", "SelectedItem", "SelectedIndex", "SelectedValue", "Text", "Click" };

    private static readonly Regex BindingPath = new(
        @"^\{\s*(?:Compiled|Reflection)?Binding\s+(?:Path\s*=\s*)?(?<path>[^,}]+)", RegexOptions.Compiled);

    /// <summary>
    /// What the player bar must offer without opening another page. Any of these may sit in one of the bar's
    /// own flyouts. The mix entries are the ones that make a running or coming transition visible.
    /// </summary>
    private static readonly string[] PlayerBarMembers =
    {
        "TogglePlayPauseCommand", "PreviousTrackCommand", "NextTrackCommand", "SeekCommand",
        "ToggleShuffleCommand", "ToggleRepeatCommand", "ToggleLikeCommand", "ToggleQueueCommand",
        "ToggleMuteCommand", "Volume", "IsListeningEqEnabled", "ToggleExpandedPlayerCommand",
        "OpenPlayerViewCommand", "ToggleTheaterModeCommand", "CycleVisualStyleCommand",
        "ToggleCrossfadeCommand", "MixNowCommand", "UpcomingTransitionPresetName", "ActiveCrossfadePresetName",
        "IsIncomingTrackVisible", "IncomingTrack.WaveformData", "IncomingPosition",
    };

    [Fact]
    public void EveryActionOfTheOldUi_StillHasAControl()
    {
        var path = Path.Combine(RepoGuard.Root, BaselinePath.Replace('/', Path.DirectorySeparatorChar));
        var now = CurrentActions();
        var baseline = File.Exists(path)
            ? File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        if (Environment.GetEnvironmentVariable("ORBIT_UPDATE_UI_ACTIONS") == "1")
        {
            var text = new StringBuilder("# Every action reachable from a control. See UiActionParityGuardTests before removing a line.\n");
            foreach (var a in baseline.Union(now).OrderBy(a => a, StringComparer.Ordinal)) text.Append(a).Append('\n');
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text.ToString());
            baseline.UnionWith(now);
        }

        Assert.True(baseline.Count > 0, $"{BaselinePath} is missing or empty.");
        var lost = baseline.Where(a => !now.Contains(a)).OrderBy(a => a, StringComparer.Ordinal).ToList();
        Assert.True(lost.Count == 0,
            "No control does this any more. Give it a place in the new UI, or delete its baseline line if the feature " +
            "is meant to go:\n  " + string.Join("\n  ", lost));
    }

    /// <summary>What the new deck adds: everything the top transport and the side panel's player offer
    /// (plan section 4b), and the mix timeline. "UpcomingTransitionPresetName" and the incoming lane of the
    /// old bar became the next label and that timeline.</summary>
    private static readonly string[] DeckOnlyMembers =
    {
        "ResumeInterruptedCommand", "ToggleMiniPlayerCommand", "Pitch", "ResetPitchCommand", "CrossfadeSeconds", "ResetListeningEqCommand",
        "ListeningEqLowDb", "ListeningEqMidDb", "ListeningEqHighDb",
        "JumpToIntroCommand", "JumpToBuildCommand", "JumpToDropCommand", "JumpToOutroCommand",
        "AnalyzeCurrentTrackCommand", "SeparateCurrentTrackStemsCommand", "OpenCurrentTrackInspectorCommand",
        "OpenCurrentTrackFlowCommand", "AddCurrentTrackToProjectCommand", "RevealCurrentTrackCommand",
        "DeckNextLabel", "EditDeckMixCommand", "OpenDeckNextInCueForgeCommand",
        "LiveMix", "LiveMixPositionSeconds", "DeckNextTrack.WaveformData", "DeckMixTitle", "DeckMixStatus", "DeckLanes",
    };

    private static readonly string[] ReplacedByTheDeckTimeline =
    {
        "UpcomingTransitionPresetName", "ActiveCrossfadePresetName", "IsIncomingTrackVisible", "IncomingTrack.WaveformData", "IncomingPosition",
    };

    [Fact]
    public void PlayerBar_KeepsItsControlsAndShowsTheMix() => AssertBinds("HorizontalPlayerControl.axaml", PlayerBarMembers);

    [Fact]
    public void PlayerDeck_HasEverythingTheBarsItReplacesHave() =>
        AssertBinds("PlayerDeck.axaml", PlayerBarMembers.Except(ReplacedByTheDeckTimeline).Concat(DeckOnlyMembers));

    private static void AssertBinds(string view, IEnumerable<string> members)
    {
        var bar = File.ReadAllText(Path.Combine(RepoGuard.Root, "Views", "Avalonia", view));
        bar = Regex.Replace(bar, "<!--.*?-->", "", RegexOptions.Singleline);
        var missing = members
            .Where(m => !Regex.IsMatch(bar, $@"\{{Binding\s+!?{Regex.Escape(m)}\b"))
            .ToList();
        Assert.True(missing.Count == 0, $"{view} lost: " + string.Join(", ", missing));
    }

    /// <summary>"Name" or "Name(parameter)" of everything an interactive control is bound to.</summary>
    private static HashSet<string> CurrentActions()
    {
        var actions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in RepoGuard.ViewAxamlFiles())
        {
            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch (XmlException ex) { throw new InvalidOperationException($"{RepoGuard.Rel(file)} is not valid XML", ex); }

            foreach (var element in doc.Descendants().Where(e => Interactive.Contains(e.Name.LocalName)))
            {
                foreach (var name in ActionAttributes)
                {
                    if (element.Attribute(name)?.Value is not { Length: > 0 } value) continue;
                    if (name == "Click") { actions.Add("Click:" + value); continue; }
                    if (Member(value) is not { } member) continue;
                    var parameter = name == "Command" ? element.Attribute("CommandParameter")?.Value : null;
                    actions.Add(Fixed(parameter) is { } p ? $"{member}({p})" : member);
                }
            }
        }
        return actions;
    }

    /// <summary>The bound member without its way there: "$parent[Window].DataContext.X" and "X" are the same action.</summary>
    private static string? Member(string value)
    {
        if (BindingPath.Match(value) is not { Success: true } m) return null;
        var last = m.Groups["path"].Value.Trim().TrimStart('!').Split('.').Last().Trim();
        return Regex.IsMatch(last, @"^\w+$") ? last : null;
    }

    /// <summary>A constant parameter tells two actions apart (jump -16 / +16); a bound one doesn't.</summary>
    private static string? Fixed(string? parameter) =>
        string.IsNullOrWhiteSpace(parameter) || parameter.StartsWith("{Binding", StringComparison.Ordinal)
        || parameter.StartsWith("{ReflectionBinding", StringComparison.Ordinal) ? null : parameter.Trim();
}
