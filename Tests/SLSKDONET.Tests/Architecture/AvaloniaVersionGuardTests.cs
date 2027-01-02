using System;
using Avalonia.Layout;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

public class AvaloniaVersionGuardTests
{
    /// <summary>
    /// Up to 11.2.2, text in a nested panel that changed while the panel was still hidden kept its old width
    /// once shown. Numbers were cut off or missing all over ORBIT ("5" for 54, "24 trac"). Drag-and-drop needs 11.3.
    /// </summary>
    [Fact]
    public void Avalonia_HasTheFixForTextThatKeepsItsOldWidth() =>
        Assert.True(typeof(Layoutable).Assembly.GetName().Version >= new Version(11, 3));
}
