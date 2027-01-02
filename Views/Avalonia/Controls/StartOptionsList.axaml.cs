using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Shows a <see cref="ViewModels.StartSection"/> on an empty page: a small header and one row per option.</summary>
public partial class StartOptionsList : UserControl
{
    public static readonly StyledProperty<string> HeaderProperty = AvaloniaProperty.Register<StartOptionsList, string>(nameof(Header), string.Empty);
    public static readonly StyledProperty<string> ActionTextProperty = AvaloniaProperty.Register<StartOptionsList, string>(nameof(ActionText), string.Empty);
    public static readonly StyledProperty<Geometry?> IconProperty = AvaloniaProperty.Register<StartOptionsList, Geometry?>(nameof(Icon));

    public StartOptionsList() => InitializeComponent();

    public string Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }

    /// <summary>What a click does, at the end of each row: "Search", "Check".</summary>
    public string ActionText { get => GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public Geometry? Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
}
