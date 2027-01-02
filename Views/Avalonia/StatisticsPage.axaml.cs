using Avalonia.Controls;
using Avalonia.Interactivity;
using SLSKDONET.ViewModels.Statistics;

namespace SLSKDONET.Views.Avalonia
{
    public partial class StatisticsPage : UserControl
    {
        /// <summary>Below this width the cards stand in one column instead of two.</summary>
        internal const double TwoColumnWidth = 900;

        public StatisticsPage()
        {
            InitializeComponent();
            SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < TwoColumnWidth);
        }

        public StatisticsPage(StatisticsViewModel viewModel) : this() => DataContext = viewModel;

        protected override void OnLoaded(RoutedEventArgs e)
        {
            base.OnLoaded(e);
            if (DataContext is StatisticsViewModel vm) _ = vm.LoadAsync(); // reports its own errors
        }
    }
}
