using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI;
using SLSKDONET.Services;
using SLSKDONET.Services.Diagnostics;

namespace SLSKDONET.Views.Avalonia;

/// <summary>The errors since ORBIT started (<see cref="Services.Diagnostics.ErrorLog"/>), with "Send report". Opened from the notice, the feedback window or Ctrl+K.</summary>
public partial class ErrorStreamWindow : Window, INotifyPropertyChanged
{
    public new event PropertyChangedEventHandler? PropertyChanged;

    public ErrorLog Log { get; }
    public bool IsStopping { get; private set; }

    private string? _status;
    /// <summary>What the last button did, when that isn't visible by itself.</summary>
    public string? Status
    {
        get => _status;
        private set { _status = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status))); }
    }

    /// <summary>Opens "Send feedback"; null when ORBIT didn't get that far.</summary>
    private static IDialogService? Dialogs => (Application.Current as App)?.Services?.GetService<IDialogService>();
    public bool CanSendReport => Dialogs != null && !IsStopping && !_fromReport;
    private bool _fromReport;

    public ReactiveCommand<Unit, Unit> OpenLogsCommand { get; }
    public ReactiveCommand<ErrorItem, Unit> CopyErrorCommand { get; }
    public ReactiveCommand<ErrorItem, Unit> ClearErrorCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearAllCommand { get; }
    public ReactiveCommand<Unit, Unit> SendReportCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseCommand { get; }

    private static ErrorStreamWindow? _open;

    /// <summary>Shows the list, or brings it to the front when it is open.</summary>
    /// <param name="stopping">ORBIT is about to stop because of the error.</param>
    /// <param name="fromReport">Opened from "Send feedback", which is still open.</param>
    public static void ShowOne(bool stopping = false, bool fromReport = false)
    {
        if (_open == null)
        {
            _open = new ErrorStreamWindow(ErrorLog.Current, stopping);
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        _open._fromReport = fromReport;
        _open.PropertyChanged?.Invoke(_open, new PropertyChangedEventArgs(nameof(CanSendReport)));
        _open.Activate();
        ErrorLog.Current.MarkSeen();
    }

    public ErrorStreamWindow() : this(ErrorLog.Current) { }

    public ErrorStreamWindow(ErrorLog log, bool stopping = false)
    {
        (Log, IsStopping) = (log, stopping);
        AvaloniaXamlLoader.Load(this);

        OpenLogsCommand = ReactiveCommand.Create(OpenLogs);
        CopyErrorCommand = ReactiveCommand.CreateFromTask<ErrorItem>(CopyErrorAsync);
        ClearErrorCommand = ReactiveCommand.Create<ErrorItem>(Log.Remove);
        ClearAllCommand = ReactiveCommand.Create(Log.Clear);
        SendReportCommand = ReactiveCommand.CreateFromTask(SendReportAsync);
        CloseCommand = ReactiveCommand.Create(Close);

        // Last: the buttons read their command once, when the DataContext is set.
        DataContext = this;
    }

    private async Task SendReportAsync()
    {
        if (Dialogs is not { } dialogs) return;
        Close(); // first, so the picture in the report shows ORBIT
        await dialogs.ShowFeedbackDialogAsync();
    }

    private void OpenLogs()
    {
        try
        {
            var directory = AppContext.GetData("Orbit.LogDirectory") as string is { Length: > 0 } set ? set
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT", "logs");
            Directory.CreateDirectory(directory);
            SLSKDONET.Services.Platform.PlatformShell.Current.OpenFolder(directory);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Couldn't open the log folder");
            Status = $"The log folder couldn't be opened: {ex.Message}";
        }
    }

    private async Task CopyErrorAsync(ErrorItem error)
    {
        try
        {
            if (Clipboard is not { } clipboard) throw new InvalidOperationException("there is no clipboard");
            // Meant to be pasted to someone, so without names, addresses or passwords, as in the report.
            await clipboard.SetTextAsync(string.Join(Environment.NewLine, new[]
            {
                $"{error.Title} ({error.CountText}, last {error.LastSeen:yyyy-MM-dd HH:mm:ss}, ORBIT {FeedbackReportService.AppVersion})",
                $"{error.Source}: {error.Message}", "", error.Details,
            }.SelectMany(t => t.Split('\n')).Select(l => FeedbackReportService.Redact(l.TrimEnd('\r')))));
            Status = "Copied.";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Couldn't copy an error");
            Status = $"Couldn't copy: {ex.Message}";
        }
    }
}
