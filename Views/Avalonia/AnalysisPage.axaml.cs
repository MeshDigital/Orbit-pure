using Avalonia.Controls;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia
{
    public partial class AnalysisPage : UserControl
    {
        public AnalysisPage()
        {
            InitializeComponent();
        }

        public AnalysisPage(AnalysisPageViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }

        protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            (DataContext as AnalysisPageViewModel)?.OnViewActivated();
        }

        protected override void OnDetachedFromVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
        {
            (DataContext as AnalysisPageViewModel)?.OnViewDeactivated();
            base.OnDetachedFromVisualTree(e);
        }
    }
}
