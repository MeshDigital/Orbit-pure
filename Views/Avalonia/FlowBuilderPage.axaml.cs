using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace SLSKDONET.Views.Avalonia;

public partial class FlowBuilderPage : UserControl
{
    public FlowBuilderPage()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (this.FindControl<FlowBuilderView>("FlowView")?.DataContext is SLSKDONET.ViewModels.FlowBuilderViewModel vm)
            _ = vm.OnPageShownAsync();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
