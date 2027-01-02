using Avalonia;
using Avalonia.Controls;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Cue Forge V2, one track: the selected cue and all tools together, without tabs.</summary>
public partial class CueWorkbench : UserControl
{
    public CueWorkbench()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            // Too narrow for two halves: the tools go below the cue.
            bool beside = !CueForgeResponsiveLayout.StacksWorkbench(e.NewSize.Width);
            Halves.ColumnDefinitions[0].Width = new GridLength(e.NewSize.Width < 1000 ? 5 : 4, GridUnitType.Star);
            Halves.ColumnDefinitions[1].Width = new GridLength(6, GridUnitType.Star);
            Grid.SetColumn(ToolPart, beside ? 1 : 0);
            Grid.SetRow(ToolPart, beside ? 0 : 1);
            Grid.SetColumnSpan(CuePart, beside ? 1 : 2);
            Grid.SetColumnSpan(ToolPart, beside ? 1 : 2);
            CuePart.Margin = beside ? new Thickness(0, 0, 16, 0) : new Thickness(0, 0, 0, 8);
        };
    }
}
