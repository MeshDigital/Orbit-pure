using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace SLSKDONET.Services.Diagnostics;

/// <summary>One problem ORBIT ran into, however often it came back.</summary>
public sealed class ErrorItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>What happened, in plain words.</summary>
    public required string Title { get; init; }
    /// <summary>What the user can do about it, if anything.</summary>
    public required string Advice { get; init; }
    /// <summary>The real cause's own message, without .NET's wrapping.</summary>
    public required string Message { get; init; }
    public required string Source { get; init; }
    public required string Details { get; init; }
    internal string Key { get; init; } = "";

    private DateTime _lastSeen;
    public DateTime LastSeen { get => _lastSeen; internal set { _lastSeen = value; Changed(); } }

    private int _count = 1;
    public int Count { get => _count; internal set { _count = value; Changed(); Changed(nameof(CountText)); Changed(nameof(IsRepeated)); } }
    public string CountText => $"{Count}\u00d7";
    public bool IsRepeated => Count > 1;

    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The unexpected errors since ORBIT started, newest first. Lives outside the error window, so closing that keeps the
/// list, and outside the service container, because an error can come before there is one. UI thread only.
/// </summary>
public sealed class ErrorLog : INotifyPropertyChanged
{
    private const int MostErrors = 100;
    /// <summary>An error that keeps coming back is announced again only after this long.</summary>
    internal static readonly TimeSpan QuietTime = TimeSpan.FromMinutes(10);

    public static ErrorLog Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ErrorItem> Errors { get; } = new();
    public int Count => Errors.Count;

    private int _unseen;
    /// <summary>Errors that came in since the user last looked at the list.</summary>
    public int Unseen
    {
        get => _unseen;
        private set
        {
            if (_unseen == value) return;
            _unseen = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Unseen)));
        }
    }

    internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

    /// <summary>Adds an error, or counts it with the same one from before. True when the user should be told.</summary>
    public bool Add(Exception? error, string source, out ErrorItem item)
    {
        var now = Now();
        var cause = error == null ? null : Cause(error);
        string message = cause?.Message ?? "Unknown error";
        // The same failure from the same place, whatever address or file name is in the message.
        string key = $"{cause?.GetType().FullName}|{(cause as SocketException)?.SocketErrorCode}|{FirstFrame(cause)}|{(FirstFrame(cause) == null ? message : null)}";

        if (Errors.FirstOrDefault(e => e.Key == key) is { } known)
        {
            bool tell = now - known.LastSeen >= QuietTime;
            (known.Count, known.LastSeen) = (known.Count + 1, now);
            Errors.Move(Errors.IndexOf(known), 0);
            if (tell) Unseen++;
            item = known;
            return tell;
        }

        var (title, advice) = Explain(cause);
        item = new ErrorItem { Title = title, Advice = advice, Message = message, Source = source, Details = error?.ToString() ?? "", Key = key, LastSeen = now };
        Errors.Insert(0, item);
        if (Errors.Count > MostErrors) Errors.RemoveAt(Errors.Count - 1);
        Unseen++;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        return true;
    }

    public void Remove(ErrorItem item)
    {
        Errors.Remove(item);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
    }

    public void Clear()
    {
        Errors.Clear();
        MarkSeen();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
    }

    public void MarkSeen() => Unseen = 0;

    /// <summary>The exception that started it, inside the ones .NET and libraries wrapped around it.</summary>
    internal static Exception Cause(Exception error)
    {
        while (true)
        {
            var inner = error is AggregateException many ? many.InnerExceptions.FirstOrDefault() : error.InnerException;
            if (inner == null) return error;
            error = inner;
        }
    }

    private static string? FirstFrame(Exception? error) =>
        error?.StackTrace?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("at ", StringComparison.Ordinal));

    internal static (string Title, string Advice) Explain(Exception? cause) => cause switch
    {
        SocketException { SocketErrorCode: SocketError.NoBufferSpaceAvailable } =>
            ("Too many network connections at once", "Lower the number of downloads at once, or restart ORBIT if it keeps happening."),
        SocketException or HttpRequestException =>
            ("A network connection failed", "Check your internet connection if this keeps happening."),
        UnauthorizedAccessException =>
            ("ORBIT isn't allowed to open a file or folder", "Check that it isn't read-only, and that your antivirus doesn't block ORBIT."),
        IOException io when (io.HResult & 0xFFFF) is 112 or 39 =>
            ("The disk is full", "Free up some space. Until then downloads and changes may not be saved."),
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 =>
            ("A file is in use by another program", "Close other programs that have your music or ORBIT's files open, and try again."),
        FileNotFoundException or DirectoryNotFoundException =>
            ("A file or folder is missing", "Check that the drive with your music is connected."),
        SqliteException =>
            ("ORBIT's library couldn't be read or saved", "Your last change may not be saved. Restart ORBIT if it keeps happening."),
        OutOfMemoryException =>
            ("Your PC is out of memory", "Close other programs or restart ORBIT."),
        _ => ("Something went wrong in ORBIT", "ORBIT keeps running. If something doesn't work now, send a report."),
    };
}
