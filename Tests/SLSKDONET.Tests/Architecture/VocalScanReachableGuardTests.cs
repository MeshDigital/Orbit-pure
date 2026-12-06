using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>
/// Ratchet for #674: the quick vocal scan and the vocals filter live only in the Library's
/// More filters menu. That button used to be shown only when the list was under 880 px wide, so in a
/// normal window nothing could start the scan or set the filter: built, but not reachable.
/// </summary>
public class VocalScanReachableGuardTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";

    private static XElement ButtonHolding(string commandOrProperty)
    {
        var xaml = XDocument.Load(Path.Combine(RepoGuard.Root, "Views", "Avalonia", "TrackListView.axaml"));
        var item = xaml.Descendants(Avalonia + "MenuItem")
            .First(m => m.Attributes().Any(a => a.Value.Contains(commandOrProperty)));
        return item.Ancestors(Avalonia + "Button").First();
    }

    [Theory]
    [InlineData("ToggleQuickVocalScanCommand")]
    [InlineData("IsVocalFilterVocal")]
    public void TheMenuHoldingIt_IsNotHiddenByLayout(string commandOrProperty)
    {
        var button = ButtonHolding(commandOrProperty);

        Assert.Null(button.Attribute("IsVisible"));
    }
}
