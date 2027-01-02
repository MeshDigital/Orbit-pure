using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Shell;

public enum CommandSearchKind { Command, Library, Soulseek, Track }

/// <summary>One line in the title bar's search.</summary>
public sealed record CommandSearchItem(CommandSearchKind Kind, string Title, string Detail, Action Run)
{
    public bool IsCommand => Kind == CommandSearchKind.Command;
    public bool IsLibrary => Kind == CommandSearchKind.Library;
    public bool IsSoulseek => Kind == CommandSearchKind.Soulseek;
    public bool IsTrack => Kind == CommandSearchKind.Track;
}

/// <summary>Something the search can do. <paramref name="Words"/> are other names people may type for it.</summary>
public sealed record AppCommand(string Title, string Words, ICommand Command, Func<bool>? IsAvailable = null);

/// <summary>
/// The one search in the title bar: pages and actions, the library, and Soulseek. The order is fixed and
/// tracks are added at the end, so a result that arrives late never moves the line you are about to pick.
/// </summary>
public sealed class CommandSearchViewModel : INotifyPropertyChanged, IDisposable
{
    internal const int MaxCommands = 4;
    internal const int MaxTracks = 6;
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(150);

    private readonly IReadOnlyList<AppCommand> _commands;
    private readonly ILibraryService _library;
    private readonly Action<string> _showInLibrary;
    private readonly Action<string> _searchSoulseek;
    private readonly ILogger _logger;
    private CancellationTokenSource? _tracksCts;
    private string _query = string.Empty;
    private int _selectedIndex;
    private bool _isOpen;

    public CommandSearchViewModel(IReadOnlyList<AppCommand> commands, ILibraryService library,
        Action<string> showInLibrary, Action<string> searchSoulseek, ILogger logger)
    {
        (_commands, _library, _showInLibrary, _searchSoulseek, _logger) = (commands, library, showInLibrary, searchSoulseek, logger);
        CloseCommand = new RelayCommand(Close);
        RunCommand = new RelayCommand<CommandSearchItem>(Run);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<CommandSearchItem> Items { get; } = new();
    public ICommand CloseCommand { get; }
    public ICommand RunCommand { get; }

    /// <summary>The library lookup of the last query (tests wait for it).</summary>
    internal Task TracksTask { get; private set; } = Task.CompletedTask;

    public bool IsOpen
    {
        get => _isOpen;
        private set { if (_isOpen != value) { _isOpen = value; Raise(); } }
    }

    public string Query
    {
        get => _query;
        set
        {
            value ??= string.Empty;
            if (_query == value) return;
            _query = value;
            Raise();
            Refresh();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set { if (_selectedIndex != value) { _selectedIndex = value; Raise(); } }
    }

    public void Open()
    {
        if (IsOpen) return;
        _query = string.Empty;
        Raise(nameof(Query));
        Refresh();
        IsOpen = true;
    }

    public void Close()
    {
        CancelTracks();
        IsOpen = false;
    }

    /// <summary>Up and down, round the ends.</summary>
    public void Move(int step)
    {
        if (Items.Count > 0) SelectedIndex = (Math.Max(SelectedIndex, 0) + step + Items.Count) % Items.Count;
    }

    public void RunSelected()
    {
        if (SelectedIndex >= 0 && SelectedIndex < Items.Count) Run(Items[SelectedIndex]);
    }

    private void Run(CommandSearchItem? item)
    {
        if (item == null) return;
        Close();
        item.Run();
    }

    private void Refresh()
    {
        CancelTracks();
        var text = _query.Trim();
        Items.Clear();

        foreach (var c in MatchCommands(text).Take(text.Length == 0 ? int.MaxValue : MaxCommands))
            Items.Add(new CommandSearchItem(CommandSearchKind.Command, c.Title, string.Empty, () =>
            {
                if (c.Command.CanExecute(null)) c.Command.Execute(null);
            }));

        if (text.Length > 0)
        {
            Items.Add(new CommandSearchItem(CommandSearchKind.Library, $"Search the library for “{text}”", string.Empty, () => _showInLibrary(text)));
            Items.Add(new CommandSearchItem(CommandSearchKind.Soulseek, $"Search Soulseek for “{text}”", string.Empty, () => _searchSoulseek(text)));
        }

        _selectedIndex = -1; // the list was rebuilt: the first line is a new selection even at the same index
        SelectedIndex = Items.Count > 0 ? 0 : -1;

        if (text.Length >= 2)
        {
            _tracksCts = new CancellationTokenSource();
            TracksTask = AddTracksAsync(text, _tracksCts.Token);
        }
    }

    private IEnumerable<AppCommand> MatchCommands(string text)
    {
        var available = _commands.Where(c => c.IsAvailable?.Invoke() ?? true);
        if (text.Length == 0) return available;
        return available
            .Select(c => (Command: c, Rank: Rank(c, text)))
            .Where(m => m.Rank > 0)
            .OrderBy(m => m.Rank)
            .Select(m => m.Command);
    }

    /// <summary>1: the title starts with it. 2: a word of the title does. 3: another name does. 0: no match.</summary>
    private static int Rank(AppCommand c, string text)
    {
        if (c.Title.StartsWith(text, StringComparison.OrdinalIgnoreCase)) return 1;
        if (c.Title.Contains(" " + text, StringComparison.OrdinalIgnoreCase)) return 2;
        return (" " + c.Words).Contains(" " + text, StringComparison.OrdinalIgnoreCase) ? 3 : 0;
    }

    private async Task AddTracksAsync(string text, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TypingPause, ct);
            // The same query the Library page runs, so both find the same tracks.
            var found = await Task.Run(() => _library.GetPagedPlaylistTracksAsync(Guid.Empty, 0, MaxTracks, text), ct);
            if (ct.IsCancellationRequested) return;
            foreach (var t in found.Take(MaxTracks))
                Items.Add(new CommandSearchItem(CommandSearchKind.Track, t.Title, t.Artist, () => _showInLibrary($"{t.Artist} {t.Title}".Trim())));
        }
        catch (OperationCanceledException)
        {
            // intentional: the next key was typed, or the search closed.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Title bar search: the library lookup failed");
            if (!ct.IsCancellationRequested)
                Items.Add(new CommandSearchItem(CommandSearchKind.Library, "The library could not be searched", "Open it to try again", () => _showInLibrary(text)));
        }
    }

    private void CancelTracks()
    {
        _tracksCts?.Cancel();
        _tracksCts?.Dispose();
        _tracksCts = null;
    }

    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose() => CancelTracks();
}
