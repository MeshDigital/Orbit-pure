using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Services;
using SLSKDONET.Services.Statistics;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Statistics;

/// <summary>One bar on the Statistics page.</summary>
public sealed record StatBar(string Label, string Value, double Share, string Tip)
{
    /// <summary>Height of an upright bar; a filled bar never disappears next to a very tall one.</summary>
    public double Height => Share <= 0 ? 0 : Math.Max(2, Share * 96);
}

public sealed record StatFact(string Label, string Value, string? Tip = null);

/// <summary>The Statistics page: what is in the library, and the state of its database.</summary>
public sealed class StatisticsViewModel : ReactiveObject
{
    private readonly LibraryStatisticsService _service;
    private readonly ILogger<StatisticsViewModel> _logger;

    public StatisticsViewModel(LibraryStatisticsService service, ILogger<StatisticsViewModel> logger, INavigationService? navigation = null)
    {
        _service = service;
        _logger = logger;
        RefreshCommand = new AsyncRelayCommand(LoadAsync);
        OpenImportCommand = new RelayCommand(() => navigation?.NavigateTo("Import"), () => navigation != null);
        OpenBackupCommand = new RelayCommand(() => navigation?.NavigateTo("Vault"), () => navigation != null);
    }

    public ICommand RefreshCommand { get; }
    public ICommand OpenImportCommand { get; }
    public ICommand OpenBackupCommand { get; }

    private bool _isLoading;
    public bool IsLoading { get => _isLoading; private set { this.RaiseAndSetIfChanged(ref _isLoading, value); RaiseState(); } }

    private string? _error;
    public string? Error { get => _error; private set { this.RaiseAndSetIfChanged(ref _error, value); RaiseState(); } }

    private bool _isLoaded;
    private int _tracks;
    public bool HasError => Error != null;
    public bool ShowFirstLoad => IsLoading && !_isLoaded;
    public bool ShowEmpty => _isLoaded && !HasError && _tracks == 0;
    public bool ShowTracks => _isLoaded && !HasError && _tracks > 0;
    public bool ShowDatabase => _isLoaded && !HasError;

    private string _status = "";
    public string Status { get => _status; private set => this.RaiseAndSetIfChanged(ref _status, value); }

    public IReadOnlyList<StatFact> Totals { get; private set; } = Array.Empty<StatFact>();
    public IReadOnlyList<StatBar> Tempo { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Keys { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Energy { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Added { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Decades { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Formats { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Genres { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Artists { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatBar> Readiness { get; private set; } = Array.Empty<StatBar>();
    public IReadOnlyList<StatFact> DatabaseFacts { get; private set; } = Array.Empty<StatFact>();
    public IReadOnlyList<StatBar> Tables { get; private set; } = Array.Empty<StatBar>();
    public string TablesNote { get; private set; } = "";
    public string DatabasePath { get; private set; } = "";

    public bool HasTempo => Tempo.Count > 0;
    public bool HasKeys => Keys.Any(k => k.Share > 0);
    public bool HasEnergy => Energy.Any(k => k.Share > 0);
    public bool HasGenres => Genres.Count > 0;
    public bool HasDecades => Decades.Count > 0;

    private Task? _load;
    /// <summary>Counts again. While a count runs, a second request joins it.</summary>
    public Task LoadAsync() => _load is { IsCompleted: false } ? _load : _load = LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        IsLoading = true;
        try
        {
            var tracksTask = _service.LoadTracksAsync();
            var databaseTask = _service.LoadDatabaseAsync();
            await Task.WhenAll(tracksTask, databaseTask);
            Show(await tracksTask, await databaseTask, DateTime.UtcNow);
            _isLoaded = true;
            Error = null;
            Status = $"Counted at {DateTime.Now.ToString("HH:mm", NumFormat.Culture)}";
            this.RaisePropertyChanged(string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not count the library for the Statistics page");
            Error = "Couldn't read the library database. The log has the details.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal void Show(TrackStatistics t, DatabaseStatistics d, DateTime nowUtc)
    {
        _tracks = t.Tracks;
        Totals = new StatFact[]
        {
            new("Tracks", CountFormat.N(t.Tracks)),
            new("Playing time", PlayingTime(t.PlayingSeconds)),
            new("Artists", CountFormat.N(t.Artists)),
            new("Playlists", CountFormat.N(t.Playlists)),
            new("Music size, about", NumFormat.Size(t.EstimatedBytes), "Worked out from length and bitrate, not measured on disk"),
        };
        Tempo = Bars(t.Tempo, b => $"{b.Label}–{CountFormat.N(int.Parse(b.Label, NumFormat.Culture) + 4)} BPM")
            // Only every second step is written under the bars; all of them would run together in a small window.
            .Select(b => int.Parse(b.Label, NumFormat.Culture) % 10 == 0 ? b : b with { Label = " " }).ToList();
        Keys = Bars(t.Keys, b => b.Label);
        Energy = Bars(t.Energy, b => $"Energy {b.Label}");
        Added = Bars(t.AddedPerMonth, b => b.Label);
        Decades = Bars(t.Decades, b => b.Label);
        Formats = Shares(t.Formats, t.Tracks);
        Genres = Bars(t.Genres, b => b.Label);
        Artists = Bars(t.TopArtists, b => b.Label);
        Readiness = Shares(t.Readiness, t.Tracks);

        DatabasePath = d.Path;
        DatabaseFacts = new StatFact[]
        {
            new("Database size", NumFormat.Size(d.FileBytes), d.Path),
            new("Waiting to be written", NumFormat.Size(d.PendingBytes), "Recent changes SQLite keeps in a side file until it folds them in"),
            new("Reusable space", NumFormat.Size(d.ReusableBytes), "Left by deleted rows. ORBIT gives it back in its weekly clean-up"),
            new("Last clean-up", Ago(d.LastCleanUpUtc, nowUtc)),
            new("Last local backup", Ago(d.LastBackupUtc, nowUtc)),
            new("Local backups", d.BackupCount == 0 ? "None" : $"{CountFormat.N(d.BackupCount)} · {NumFormat.Size(d.BackupBytes)}"),
        };
        var filled = d.Tables.Where(x => x.Rows > 0).ToList();
        double most = filled.Count > 0 ? filled[0].Rows : 1;
        Tables = filled.Take(12).Select(x => new StatBar(FriendlyTable(x.Table), CountFormat.N(x.Rows), x.Rows / most, $"Table {x.Table}")).ToList();
        TablesNote = $"{CountFormat.Of(d.Tables.Sum(x => x.Rows), "row")} in {CountFormat.Of(d.Tables.Count, "table")}"
            + (filled.Count > 12 ? ", the 12 largest shown" : "");
    }

    /// <summary>Longest bar = the largest count.</summary>
    private static IReadOnlyList<StatBar> Bars(IReadOnlyList<StatCount> counts, Func<StatCount, string> name)
    {
        double most = Math.Max(1, counts.Count == 0 ? 1 : counts.Max(c => c.Count));
        return counts.Select(c => new StatBar(c.Label, CountFormat.N(c.Count), c.Count / most, $"{name(c)}: {CountFormat.Of(c.Count, "track")}")).ToList();
    }

    /// <summary>Full bar = every track.</summary>
    private static IReadOnlyList<StatBar> Shares(IReadOnlyList<StatCount> counts, int total) => counts
        .Select(c =>
        {
            double share = total > 0 ? (double)c.Count / total : 0;
            return new StatBar(c.Label, NumFormat.Percent(share), share, $"{c.Label}: {CountFormat.N(c.Count)} of {CountFormat.Of(total, "track")}");
        }).ToList();

    internal static string PlayingTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalDays >= 1 ? $"{CountFormat.N((int)t.TotalDays)} d {t.Hours} h" : $"{t.Hours} h {t.Minutes} min";
    }

    internal static string Ago(DateTime? whenUtc, DateTime nowUtc)
    {
        if (whenUtc is not { } when) return "Never";
        var age = nowUtc - when;
        if (age.TotalHours < 1) return "Just now";
        if (age.TotalDays < 1) return $"{CountFormat.Of((int)age.TotalHours, "hour")} ago";
        return $"{CountFormat.Of((int)age.TotalDays, "day")} ago";
    }

    /// <summary>"PlaylistTracks" → "Playlist tracks"; the names people would not recognise get a plain one.</summary>
    internal static string FriendlyTable(string table) => table switch
    {
        "Projects" => "Playlists",
        "LibraryEntries" => "Library tracks",
        "PlaylistTracks" => "Tracks in playlists",
        "Tracks" => "Known tracks",
        "TechnicalDetails" => "Track details",
        _ when table.Contains('_') => char.ToUpperInvariant(table[0]) + table[1..].Replace('_', ' '),
        _ => string.Concat(table.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(table[i - 1]) ? $" {char.ToLowerInvariant(c)}" : c.ToString())),
    };

    private void RaiseState()
    {
        this.RaisePropertyChanged(nameof(HasError));
        this.RaisePropertyChanged(nameof(ShowFirstLoad));
        this.RaisePropertyChanged(nameof(ShowEmpty));
        this.RaisePropertyChanged(nameof(ShowTracks));
        this.RaisePropertyChanged(nameof(ShowDatabase));
    }
}
