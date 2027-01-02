using Avalonia.Controls;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Cue Forge V2's bar above the waveform: the track with the mix before and after it, what meets, test and save.</summary>
public partial class CueForgeStageBar : UserControl
{
    public CueForgeStageBar()
    {
        InitializeComponent();
        SizeChanged += (_, e) => { Bar.Classes.Set("narrow", CueForgeResponsiveLayout.UseNarrowStageBar(e.NewSize.Width)); FitSides(); };
        ViewSwitch.SizeChanged += (_, _) => FitSides();
        MixButtons.SizeChanged += (_, _) => FitSides();
        FitSides();
    }

    /// <summary>The two side buttons share what the middle leaves, equally, so the middle stays in the middle.</summary>
    private void FitSides()
    {
        double middle = ViewSwitch.Bounds.Width + ViewSwitch.Margin.Right + MixButtons.Bounds.Width;
        double side = CueForgeResponsiveLayout.StageSideWidth(Bounds.Width - Bar.Margin.Left - Bar.Margin.Right - middle);
        (MixBeforeButton.Width, MixAfterButton.Width) = (side, side);
        BeforeText.MaxWidth = AfterText.MaxWidth = side - 40; // the arrow and the button's own edges
    }
}
