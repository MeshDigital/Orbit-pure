using System;
using Avalonia.Controls;

namespace SLSKDONET.Views.Avalonia;

public partial class SplashScreen : Window
{
    public SplashScreen()
    {
        InitializeComponent();
    }

    public void UpdateStatus(string message, double? progressPercent = null)
    {
        var textBlock = this.FindControl<TextBlock>("StatusTextBlock");
        if (textBlock != null)
        {
            textBlock.Text = message;
        }

        var bar = this.FindControl<ProgressBar>("StartupProgressBar");
        if (bar != null)
        {
            if (progressPercent is { } pct)
            {
                if (bar.IsIndeterminate)
                    bar.IsIndeterminate = false;
                bar.Value = Math.Clamp(pct, 0, 100);
            }
            else if (!bar.IsIndeterminate)
            {
                bar.IsIndeterminate = true;
            }
        }
    }
}
