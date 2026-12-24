using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace SLSKDONET.Views.Avalonia;

/// <summary>Whether ORBIT animates. One object for the whole app; Motion.axaml binds every window to it.</summary>
public sealed class MotionState : INotifyPropertyChanged
{
    private bool _isOn = true;

    public bool IsOn
    {
        get => _isOn;
        internal set
        {
            if (_isOn == value) return;
            _isOn = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOn)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Switches all of ORBIT's movement (<c>Themes/Motion.axaml</c>) on or off, in every window at once.</summary>
public static class Motion
{
    public static MotionState State { get; } = new();

    /// <summary>Reduced when the setting says so, or when animation effects are off in Windows.</summary>
    public static void Apply(bool reduceSetting) => State.IsOn = !reduceSetting && SystemAnimates();

    /// <summary>What the styles read: <see cref="State"/>, inherited from the window.</summary>
    public static readonly AttachedProperty<bool> IsOnProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, bool>("IsOn", typeof(Motion), defaultValue: true, inherits: true);

    public static bool GetIsOn(StyledElement element) => element.GetValue(IsOnProperty);
    public static void SetIsOn(StyledElement element, bool value) => element.SetValue(IsOnProperty, value);

    /// <summary>Keeps <see cref="IsShownProperty"/> up to date on this element. Set on the few that pulse.</summary>
    public static readonly AttachedProperty<bool> WatchShownProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("WatchShown", typeof(Motion));

    /// <summary>On screen as far as visibility goes: the element and every parent are visible.</summary>
    public static readonly AttachedProperty<bool> IsShownProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("IsShown", typeof(Motion));

    public static bool GetWatchShown(Visual element) => element.GetValue(WatchShownProperty);
    public static void SetWatchShown(Visual element, bool value) => element.SetValue(WatchShownProperty, value);
    public static bool GetIsShown(Visual element) => element.GetValue(IsShownProperty);

    private static readonly ConditionalWeakTable<Visual, ShownWatcher> Watchers = new();

    static Motion() => WatchShownProperty.Changed.AddClassHandler<Visual>((visual, e) =>
    {
        if (e.GetNewValue<bool>()) Watchers.GetValue(visual, v => new ShownWatcher(v)).Start();
        else if (Watchers.TryGetValue(visual, out var watcher)) watcher.Stop();
    });

    private sealed class ShownWatcher(Visual target)
    {
        private readonly List<Visual> _path = new();

        public void Start()
        {
            Stop();
            target.AttachedToVisualTree += OnAttached;
            target.DetachedFromVisualTree += OnDetached;
            Follow();
        }

        public void Stop()
        {
            target.AttachedToVisualTree -= OnAttached;
            target.DetachedFromVisualTree -= OnDetached;
            Release();
        }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Follow();
        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Release();

        private void Follow()
        {
            Release();
            if (!target.IsAttachedToVisualTree()) return;
            _path.AddRange(target.GetSelfAndVisualAncestors());
            foreach (var visual in _path) visual.PropertyChanged += OnChanged;
            Update();
        }

        private void Release()
        {
            foreach (var visual in _path) visual.PropertyChanged -= OnChanged;
            _path.Clear();
            Update();
        }

        private void OnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty) Update();
        }

        private void Update() => target.SetValue(IsShownProperty, _path.Count > 0 && _path.All(v => v.IsVisible));
    }

    /// <summary>Windows: Settings → Accessibility → Visual effects → Animation effects. Elsewhere: yes.</summary>
    private static bool SystemAnimates()
    {
        const uint getClientAreaAnimation = 0x1042;
        return !OperatingSystem.IsWindows() || !SystemParametersInfo(getClientAreaAnimation, 0, out var on, 0) || on != 0;
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
}

/// <summary>
/// The new page fades in while rising a few pixels; the old one goes at once. Two pages are never drawn
/// together, so a heavy page costs no more than showing it.
/// </summary>
public sealed class PageEnterTransition : IPageTransition
{
    private const double RisePixels = 8;
    private const double StartOpacity = 0.3; // from 0 the page area is empty for a moment

    private static readonly Animation Enter = new()
    {
        Duration = TimeSpan.FromMilliseconds(200),
        Easing = new CubicEaseOut(),
        Children =
        {
            new KeyFrame
            {
                Cue = new Cue(0),
                Setters = { new Setter(Visual.OpacityProperty, StartOpacity), new Setter(TranslateTransform.YProperty, RisePixels) },
            },
            new KeyFrame
            {
                Cue = new Cue(1),
                Setters = { new Setter(Visual.OpacityProperty, 1d), new Setter(TranslateTransform.YProperty, 0d) },
            },
        },
    };

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (from is not null) from.IsVisible = false;
        if (to is null) return;
        to.IsVisible = true;
        if (!cancellationToken.IsCancellationRequested) await Enter.RunAsync(to, cancellationToken);
    }
}
