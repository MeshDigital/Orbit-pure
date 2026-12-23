using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;

/// <summary>
/// SNAP_ONLY=pageopen: how long the UI thread is blocked when a page is opened for the first time,
/// on a COPY of a real library (SNAP_DB=path to a copy; it is copied again into a throwaway profile,
/// so neither the live library nor the given copy is changed). SNAP_PAGE names the page (default
/// Analysis). Prints PAGEOPEN lines: the longest single UI-thread run and the total until quiet.
/// </summary>
static partial class AppSnapshots
{
    public static void PageOpen(string temp, int width, int height, Action pump)
    {
        var source = Environment.GetEnvironmentVariable("SNAP_DB")
            ?? throw new InvalidOperationException("SNAP_DB must point at a copy of a library database.");
        var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ORBIT", "library.db");
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(live), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SNAP_DB is the live library; pass a copy.");
        var page = Environment.GetEnvironmentVariable("SNAP_PAGE") ?? "Analysis";

        var profile = Path.Combine(temp, "pageopen-profile");
        Directory.CreateDirectory(profile);
        File.Copy(source, Path.Combine(profile, "library.db"));
        Environment.SetEnvironmentVariable("ORBIT_PROFILE_DIR", profile);
        Environment.SetEnvironmentVariable("ORBIT_DB_PATH", Path.Combine(profile, "library.db"));

        // SNAP_LOG=1: the app's own log lines, timestamped, to line them up with the PAGEOPEN timeline.
        if (Environment.GetEnvironmentVariable("SNAP_LOG") == "1")
            Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Information().MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
                .WriteTo.Sink(new TimestampedConsoleSink()).CreateLogger();
        var services = new ServiceCollection();
        SLSKDONET.App.ConfigureSharedServices(services);
        var provider = services.BuildServiceProvider();
        typeof(SLSKDONET.App).GetProperty(nameof(SLSKDONET.App.Services))!.SetValue(Application.Current, provider);
        Wait(Task.Run(() => provider.GetRequiredService<DatabaseService>().InitAsync()), pump);

        var config = provider.GetRequiredService<AppConfig>();
        (config.WindowWidth, config.WindowHeight) = (width, height);
        var main = provider.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = main, Width = width, Height = height };
        window.Show();
        main.IsInitializing = false;
        WorkstationSnapshots.Settle(pump, 500);
        main.ConnectionViewModel.IsLoginOverlayVisible = false;
        // As App.Bootstrap does once startup finishes (SNAP_NO_PRELOAD=1 measures without it).
        if (Environment.GetEnvironmentVariable("SNAP_NO_PRELOAD") != "1")
            _ = provider.GetRequiredService<SLSKDONET.ViewModels.LibraryViewModel>().EnsureProjectsLoadedAsync();
        WorkstationSnapshots.Settle(pump, 8000);

        // What the user sees, sampled after every pump: printed whenever it changes.
        Func<string> state = () => "";
        if (page == "Library" && provider.GetService<SLSKDONET.ViewModels.LibraryViewModel>() is { } lib)
            state = () => $"projects {lib.Projects.AllProjects?.Count ?? 0}, tree {lib.Projects.RootTreeNodes.Count}, selected '{lib.Projects.SelectedProject?.SourceTitle}', tracks {lib.Tracks.FilteredTracks.Count}";
        var lastState = state();
        Console.WriteLine($"PAGEOPEN before: {lastState}");
        Console.WriteLine($"PAGEOPEN navigating to {page} at {DateTime.Now:HH:mm:ss.fff}");
        var longest = TimeSpan.Zero;
        var busy = TimeSpan.Zero;
        var clock = Stopwatch.StartNew();
        var lastBusy = TimeSpan.Zero;
        provider.GetRequiredService<INavigationService>().NavigateTo(page);
        while (clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            var run = Stopwatch.StartNew();
            Dispatcher.UIThread.RunJobs();
            run.Stop();
            busy += run.Elapsed;
            if (run.Elapsed > longest) longest = run.Elapsed;
            if (run.Elapsed > TimeSpan.FromMilliseconds(50))
            {
                Console.WriteLine($"PAGEOPEN  run {run.Elapsed.TotalMilliseconds:F0} ms at {clock.Elapsed.TotalSeconds:F1} s");
                lastBusy = clock.Elapsed;
            }
            var render = Stopwatch.StartNew();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (render.Elapsed > TimeSpan.FromMilliseconds(100))
                Console.WriteLine($"PAGEOPEN  render {render.Elapsed.TotalMilliseconds:F0} ms at {clock.Elapsed.TotalSeconds:F1} s");
            var now = state();
            if (now != lastState)
            {
                Console.WriteLine($"PAGEOPEN  {clock.Elapsed.TotalSeconds:F2} s: {now}");
                lastState = now;
                lastBusy = clock.Elapsed;
            }
            if (clock.Elapsed - lastBusy > TimeSpan.FromSeconds(10)) break;
            Thread.Sleep(10);
        }
        if (page == "Analysis" && provider.GetService<SLSKDONET.ViewModels.AnalysisPageViewModel>() is { } analysis)
        {
            Console.WriteLine($"PAGEOPEN Analysis tracks {analysis.TotalTrackCount}, incomplete {analysis.IncompleteAnalysisTrackCount}, analysed {analysis.AnalyzedTrackCount}");
            foreach (var g in analysis.IncompleteAnalysisTracks.SelectMany(t => t.IncompleteAnalysisSummary.Split(" • ")).GroupBy(r => r).OrderByDescending(g => g.Count()).Take(8))
                Console.WriteLine($"PAGEOPEN   reason '{g.Key}': {g.Count()}");
        }
        Console.WriteLine($"PAGEOPEN {page}: longest UI-thread run {longest.TotalMilliseconds:F0} ms, busy {busy.TotalMilliseconds:F0} ms");
        window.Close();
    }

    private sealed class TimestampedConsoleSink : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent e)
        {
            var source = e.Properties.TryGetValue("SourceContext", out var s) ? s.ToString().Trim('"') : "";
            Console.WriteLine($"LOG {e.Timestamp:HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {source}: {e.RenderMessage()}");
        }
    }
}
