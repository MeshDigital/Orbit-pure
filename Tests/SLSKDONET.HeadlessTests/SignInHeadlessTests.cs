using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>The sign-in card by keyboard. Nothing here connects: the password stays empty.</summary>
[Collection("HeadlessMainWindow")]
public sealed class SignInHeadlessTests
{
    [Fact]
    public void CursorIsInTheFirstEmptyField_EnterConnects_EscCloses() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var connection = s.MainVm.ConnectionViewModel;
        var (user, remember) = (connection.Username, connection.RememberPassword);
        try
        {
            (connection.Username, connection.RememberPassword) = ("", false);
            Open();
            Assert.True(Box("UsernameBox").IsFocused);

            connection.IsLoginOverlayVisible = false;
            connection.Username = "someone";
            Open();
            Assert.True(Box("PasswordBox").IsFocused);
            Assert.False(connection.HasSignInProblem); // just "Disconnected" is no warning

            s.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            s.PumpUi(10);
            Assert.Equal("Please enter a password", connection.StatusText);
            Assert.True(connection.HasSignInProblem);

            s.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            s.PumpUi(5);
            Assert.False(connection.IsLoginOverlayVisible);
        }
        finally
        {
            (connection.Username, connection.RememberPassword, connection.StatusText) = (user, remember, "Disconnected");
            s.Reset();
        }

        void Open() { connection.IsLoginOverlayVisible = true; s.PumpUi(10); }
        TextBox Box(string name) => s.Window.GetVisualDescendants().OfType<SignInView>().Single()
            .GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == name);
    });
}
