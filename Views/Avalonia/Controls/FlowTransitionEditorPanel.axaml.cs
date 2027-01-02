using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls
{
    public partial class FlowTransitionEditorPanel : UserControl
    {
        public FlowTransitionEditorPanel()
        {
            InitializeComponent();

            // The designer handles its own keys and clicks; this covers the panel's own header and focus.
            Focusable = true;
            AddHandler(KeyDownEvent, (_, e) => TransitionDesigner.HandleKey((DataContext as FlowBuilderViewModel)?.MixTransitionVm, e), RoutingStrategies.Tunnel);
        }
    }
}
