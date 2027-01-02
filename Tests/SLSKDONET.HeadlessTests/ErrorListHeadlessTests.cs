using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Diagnostics;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>An unexpected error is a notice and a number, and the list opens when the user asks for it.</summary>
[Collection("HeadlessMainWindow")]
public sealed class ErrorListHeadlessTests
{
    [Fact]
    public void AnError_IsANumberInTheTitleBar_AndItsNoticeOpensTheList() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        ErrorLog.Current.Clear();
        ErrorStreamWindow? window = null;
        try
        {
            var main = s.Provider.GetRequiredService<MainViewModel>();
            var badge = s.Window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "UnseenErrorsBadge");
            Assert.False(badge.IsVisible);
            for (int i = 0; i < 2; i++) ErrorLog.Current.Add(new InvalidCastException("Specified cast is not valid."), "Test", out _);
            s.PumpUi(5);
            Assert.True(badge.IsVisible);
            Assert.Equal("1", ((TextBlock)badge.Child!).Text);

            s.Provider.GetRequiredService<IEventBus>().Publish(new ToastRequestedEvent("Something went wrong in ORBIT", "x", NotificationType.Warning, null, OpenPage: App.ErrorsPage));
            s.PumpUi(5);
            var toast = main.Toasts.Single(t => t.OpenPage == App.ErrorsPage);
            Assert.True(toast.IsClickable);
            main.OpenToast(toast);
            s.PumpUi(5);
            window = (ErrorStreamWindow)typeof(ErrorStreamWindow).GetField("_open", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            window.UpdateLayout();
            Assert.False(badge.IsVisible); // looked at
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Contains("Something went wrong in ORBIT", texts);
            Assert.Contains("2\u00d7", texts);
            Assert.All(window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Count > 0 && b is not Avalonia.Controls.Primitives.ToggleButton), b => Assert.NotNull(b.Command));

            // Closing keeps the list.
            window.Close();
            window = null;
            Assert.Equal(1, ErrorLog.Current.Count);
        }
        finally
        {
            window?.Close();
            ErrorLog.Current.Clear();
            s.Reset();
        }
    });
}
