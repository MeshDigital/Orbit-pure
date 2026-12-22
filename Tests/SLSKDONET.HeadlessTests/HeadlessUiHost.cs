using System;
using System.Collections.Generic;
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
using Avalonia.Interactivity;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
        // Headless popups are drawn inside this window, so the tooltip of the button the mouse rests on opened on top
        // of it and swallowed the next click (seen on slow Windows CI runs). In the app a tooltip is its own window.
        ToolTip.SetServiceEnabled(Window, false);
        Window.Show();
        MainVm.IsInitializing = false;
        MainVm.ConnectionViewModel.IsLoginOverlayVisible = false;

        Router.Attach(Window);
        foreach (var tcc in Window.GetVisualDescendants().OfType<TransitioningContentControl>())
            tcc.PageTransition = null;
        PumpUi(15);
    }

    public void Reset()
    {
        Mapping.LoadProfile(KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault));
        MainVm.KeyboardOverlay.Hide();
        MainVm.ConnectionViewModel.IsLoginOverlayVisible = false;
        MainVm.Sidebar.CloseCommand.Execute().Subscribe();
        MainVm.PlayerViewModel.IsExpandedPlayerOpen = false;
        MainVm.PlayerViewModel.IsPlaying = false;
        MainVm.PlayerViewModel.CurrentTrack = null;
        MainVm.PlayerViewModel.IsPlayerVisible = true;
        Navigation.NavigateTo("Home");
        PumpUi(10);
        Window.UpdateLayout();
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

    public void PressKey(Key key, KeyModifiers modifiers = KeyModifiers.None, InputElement? _ = null)
    {
        var physical = ToPhysicalKey(key);
        var rawMods = ToRawInputModifiers(modifiers);
        Window.KeyPressQwerty(physical, rawMods);
        PumpUi(3);
        Window.KeyReleaseQwerty(physical, rawMods);
        PumpUi(5);
    }

    public void FlushRenderFrames(int frames = 2)
    {
        for (int i = 0; i < frames; i++)
        {
            bool frameDone = false;
            Window.RequestAnimationFrame(_ => frameDone = true);
            var deadline = DateTime.UtcNow.AddMilliseconds(250);
            while (!frameDone && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                if (!frameDone)
                    Thread.Sleep(5);
            }
            Dispatcher.UIThread.RunJobs();
        }
    }

    public void ClickControl(Control control)
    {
        PumpUi(5);
        Window.UpdateLayout();
        FlushRenderFrames(2);
        Window.UpdateLayout();
        if (control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
            throw new InvalidOperationException($"Control {control.GetType().Name} has empty bounds ({control.Bounds}).");
        var center = new Point(control.Bounds.Width / 2, control.Bounds.Height / 2);
        var pt = control.TranslatePoint(center, Window)
            ?? throw new InvalidOperationException($"Control {control.GetType().Name} is not attached to MainWindow.");

        // Hit testing reads the rendered scene, which lags behind the visual tree until a render frame
        // has committed it. A control that just became visible (an overlay opening) can be missed on a
        // slow CI runner, so give the renderer more frames before deciding the click is blocked.
        var hit = Window.InputHitTest(pt) as Visual;
        bool HitInside(Visual? v) => v != null &&
            (ReferenceEquals(v, control) || v.GetVisualAncestors().Any(a => ReferenceEquals(a, control)));
        bool hitInsideControl = HitInside(hit);
        var hitDeadline = DateTime.UtcNow.AddSeconds(3);
        while (!hitInsideControl && DateTime.UtcNow < hitDeadline)
        {
            FlushRenderFrames(1);
            Window.UpdateLayout();
            hit = Window.InputHitTest(pt) as Visual;
            hitInsideControl = HitInside(hit);
        }
        if (!hitInsideControl)
        {
            var chain = hit == null
                ? "<null>"
                : string.Join(" -> ", new[] { hit }.Concat(hit.GetVisualAncestors())
                    .Select(v => $"{v.GetType().Name}(Name='{v.Name}',Z={v.ZIndex},Vis={v.IsVisible})"));
            var tip = ToolTip.GetTip(control);
            throw new InvalidOperationException(
                $"InputHitTest at {pt} for {control.GetType().Name} (Tip='{tip}', Bounds={control.Bounds}, Win={Window.Bounds}) hit {chain} instead.");
        }

        int buttonClicks = 0;
        var button = control as Button;
        EventHandler<RoutedEventArgs>? onClick = null;
        if (button != null)
        {
            onClick = (_, _) => buttonClicks++;
            button.AddHandler(Button.ClickEvent, onClick);
        }

        try
        {
            Window.MouseMove(pt, RawInputModifiers.None);
            PumpUi(1);
            Window.MouseDown(pt, MouseButton.Left, RawInputModifiers.None);
            PumpUi(2);
            Window.MouseUp(pt, MouseButton.Left, RawInputModifiers.None);
            PumpUi(5);
        }
        finally
        {
            if (button != null && onClick != null)
                button.RemoveHandler(Button.ClickEvent, onClick);
        }

        if (button != null && button.IsEffectivelyEnabled && buttonClicks == 0)
        {
            var tip = ToolTip.GetTip(control);
            var hitAfter = Window.InputHitTest(pt) as Visual;
            throw new InvalidOperationException(
                $"ClickControl fired 0 Button.ClickEvent(s) on {button.GetType().Name} (Tip='{tip}', Bounds={button.Bounds}, IsPointerOver={button.IsPointerOver}, Enabled={button.IsEffectivelyEnabled}) at {pt}; InputHitTest={hitAfter?.GetType().Name}.");
        }
    }

    private static RawInputModifiers ToRawInputModifiers(KeyModifiers modifiers)
    {
        var raw = RawInputModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Control)) raw |= RawInputModifiers.Control;
        if (modifiers.HasFlag(KeyModifiers.Shift)) raw |= RawInputModifiers.Shift;
        if (modifiers.HasFlag(KeyModifiers.Alt)) raw |= RawInputModifiers.Alt;
        if (modifiers.HasFlag(KeyModifiers.Meta)) raw |= RawInputModifiers.Meta;
        return raw;
    }

    private static PhysicalKey ToPhysicalKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => (PhysicalKey)((int)PhysicalKey.A + (key - Key.A)),
        >= Key.D0 and <= Key.D9 => (PhysicalKey)((int)PhysicalKey.Digit0 + (key - Key.D0)),
        >= Key.NumPad0 and <= Key.NumPad9 => (PhysicalKey)((int)PhysicalKey.NumPad0 + (key - Key.NumPad0)),
        >= Key.F1 and <= Key.F12 => (PhysicalKey)((int)PhysicalKey.F1 + (key - Key.F1)),
        Key.Space => PhysicalKey.Space,
        Key.Left => PhysicalKey.ArrowLeft,
        Key.Right => PhysicalKey.ArrowRight,
        Key.Up => PhysicalKey.ArrowUp,
        Key.Down => PhysicalKey.ArrowDown,
        Key.OemOpenBrackets => PhysicalKey.BracketLeft,
        Key.OemCloseBrackets => PhysicalKey.BracketRight,
        Key.OemComma => PhysicalKey.Comma,
        Key.OemPeriod => PhysicalKey.Period,
        Key.OemPlus => PhysicalKey.Equal,
        Key.OemMinus => PhysicalKey.Minus,
        Key.Escape => PhysicalKey.Escape,
        Key.Enter => PhysicalKey.Enter,
        Key.Tab => PhysicalKey.Tab,
        Key.Back => PhysicalKey.Backspace,
        Key.Delete => PhysicalKey.Delete,
        Key.Home => PhysicalKey.Home,
        Key.End => PhysicalKey.End,
        Key.PageUp => PhysicalKey.PageUp,
        Key.PageDown => PhysicalKey.PageDown,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unsupported headless test key"),
    };
}
