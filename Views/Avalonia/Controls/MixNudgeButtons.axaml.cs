using System;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Moves the incoming track against the outgoing one, a few milliseconds a press.</summary>
public partial class MixNudgeButtons : UserControl
{
    public MixNudgeButtons() => InitializeComponent();
}

/// <summary>A button that keeps going while it is held, and looks like any other button.</summary>
public class HoldButton : RepeatButton
{
    protected override Type StyleKeyOverride => typeof(Button);
}
