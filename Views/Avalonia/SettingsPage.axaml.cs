using Avalonia.Controls;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia
{
    public partial class SettingsPage : UserControl
    {
        public SettingsPage()
        {
            InitializeComponent();
        }

        public SettingsPage(SettingsViewModel viewModel) : this()
        {
            DataContext = viewModel;
            viewModel.EnsureInitialized();
        }

        /// <summary>Below this width the categories move from the side to the top.</summary>
        private const double NarrowTabsWidth = 800;

        private void OnTabsSizeChanged(object? sender, SizeChangedEventArgs e)
            => (sender as Control)?.Classes.Set("narrow", e.NewSize.Width < NarrowTabsWidth);
    }
}
