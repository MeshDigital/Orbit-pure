using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>Signing in to Soulseek, over the main window.</summary>
public partial class SignInView : UserControl
{
    public SignInView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => FocusFirstEmptyField();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) FocusFirstEmptyField();
    }

    private void FocusFirstEmptyField() => Dispatcher.UIThread.Post(() =>
    {
        // The setup wizard can lie on top of this; then the cursor belongs there.
        if (!IsEffectivelyVisible || (DataContext as MainViewModel)?.Setup?.IsWizardOpen == true) return;
        (string.IsNullOrEmpty(UsernameBox.Text) ? UsernameBox : PasswordBox).Focus();
    }, DispatcherPriority.Loaded);
}
