using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia
{
    public partial class SettingsPage : UserControl
    {
        public SettingsPage()
        {
            InitializeComponent();
            // After the sections have followed the search text (their IsVisible is bound to it).
            SearchBox.TextChanged += (_, _) => Dispatcher.UIThread.Post(ShowMatchingTabs, DispatcherPriority.Background);
        }

        public SettingsPage(SettingsViewModel viewModel) : this()
        {
            DataContext = viewModel;
            viewModel.EnsureInitialized();
        }

        /// <summary>The search covers every category: only those with a match stay in the list, and the first one opens
        /// when the open one has none.</summary>
        private void ShowMatchingTabs()
        {
            var tabs = Tabs.Items.OfType<TabItem>().ToList();
            foreach (var tab in tabs)
                tab.IsVisible = string.IsNullOrWhiteSpace(SearchBox.Text)
                    || ((ILogical)tab).GetLogicalDescendants().OfType<Control>().Any(c => c.Classes.Contains("settings-section") && c.IsVisible);

            var first = tabs.FirstOrDefault(t => t.IsVisible);
            Tabs.IsVisible = first != null;
            NothingFound.IsVisible = first == null;
            if (first != null && Tabs.SelectedItem is not TabItem { IsVisible: true }) Tabs.SelectedItem = first;
        }

        /// <summary>Below this width the categories move from the side to the top.</summary>
        private const double NarrowTabsWidth = 800;

        private void OnTabsSizeChanged(object? sender, SizeChangedEventArgs e)
            => (sender as Control)?.Classes.Set("narrow", e.NewSize.Width < NarrowTabsWidth);
    }
}
