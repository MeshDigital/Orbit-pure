using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Data;
using SLSKDONET.Services;
using SLSKDONET.Services.Input;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// Owns one isolated Avalonia headless session on a single dedicated UI thread so
/// <see cref="Dispatcher.UIThread"/> and <see cref="MainWindow"/> never hop across xUnit
/// thread-pool threads or interfere with non-UI unit tests in <c>SLSKDONET.Tests</c>.
/// </summary>
public static class HeadlessUiHost
{
    private static readonly BlockingCollection<Action> _queue = new();
    private static readonly object _startLock = new();
    private static bool _started;
    private static HeadlessSession? _session;
    private static Exception? _startupFailure;
    private static readonly ManualResetEventSlim _ready = new(false);
    private static Thread? _uiThread;

    private static void EnsureStarted()
    {
        if (_started)
        {
            _ready.Wait();
            if (_startupFailure != null)
                ExceptionDispatchInfo.Capture(_startupFailure).Throw();
            return;
        }

        lock (_startLock)
        {
            if (_started)
            {
                _ready.Wait();
                if (_startupFailure != null)
                    ExceptionDispatchInfo.Capture(_startupFailure).Throw();
                return;
            }

            _started = true;
            _uiThread = new Thread(UiThreadLoop)
            {
                IsBackground = true,
                Name = "AvaloniaHeadlessUi",
            };
            if (OperatingSystem.IsWindows())
                _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();
        }

        _ready.Wait();
        if (_startupFailure != null)
            ExceptionDispatchInfo.Capture(_startupFailure).Throw();
    }

    private static void UiThreadLoop()
    {
        try
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "orbit-headless-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, tempRoot);
            Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, Path.Combine(tempRoot, "library.db"));

            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch
                {
                    /* best-effort temp cleanup */
                }
            };

            AppBuilder.Configure<SLSKDONET.App>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseReactiveUI()
                .SetupWithoutStarting();

            var services = new ServiceCollection();
            SLSKDONET.App.ConfigureSharedServices(services);
            var provider = services.BuildServiceProvider();

            typeof(SLSKDONET.App)
                .GetProperty(nameof(SLSKDONET.App.Services))!
                .SetValue(Application.Current, provider);

            var session = new HeadlessSession(provider);
            session.WaitFor(provider.GetRequiredService<DatabaseService>().InitAsync());
            session.InitializeWindow();
            _session = session;
        }
        catch (Exception ex)
        {
            _startupFailure = ex;
        }
        finally
        {
            _ready.Set();
        }

        foreach (var work in _queue.GetConsumingEnumerable())
        {
            work();
        }
    }

    public static void Run(Action<HeadlessSession> action)
    {
        EnsureStarted();
        var session = _session ?? throw new InvalidOperationException("Headless session failed to initialize.");

        if (Thread.CurrentThread == _uiThread)
        {
            action(session);
            return;
        }

        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);
        _queue.Add(() =>
        {
            try
            {
                action(session);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                done.Set();
            }
        });

        if (!done.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Timed out waiting for headless UI work item (30s).");

        if (captured != null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }
}

public sealed class HeadlessSession
{
    public ServiceProvider Provider { get; }
    public MainViewModel MainVm { get; private set; } = null!;
    public MainWindow Window { get; private set; } = null!;
    public KeyboardEventRouter Router { get; private set; } = null!;
    public IKeyboardMappingService Mapping { get; private set; } = null!;
    public INavigationService Navigation { get; private set; } = null!;

    internal HeadlessSession(ServiceProvider provider)
    {
        Provider = provider;
    }

    internal void InitializeWindow()
    {
        MainVm = Provider.GetRequiredService<MainViewModel>();
        Mapping = Provider.GetRequiredService<IKeyboardMappingService>();
        Router = Provider.GetRequiredService<KeyboardEventRouter>();
        Navigation = Provider.GetRequiredService<INavigationService>();

        Window = new MainWindow { DataContext = MainVm, Width = 1280, Height = 800 };
        Window.Show();
        MainVm.IsInitializing = false;
        MainVm.ConnectionViewModel.IsLoginOverlayVisible = false;

        Router.Attach(Window);
        PumpUi(15);
    }

    public void Reset()
    {
        Mapping.LoadProfile(KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault));
        MainVm.KeyboardOverlay.Hide();
        MainVm.PlayerViewModel.IsPlaying = false;
        Navigation.NavigateTo("Home");
        PumpUi(10);
    }

    public void PumpUi(int iterations = 10)
    {
        for (int i = 0; i < iterations; i++)
            Dispatcher.UIThread.RunJobs();
    }

    public void WaitFor(Task task, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (task.IsCompleted)
                break;
            if (sw.Elapsed > limit)
                throw new TimeoutException($"Timed out waiting for async task after {limit.TotalSeconds:0.#}s.");
            Thread.Sleep(5);
        }

        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    public void PressKey(Key key, KeyModifiers modifiers = KeyModifiers.None, InputElement? target = null)
    {
        var dest = target ?? (Window.FocusManager?.GetFocusedElement() as InputElement) ?? Window;
        var args = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
            Source = dest,
        };
        dest.RaiseEvent(args);
        PumpUi(5);
    }
}
