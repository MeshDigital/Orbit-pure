using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

public class VirtualGridSelectionHeadlessTests
{
    [Fact]
    public void VirtualGrid_SyncsSelectionWithISelectableItem_WithoutReflection()
    {
        HeadlessUiHost.Run(s =>
        {
            var first = new SelectableRow { IsSelected = true };
            var second = new SelectableRow { IsSelected = false };
            var nonSelectable = new object();

            var source = new ObservableCollection<object> { first, second, nonSelectable };
            var grid = new VirtualGrid
            {
                Width = 400,
                Height = 200,
                ItemsSource = source,
                SelectionMode = SelectionMode.Multiple,
            };

            var host = new Window { Width = 400, Height = 200, Content = grid };
            host.Show();
            try
            {
                s.PumpUi(5);

                // Initial selection synced from source.
                Assert.True(grid.SelectedItems.Contains(first));
                Assert.False(grid.SelectedItems.Contains(second));

                // PropertyChanged on ISelectableItem updates VirtualGrid selection.
                second.IsSelected = true;
                s.PumpUi(2);
                Assert.True(grid.SelectedItems.Contains(second));

                // Unselecting via PropertyChanged removes from VirtualGrid selection.
                first.IsSelected = false;
                s.PumpUi(2);
                Assert.False(grid.SelectedItems.Contains(first));

                // Ctrl+A selects all selectable items and flips ISelectableItem.IsSelected cleanly.
                grid.Focus();
                s.PressKey(Key.A, KeyModifiers.Control, grid);
                s.PumpUi(2);
                Assert.True(first.IsSelected);
                Assert.True(second.IsSelected);
                Assert.Equal(3, grid.SelectedItems.Count);
            }
            finally
            {
                host.Close();
            }
        });
    }

    private sealed class SelectableRow : INotifyPropertyChanged, ISelectableItem
    {
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
