using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Dialogs;

/// <summary>"Send to Rekordbox": starts comparing when it opens; everything else is in <see cref="RekordboxSendViewModel"/>.</summary>
public partial class RekordboxSendDialog : Window
{
    private readonly DispatcherTimer _rekordboxCheck = new() { Interval = TimeSpan.FromSeconds(2) };

    public RekordboxSendDialog()
    {
        InitializeComponent();
        _rekordboxCheck.Tick += (_, _) => { if (DataContext is RekordboxSendViewModel vm) _ = vm.CheckRekordboxAsync(); }; // never throws
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is RekordboxSendViewModel vm) _ = vm.LoadAsync(); // never throws: it shows the problem itself
        _rekordboxCheck.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _rekordboxCheck.Stop();
        base.OnClosed(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
