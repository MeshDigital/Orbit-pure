using System;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.VisualTree;
using ReactiveUI;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// Shows the shared player's playhead on a <see cref="WaveformControl"/> whenever the waveform's track is
/// the one playing: as the current track, or as the track mixing in. Set
/// <c>controls:LivePlayhead.TrackHash="{Binding GlobalId}"</c> on a waveform whose <c>Progress</c> isn't
/// bound to anything else. When the track stops being the playing one, the line goes back to the start.
/// </summary>
public static class LivePlayhead
{
    public static readonly AttachedProperty<string?> TrackHashProperty =
        AvaloniaProperty.RegisterAttached<WaveformControl, string?>("TrackHash", typeof(LivePlayhead));

    private static readonly AttachedProperty<IDisposable?> SubscriptionProperty =
        AvaloniaProperty.RegisterAttached<WaveformControl, IDisposable?>("Subscription", typeof(LivePlayhead));

    static LivePlayhead()
    {
        TrackHashProperty.Changed.AddClassHandler<WaveformControl>((control, _) => Resubscribe(control));
    }

    public static string? GetTrackHash(WaveformControl control) => control.GetValue(TrackHashProperty);
    public static void SetTrackHash(WaveformControl control, string? value) => control.SetValue(TrackHashProperty, value);

    /// <summary>The clock views read; set by tests, otherwise taken from the app's services.</summary>
    internal static NowPlayingClock? ClockOverride { get; set; }

    private static NowPlayingClock? Clock =>
        ClockOverride ?? (Application.Current as App)?.Services?.GetService<NowPlayingClock>();

    private static void Resubscribe(WaveformControl control)
    {
        control.GetValue(SubscriptionProperty)?.Dispose();
        control.SetValue(SubscriptionProperty, null);
        control.AttachedToVisualTree -= OnAttached;
        control.DetachedFromVisualTree -= OnDetached;

        if (string.IsNullOrEmpty(GetTrackHash(control))) return;
        control.AttachedToVisualTree += OnAttached;
        control.DetachedFromVisualTree += OnDetached;
        if (control.GetVisualRoot() is not null) Start(control);
    }

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is WaveformControl control) Start(control);
    }

    private static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not WaveformControl control) return;
        control.GetValue(SubscriptionProperty)?.Dispose();
        control.SetValue(SubscriptionProperty, null);
    }

    private static void Start(WaveformControl control)
    {
        control.GetValue(SubscriptionProperty)?.Dispose();
        if (Clock is not { } clock) return;
        bool shown = false;
        var subscription = clock.Samples
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(sample =>
            {
                if (sample.FractionOf(GetTrackHash(control)) is { } fraction)
                {
                    control.Progress = (float)fraction;
                    shown = true;
                }
                else if (shown)
                {
                    control.Progress = 0f;
                    shown = false;
                }
            });
        control.SetValue(SubscriptionProperty, subscription);
    }
}
