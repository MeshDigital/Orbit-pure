namespace SLSKDONET.ViewModels;

/// <summary>
/// Implemented by row ViewModels whose selection state is synchronised with
/// <see cref="SLSKDONET.Views.Avalonia.Controls.VirtualGrid"/> without reflection.
/// </summary>
public interface ISelectableItem
{
    bool IsSelected { get; set; }
}
