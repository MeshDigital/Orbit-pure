using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Models;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Timeline;
using SkiaSharp;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;

namespace SLSKDONET.Views.Avalonia.Controls
{
    public class WaveformControl : Control
    {
        public static readonly StyledProperty<WaveformAnalysisData> WaveformDataProperty =
            AvaloniaProperty.Register<WaveformControl, WaveformAnalysisData>(nameof(WaveformData));

        public WaveformAnalysisData WaveformData
        {
            get => GetValue(WaveformDataProperty);
            set => SetValue(WaveformDataProperty, value);
        }

        public static readonly StyledProperty<float> ProgressProperty =
            AvaloniaProperty.Register<WaveformControl, float>(nameof(Progress), 0f);

        public float Progress
        {
            get => GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        public static readonly StyledProperty<bool> IsRollingProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(IsRolling), false);

        public bool IsRolling
        {
            get => GetValue(IsRollingProperty);
            set => SetValue(IsRollingProperty, value);
        }

        public static readonly StyledProperty<IBrush?> PlayheadBrushProperty =
            AvaloniaProperty.Register<WaveformControl, IBrush?>(nameof(PlayheadBrush), Brushes.White);

        public IBrush? PlayheadBrush
        {
            get => GetValue(PlayheadBrushProperty);
            set => SetValue(PlayheadBrushProperty, value);
        }

        public static readonly StyledProperty<double?> TriggerPointSecondsProperty =
            AvaloniaProperty.Register<WaveformControl, double?>(nameof(TriggerPointSeconds));

        /// <summary>
        /// Fixed marker for "where this side's mix actually starts/ends" (Mix Transition Editor),
        /// drawn as a persistent flag independent of playback Progress — previously the trigger
        /// point and the played-progress playhead were the same line, so there was no way to see
        /// where the trigger point was once playback moved past or before it, or before playback
        /// started at all. Null hides the marker (every caller except the Mix editor).
        /// </summary>
        public double? TriggerPointSeconds
        {
            get => GetValue(TriggerPointSecondsProperty);
            set => SetValue(TriggerPointSecondsProperty, value);
        }

        public static readonly StyledProperty<System.Windows.Input.ICommand?> SeekCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(SeekCommand));

        public System.Windows.Input.ICommand? SeekCommand
        {
            get => GetValue(SeekCommandProperty);
            set => SetValue(SeekCommandProperty, value);
        }

        // Band Properties (Low, Mid, High) for RGB rendering
        public static readonly StyledProperty<byte[]?> LowBandProperty = AvaloniaProperty.Register<WaveformControl, byte[]?>(nameof(LowBand));
        public byte[]? LowBand { get => GetValue(LowBandProperty); set => SetValue(LowBandProperty, value); }
        public static readonly StyledProperty<byte[]?> MidBandProperty = AvaloniaProperty.Register<WaveformControl, byte[]?>(nameof(MidBand));
        public byte[]? MidBand { get => GetValue(MidBandProperty); set => SetValue(MidBandProperty, value); }
        public static readonly StyledProperty<byte[]?> HighBandProperty = AvaloniaProperty.Register<WaveformControl, byte[]?>(nameof(HighBand));
        public byte[]? HighBand { get => GetValue(HighBandProperty); set => SetValue(HighBandProperty, value); }

        public static readonly StyledProperty<IBrush?> ForegroundProperty = AvaloniaProperty.Register<WaveformControl, IBrush?>(nameof(Foreground));
        public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
        public static readonly StyledProperty<IBrush?> BackgroundProperty = AvaloniaProperty.Register<WaveformControl, IBrush?>(nameof(Background));
        public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }

        public static readonly StyledProperty<System.Collections.Generic.IEnumerable<OrbitCue>?> CuesProperty =
            AvaloniaProperty.Register<WaveformControl, System.Collections.Generic.IEnumerable<OrbitCue>?>(nameof(Cues));

        public System.Collections.Generic.IEnumerable<OrbitCue>? Cues
        {
            get => GetValue(CuesProperty);
            set => SetValue(CuesProperty, value);
        }

        /// <summary>Whether a pointer-down hit on a cue marker starts a drag (CueForge's normal
        /// "reposition this cue" behavior). Default true preserves existing behavior everywhere
        /// this control is already used. A consumer that only wants click-to-select (e.g. the Mix
        /// transition editor picking a cue as a trigger point, never rewriting the track's real
        /// shared CuePointEntity row) sets this false — CueClickedCommand still fires on the
        /// initial hit either way, only the drag-and-persist path is suppressed.</summary>
        public static readonly StyledProperty<bool> CuesAreDraggableProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(CuesAreDraggable), defaultValue: true);

        public bool CuesAreDraggable
        {
            get => GetValue(CuesAreDraggableProperty);
            set => SetValue(CuesAreDraggableProperty, value);
        }

        public static readonly StyledProperty<System.Collections.Generic.IEnumerable<PhraseSegment>?> PhraseSegmentsProperty =
            AvaloniaProperty.Register<WaveformControl, System.Collections.Generic.IEnumerable<PhraseSegment>?>(nameof(PhraseSegments));

        public System.Collections.Generic.IEnumerable<PhraseSegment>? PhraseSegments
        {
            get => GetValue(PhraseSegmentsProperty);
            set => SetValue(PhraseSegmentsProperty, value);
        }

        public static readonly StyledProperty<System.Collections.Generic.IEnumerable<float>?> EnergyCurveProperty =
            AvaloniaProperty.Register<WaveformControl, System.Collections.Generic.IEnumerable<float>?>(nameof(EnergyCurve));

        public System.Collections.Generic.IEnumerable<float>? EnergyCurve
        {
            get => GetValue(EnergyCurveProperty);
            set => SetValue(EnergyCurveProperty, value);
        }

        public static readonly StyledProperty<System.Collections.Generic.IEnumerable<float>?> VocalDensityCurveProperty =
            AvaloniaProperty.Register<WaveformControl, System.Collections.Generic.IEnumerable<float>?>(nameof(VocalDensityCurve));

        public System.Collections.Generic.IEnumerable<float>? VocalDensityCurve
        {
            get => GetValue(VocalDensityCurveProperty);
            set => SetValue(VocalDensityCurveProperty, value);
        }

        public static readonly StyledProperty<System.Collections.Generic.IEnumerable<int>?> SegmentedEnergyProperty =
            AvaloniaProperty.Register<WaveformControl, System.Collections.Generic.IEnumerable<int>?>(nameof(SegmentedEnergy));

        public System.Collections.Generic.IEnumerable<int>? SegmentedEnergy
        {
            get => GetValue(SegmentedEnergyProperty);
            set => SetValue(SegmentedEnergyProperty, value);
        }

        public static readonly StyledProperty<bool> IsEditingProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(IsEditing), false);

        public bool IsEditing
        {
            get => GetValue(IsEditingProperty);
            set => SetValue(IsEditingProperty, value);
        }

        public static readonly StyledProperty<SnappingMode> SnappingModeProperty =
            AvaloniaProperty.Register<WaveformControl, SnappingMode>(nameof(SnappingMode), SnappingMode.Soft);

        public SnappingMode SnappingMode
        {
            get => GetValue(SnappingModeProperty);
            set => SetValue(SnappingModeProperty, value);
        }

        public static readonly StyledProperty<float> BpmProperty =
            AvaloniaProperty.Register<WaveformControl, float>(nameof(Bpm), 0f);

        public float Bpm
        {
            get => GetValue(BpmProperty);
            set => SetValue(BpmProperty, value);
        }

        public static readonly StyledProperty<System.Windows.Input.ICommand?> SegmentUpdatedCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(SegmentUpdatedCommand));

        public System.Windows.Input.ICommand? SegmentUpdatedCommand
        {
            get => GetValue(SegmentUpdatedCommandProperty);
            set => SetValue(SegmentUpdatedCommandProperty, value);
        }

        // Sprint 2: Zoom Properties
        public static readonly StyledProperty<double> ZoomLevelProperty =
            AvaloniaProperty.Register<WaveformControl, double>(nameof(ZoomLevel), 1.0);

        /// <summary>
        /// Zoom level (1.0 = full track, 4.0 = 4x zoom, etc.)
        /// </summary>
        public double ZoomLevel
        {
            get => GetValue(ZoomLevelProperty);
            set => SetValue(ZoomLevelProperty, Math.Clamp(value, 1.0, 16.0));
        }

        // Defaults true so every existing caller (Now Playing, Cue Forge) keeps today's
        // scroll-to-zoom behavior unchanged. The Mix Transition Editor sets this false: its two
        // waveforms live inside a page ScrollViewer, and OnPointerWheelChanged below always marks
        // wheel events Handled — with scroll-to-zoom on, hovering either waveform silently ate
        // every scroll gesture instead of letting it reach that ScrollViewer, which is what made
        // scrolling the editor feel like it "only worked one way" (it worked only when the cursor
        // wasn't over a waveform).
        public static readonly StyledProperty<bool> EnableScrollZoomProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(EnableScrollZoom), true);

        public bool EnableScrollZoom
        {
            get => GetValue(EnableScrollZoomProperty);
            set => SetValue(EnableScrollZoomProperty, value);
        }

        // Defaults false so every existing caller (Now Playing, Cue Forge) keeps today's
        // background-drag-to-seek behavior unchanged. The Mix Transition Editor sets this true:
        // dragging on those waveforms should pan the zoomed view (this control already has a
        // dedicated pan Slider bound to ViewOffset — this is the same action, just reachable by
        // grabbing the waveform directly), not set an arbitrary, off-cue trigger point. Setting
        // the trigger point itself now only happens by clicking an actual cue marker or one of
        // MixPreviewComponent's cue-chip buttons — an arbitrary drag-to-anywhere point makes for
        // a bad transition (not beat/phrase aligned), which is exactly the behavior this replaces.
        public static readonly StyledProperty<bool> PanOnBackgroundDragProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(PanOnBackgroundDrag), false);

        public bool PanOnBackgroundDrag
        {
            get => GetValue(PanOnBackgroundDragProperty);
            set => SetValue(PanOnBackgroundDragProperty, value);
        }

        /// <summary>Fired on a plain click (press+release with negligible movement) on the
        /// waveform background — not a cue, not a real drag. Takes the clicked time in seconds.
        /// Lets the user audition an arbitrary point of the individual track (distinct from
        /// setting the trigger point, which only ever happens via an actual cue now) to find
        /// where a drop/phrase lands before deciding where a cue belongs.</summary>
        public static readonly StyledProperty<System.Windows.Input.ICommand?> PreviewSeekCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(PreviewSeekCommand));
        public System.Windows.Input.ICommand? PreviewSeekCommand
        {
            get => GetValue(PreviewSeekCommandProperty);
            set => SetValue(PreviewSeekCommandProperty, value);
        }

        /// <summary>Right-click on the waveform background shows an "Add cue here" item wired to
        /// this command (takes the clicked time in seconds) — null/unbound everywhere this
        /// control is used except the Mix Transition Editor, so no context menu appears
        /// elsewhere.</summary>
        /// <summary>Right-click "Set Drop 2 here" (seconds).</summary>
        public static readonly StyledProperty<System.Windows.Input.ICommand?> SetDrop2AtCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(SetDrop2AtCommand));
        public System.Windows.Input.ICommand? SetDrop2AtCommand
        {
            get => GetValue(SetDrop2AtCommandProperty);
            set => SetValue(SetDrop2AtCommandProperty, value);
        }

        /// <summary>Right-click "Set Drop 1 here" (seconds).</summary>
        public static readonly StyledProperty<System.Windows.Input.ICommand?> SetDrop1AtCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(SetDrop1AtCommand));
        public System.Windows.Input.ICommand? SetDrop1AtCommand
        {
            get => GetValue(SetDrop1AtCommandProperty);
            set => SetValue(SetDrop1AtCommandProperty, value);
        }

        public static readonly StyledProperty<System.Windows.Input.ICommand?> AddCueAtCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(AddCueAtCommand));
        public System.Windows.Input.ICommand? AddCueAtCommand
        {
            get => GetValue(AddCueAtCommandProperty);
            set => SetValue(AddCueAtCommandProperty, value);
        }

        public static readonly StyledProperty<double> ViewOffsetProperty =
            AvaloniaProperty.Register<WaveformControl, double>(nameof(ViewOffset), 0.0);

        /// <summary>
        /// Horizontal offset as fraction of track (0.0 = start, 1.0 = end)
        /// </summary>
        public double ViewOffset
        {
            get => GetValue(ViewOffsetProperty);
            set => SetValue(ViewOffsetProperty, Math.Clamp(value, 0.0, Math.Max(0, 1.0 - (1.0 / ZoomLevel))));
        }

        public static readonly StyledProperty<System.Windows.Input.ICommand?> CueClickedCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(CueClickedCommand));

        /// <summary>
        /// Command triggered when a cue marker is clicked (for instant audition)
        /// </summary>
        public System.Windows.Input.ICommand? CueClickedCommand
        {
            get => GetValue(CueClickedCommandProperty);
            set => SetValue(CueClickedCommandProperty, value);
        }

        /// <summary>
        /// When <c>true</c>, cues released within <see cref="SnapRadiusSeconds"/>
        /// of a beat are automatically snapped to that beat.
        /// </summary>
        public static readonly StyledProperty<bool> SnapToGridEnabledProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(SnapToGridEnabled), true);

        public bool SnapToGridEnabled
        {
            get => GetValue(SnapToGridEnabledProperty);
            set => SetValue(SnapToGridEnabledProperty, value);
        }

        /// <summary>
        /// Maximum distance (seconds) within which a cue snaps to the nearest beat.
        /// Default is 50 ms.
        /// </summary>
        public static readonly StyledProperty<double> SnapRadiusSecondsProperty =
            AvaloniaProperty.Register<WaveformControl, double>(nameof(SnapRadiusSeconds), 0.05);

        public double SnapRadiusSeconds
        {
            get => GetValue(SnapRadiusSecondsProperty);
            set => SetValue(SnapRadiusSecondsProperty, Math.Max(0, value));
        }


        static WaveformControl()
        {
            AffectsRender<WaveformControl>(
                WaveformDataProperty,
                ProgressProperty,
                IsRollingProperty,
                LowBandProperty,
                MidBandProperty,
                HighBandProperty,
                CuesProperty,
                PhraseSegmentsProperty,
                EnergyCurveProperty,
                VocalDensityCurveProperty,
                SegmentedEnergyProperty,
                ForegroundProperty,
                BackgroundProperty,
                PlayheadBrushProperty,
                ZoomLevelProperty,
                ViewOffsetProperty,
                TriggerPointSecondsProperty,
                FrequencyColorModeProperty);
        }


        public static readonly StyledProperty<System.Windows.Input.ICommand?> CueUpdatedCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(CueUpdatedCommand));

        public System.Windows.Input.ICommand? CueUpdatedCommand
        {
            get => GetValue(CueUpdatedCommandProperty);
            set => SetValue(CueUpdatedCommandProperty, value);
        }

        /// <summary>When set, the trigger-point marker (<see cref="TriggerPointSeconds"/>) can be
        /// dragged; on release it executes with the new time in seconds — snapped onto a cue flag when
        /// dropped within the hit radius of one. Null (the default) keeps the marker fixed.</summary>
        public static readonly StyledProperty<System.Windows.Input.ICommand?> TriggerPointMovedCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(TriggerPointMovedCommand));
        public System.Windows.Input.ICommand? TriggerPointMovedCommand
        {
            get => GetValue(TriggerPointMovedCommandProperty);
            set => SetValue(TriggerPointMovedCommandProperty, value);
        }

        /// <summary>Name of the trigger point in menus, e.g. "Mix out" → "Mix out here".</summary>
        public static readonly StyledProperty<string?> TriggerPointLabelProperty =
            AvaloniaProperty.Register<WaveformControl, string?>(nameof(TriggerPointLabel));
        public string? TriggerPointLabel
        {
            get => GetValue(TriggerPointLabelProperty);
            set => SetValue(TriggerPointLabelProperty, value);
        }

        /// <summary>Right-click on a cue flag offers "Edit in Cue Forge" wired to this (the cue's seconds).</summary>
        public static readonly StyledProperty<System.Windows.Input.ICommand?> EditCueCommandProperty =
            AvaloniaProperty.Register<WaveformControl, System.Windows.Input.ICommand?>(nameof(EditCueCommand));
        public System.Windows.Input.ICommand? EditCueCommand
        {
            get => GetValue(EditCueCommandProperty);
            set => SetValue(EditCueCommandProperty, value);
        }

        /// <summary>With <see cref="EnableScrollZoom"/> off, Ctrl+wheel still zooms around the pointer
        /// (plain wheel keeps scrolling the page). Bind <see cref="ZoomLevel"/> and
        /// <see cref="ViewOffset"/> TwoWay so the host sees the change.</summary>
        public static readonly StyledProperty<bool> CtrlWheelZoomsProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(CtrlWheelZooms));
        public bool CtrlWheelZooms
        {
            get => GetValue(CtrlWheelZoomsProperty);
            set => SetValue(CtrlWheelZoomsProperty, value);
        }

        /// <summary>Tooltip shown while hovering a cue marker (e.g. "Click to play from here · drag to
        /// move"); null = none (the default, so existing hosts are unchanged).</summary>
        public static readonly StyledProperty<string?> CueHoverTipProperty =
            AvaloniaProperty.Register<WaveformControl, string?>(nameof(CueHoverTip));

        public string? CueHoverTip
        {
            get => GetValue(CueHoverTipProperty);
            set => SetValue(CueHoverTipProperty, value);
        }

        // Draggable cues: a press that moves less than the threshold is a click (CueClickedCommand
        // on release), further is a drag (the cue moves only after the threshold, so a click never
        // nudges it). Non-draggable cues keep the instant click-on-press.
        private readonly MarkerGesture<OrbitCue> _cueGesture = new();
        private bool _cueTipShown;

        private OrbitCue? _draggedCue;
        private PhraseSegment? _draggedSegment;
        private bool _isDraggingStart; // True if dragging start handle, False if end
        private bool _isDraggingCue;
        private bool _isDraggingProgress;
        private bool _isDraggingSegment;
        private bool _isDraggingPan;
        // Trigger-point marker drag (Mix editor): pressed X, whether it moved, and the live time.
        private bool _triggerPressed;
        private bool _isDraggingTrigger;
        private double _triggerPressX;
        private double _triggerDragSeconds = -1;
        private double _panDragStartX;
        private double _panDragStartOffset;
        private double _hoverX = -1; // -1 = not hovering
        private const double CueHitThreshold = 10.0;
        private const double HandleWidth = 8.0;

        private static readonly IBrush IntroPhraseBrush = new SolidColorBrush(Color.Parse("#1E3A5F"), 0.18);
        private static readonly IBrush BuildPhraseBrush = new SolidColorBrush(Color.Parse("#FFB347"), 0.18);
        private static readonly IBrush DropPhraseBrush = new SolidColorBrush(Color.Parse("#DC143C"), 0.18);
        private static readonly IBrush BreakPhraseBrush = new SolidColorBrush(Color.Parse("#6A0DAD"), 0.18);
        private static readonly IBrush OutroPhraseBrush = new SolidColorBrush(Color.Parse("#708090"), 0.18);

        // Beat-snap highlight state
        private double _snapHighlightSeconds = -1.0; // ≥0 while highlight is active
        private float _snapHighlightAlpha = 0f;
        private DispatcherTimer? _snapHighlightTimer;

        // Bitmap Cache
        private RenderTargetBitmap? _baseBitmap;
        private RenderTargetBitmap? _activeBitmap;
        private Size _lastRenderSize;
        private bool _isDirty = true;

        // Sprint 4: Performance Optimizations
        private double _lastZoomLevel = 1.0;

        private DateTime _lastRenderTime = DateTime.MinValue;
        private const double FrameThrottleMs = 33.33; // ~30 FPS max
        private const double SizeTolerance = 5.0; // Pixels tolerance for bitmap reuse

        /// <summary>
        /// When <c>true</c>, the waveform is rendered using tri-band frequency colours
        /// (Low=hot-pink/red, Mid=neon-green, High=cyan/blue). If no <see cref="LowBand"/>
        /// data is bound, a synthetic approximation is generated from the peak data.
        /// </summary>
        public static readonly StyledProperty<bool> FrequencyColorModeProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(FrequencyColorMode), false);

        public bool FrequencyColorMode
        {
            get => GetValue(FrequencyColorModeProperty);
            set => SetValue(FrequencyColorModeProperty, value);
        }

        // Sprint 4: Vocal Ghost Layer
        public static readonly StyledProperty<bool> ShowVocalGhostProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(ShowVocalGhost), false);

        public bool ShowVocalGhost
        {
            get => GetValue(ShowVocalGhostProperty);
            set => SetValue(ShowVocalGhostProperty, value);
        }

        // Waveform appearance settings — previously every color/overlay was a compiled-in constant.
        public static readonly StyledProperty<bool> UseNeonPaletteProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(UseNeonPalette), true);

        public bool UseNeonPalette
        {
            get => GetValue(UseNeonPaletteProperty);
            set => SetValue(UseNeonPaletteProperty, value);
        }

        public static readonly StyledProperty<double> GainProperty =
            AvaloniaProperty.Register<WaveformControl, double>(nameof(Gain), 1.0);

        public double Gain
        {
            get => GetValue(GainProperty);
            set => SetValue(GainProperty, value);
        }

        public static readonly StyledProperty<bool> ShowEnergyCurveProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(ShowEnergyCurve), true);

        public bool ShowEnergyCurve
        {
            get => GetValue(ShowEnergyCurveProperty);
            set => SetValue(ShowEnergyCurveProperty, value);
        }

        public static readonly StyledProperty<bool> ShowPhraseSectionsProperty =
            AvaloniaProperty.Register<WaveformControl, bool>(nameof(ShowPhraseSections), true);

        public bool ShowPhraseSections
        {
            get => GetValue(ShowPhraseSectionsProperty);
            set => SetValue(ShowPhraseSectionsProperty, value);
        }

        private DispatcherTimer? _ghostPulseTimer;
        private float _ghostOpacity = 0.6f;
        private bool _ghostPulseUp = true;

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            // ShowVocalGhost defaults to false and most waveforms on screen at once (every deck
            // row, both Mix-editor waveforms, CueForge) never turn it on — this used to start an
            // unconditional 33ms DispatcherTimer on every single instance regardless, idling for
            // its whole lifetime. Only start it when actually needed; OnPropertyChanged below
            // starts/stops it as the property flips instead.
            if (ShowVocalGhost) EnsureGhostPulseTimer();
        }

        private void EnsureGhostPulseTimer()
        {
            if (_ghostPulseTimer != null) return;

            _ghostPulseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (s, ev) =>
            {
                if (ShowVocalGhost)
                {
                    // Sine wave pulse logic
                    // Simple linear approximation for now or actual sine
                    // 0.6 to 1.0
                    if (_ghostPulseUp)
                    {
                        _ghostOpacity += 0.02f;
                        if (_ghostOpacity >= 1.0f) { _ghostOpacity = 1.0f; _ghostPulseUp = false; }
                    }
                    else
                    {
                        _ghostOpacity -= 0.02f;
                        if (_ghostOpacity <= 0.6f) { _ghostOpacity = 0.6f; _ghostPulseUp = true; }
                    }
                    InvalidateVisual();
                }
            });
            _ghostPulseTimer.Start();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _ghostPulseTimer?.Stop();
            _ghostPulseTimer = null;
            _snapHighlightTimer?.Stop();
            _snapHighlightTimer = null;
        }


        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == WaveformDataProperty ||
                change.Property == BoundsProperty ||
                change.Property == LowBandProperty ||
                change.Property == MidBandProperty ||
                change.Property == HighBandProperty ||
                change.Property == UseNeonPaletteProperty ||
                change.Property == GainProperty ||
                change.Property == FrequencyColorModeProperty)
            {
                // These feed the cached base/active bitmaps (RenderStaticToContext), so a change
                // needs a real rebuild, not just a redraw.
                _isDirty = true;
                InvalidateVisual();
            }
            else if (change.Property == ShowEnergyCurveProperty ||
                     change.Property == ShowPhraseSectionsProperty ||
                     change.Property == ShowVocalGhostProperty)
            {
                // Drawn directly in Render(), outside the cached bitmap — a redraw is enough.
                if (change.Property == ShowVocalGhostProperty)
                {
                    if ((bool)(change.NewValue ?? false)) EnsureGhostPulseTimer();
                    else { _ghostPulseTimer?.Stop(); _ghostPulseTimer = null; }
                }
                InvalidateVisual();
            }
            // Sprint 4: Only invalidate on significant zoom changes (>5%)
            else if (change.Property == ZoomLevelProperty)
            {
                double newZoom = (double)(change.NewValue ?? 1.0);
                if (Math.Abs(newZoom - _lastZoomLevel) / _lastZoomLevel > 0.05)
                {
                    _isDirty = true;
                    _lastZoomLevel = newZoom;
                }
                InvalidateVisual();
            }
            else if (change.Property == ViewOffsetProperty)
            {
                // ViewOffset now shifts which slice of the track the cached bitmap actually shows
                // (see RenderStaticToContext's zoom/pan mapping), so — unlike before this was
                // wired up — a real rebuild is needed here too, not just a redraw.
                _isDirty = true;
                InvalidateVisual();
            }
        }


        // Sprint 2: Scroll-to-Zoom
        protected override void OnPointerWheelChanged(global::Avalonia.Input.PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);

            bool ctrl = (e.KeyModifiers & global::Avalonia.Input.KeyModifiers.Control) != 0;
            if (!EnableScrollZoom && !(CtrlWheelZooms && ctrl))
            {
                // Leave e.Handled false so the wheel event bubbles to a containing ScrollViewer.
                return;
            }

            // Zoom centered on mouse position
            var point = e.GetPosition(this);
            double mouseRatio = point.X / Bounds.Width;

            // Calculate zoom delta (Ctrl+scroll for faster zoom)
            double zoomDelta = e.Delta.Y > 0 ? 1.2 : 0.8;
            double oldZoom = ZoomLevel;
            double newZoom = Math.Clamp(oldZoom * zoomDelta, 1.0, 16.0);

            if (Math.Abs(newZoom - oldZoom) > 0.01)
            {
                // Adjust offset to keep mouse position anchored
                double visibleFraction = 1.0 / oldZoom;
                double mousePosition = ViewOffset + (mouseRatio * visibleFraction);

                double newVisibleFraction = 1.0 / newZoom;
                double newOffset = mousePosition - (mouseRatio * newVisibleFraction);

                ZoomLevel = newZoom;
                ViewOffset = Math.Clamp(newOffset, 0, Math.Max(0, 1.0 - newVisibleFraction));

                _isDirty = true;
                InvalidateVisual();
            }
            e.Handled = true;
        }


        protected override void OnPointerPressed(global::Avalonia.Input.PointerPressedEventArgs e)
        {
            var point = e.GetPosition(this);
            var data = WaveformData;
            var cues = Cues;

            // 0. Right-click — "Add cue here" (Mix Transition Editor only; AddCueAtCommand is
            // null/unbound everywhere else, so nothing shows).
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                if ((AddCueAtCommand != null || SetDrop1AtCommand != null || TriggerPointMovedCommand != null || EditCueCommand != null)
                    && data != null && data.DurationSeconds > 0)
                {
                    double clickedSeconds = XToFraction(point.X, Bounds.Width) * data.DurationSeconds;
                    ShowAddCueContextMenu(clickedSeconds, HitCue(point.X, data));
                }
                e.Handled = true;
                return;
            }

            // 0b. The draggable mix marker wins over a cue flag under it: grabbing the marker moves
            // the mix point; a click without moving still acts on the cue (see OnPointerReleased).
            if (TriggerPointMovedCommand != null && !IsRolling && TriggerPointSeconds is { } trigger &&
                data != null && data.DurationSeconds > 0 &&
                Math.Abs(point.X - FractionToX(trigger / data.DurationSeconds, Bounds.Width)) <= CueHitThreshold)
            {
                _triggerPressed = true;
                _isDraggingTrigger = false;
                _triggerPressX = point.X;
                _triggerDragSeconds = trigger;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            // 1. Hit Test for Cues - Click triggers instant audition
            if (cues != null && data != null && data.DurationSeconds > 0)
            {
                foreach (var cue in cues)
                {
                    double x = GetCueX(cue, data);
                    if (Math.Abs(point.X - x) <= CueHitThreshold)
                    {
                        if (CuesAreDraggable)
                        {
                            // Click or drag is decided by the movement before release.
                            _cueGesture.Press(cue, point.X);
                            _draggedCue = cue;
                            _isDraggingCue = false;
                            e.Pointer.Capture(this);
                        }
                        // Sprint 2: Instant Hot-Cue Audition on click — pass the timestamp (double)
                        // because CueClickedCommand is bound to SeekCommand<double> in the workstation.
                        else if (CueClickedCommand != null && CueClickedCommand.CanExecute(cue.Timestamp))
                        {
                            CueClickedCommand.Execute(cue.Timestamp);
                        }
                        e.Handled = true;
                        return;
                    }
                }
            }


            // 2. Hit Test for Phrase Boundaries (New: Phase 2)
            if (IsEditing && PhraseSegments != null && data != null && data.DurationSeconds > 0)
            {
                foreach (var seg in PhraseSegments)
                {
                    double startX = (seg.Start / data.DurationSeconds) * Bounds.Width;
                    double endX = ((seg.Start + seg.Duration) / data.DurationSeconds) * Bounds.Width;

                    if (Math.Abs(point.X - startX) <= CueHitThreshold)
                    {
                        _draggedSegment = seg;
                        _isDraggingSegment = true;
                        _isDraggingStart = true;
                        e.Pointer.Capture(this);
                        e.Handled = true;
                        return;
                    }
                    if (Math.Abs(point.X - endX) <= CueHitThreshold)
                    {
                        _draggedSegment = seg;
                        _isDraggingSegment = true;
                        _isDraggingStart = false;
                        e.Pointer.Capture(this);
                        e.Handled = true;
                        return;
                    }
                }
            }

            // 3. Background drag — pans the zoomed view (Mix Editor) or seeks playback
            // (everywhere else), per PanOnBackgroundDrag. A plain click (released with
            // negligible movement) fires PreviewSeekCommand instead of panning — see
            // OnPointerReleased.
            if (PanOnBackgroundDrag)
            {
                _isDraggingPan = true;
                _panDragStartX = point.X;
                _panDragStartOffset = ViewOffset;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
            _isDraggingProgress = true;
            e.Pointer.Capture(this);
            UpdateProgressFromPoint(point);
            e.Handled = true;
        }

        private const double ClickMovementThreshold = 4.0;

        private OrbitCue? HitCue(double x, WaveformAnalysisData data)
        {
            var cues = Cues;
            if (cues == null) return null;
            OrbitCue? best = null;
            double bestDist = CueHitThreshold;
            foreach (var cue in cues)
            {
                double d = Math.Abs(x - GetCueX(cue, data));
                if (d <= bestDist) { best = cue; bestDist = d; }
            }
            return best;
        }

        private static void AddItem(ContextMenu menu, string header, System.Windows.Input.ICommand? command, object? parameter)
        {
            if (command == null) return;
            var item = new MenuItem { Header = header, IsEnabled = command.CanExecute(parameter) };
            item.Click += (_, _) => { if (command.CanExecute(parameter)) command.Execute(parameter); };
            menu.Items.Add(item);
        }

        private void ShowAddCueContextMenu(double seconds, OrbitCue? cue = null)
        {
            var menu = new ContextMenu();
            string what = string.IsNullOrWhiteSpace(TriggerPointLabel) ? "Mix point" : TriggerPointLabel!;
            if (cue != null)
            {
                // A cue flag: act on that cue.
                string name = string.IsNullOrWhiteSpace(cue.Name) ? cue.KindDisplay : cue.Name;
                var cueSpan = TimeSpan.FromSeconds(Math.Max(0, cue.Timestamp));
                menu.Items.Add(new MenuItem { Header = $"{name} ({cueSpan:mm\\:ss})", IsEnabled = false });
                AddItem(menu, $"{what} here", TriggerPointMovedCommand, cue.Timestamp);
                AddItem(menu, "Play from here", PreviewSeekCommand, cue.Timestamp);
                AddItem(menu, "Edit in Cue Forge", EditCueCommand, cue.Timestamp);
            }
            else
            {
                var time = SLSKDONET.Utils.NumFormat.Duration(Math.Max(0, seconds));
                AddItem(menu, $"{what} here ({time}, on the beat)", TriggerPointMovedCommand, seconds);
                AddItem(menu, $"Play from here ({time})", PreviewSeekCommand, seconds);
                if (menu.Items.Count > 0 && (SetDrop1AtCommand != null || AddCueAtCommand != null)) menu.Items.Add(new Separator());
                AddItem(menu, $"Set Drop 1 here ({time})", SetDrop1AtCommand, seconds);
                AddItem(menu, $"Set Drop 2 here ({time})", SetDrop2AtCommand, seconds);
                AddItem(menu, $"Add cue here ({time})", AddCueAtCommand, seconds);
            }
            if (menu.Items.Count == 0) return;
            ContextMenu = menu;
            menu.Open(this);
        }

        protected override void OnPointerMoved(global::Avalonia.Input.PointerEventArgs e)
        {
            var point = e.GetPosition(this);
            var data = WaveformData;
            var cues = Cues;

            bool hoverCue = false;
            if (cues != null && data != null && data.DurationSeconds > 0)
            {
                foreach (var cue in cues)
                {
                    double cx = GetCueX(cue, data);
                    if (Math.Abs(point.X - cx) <= CueHitThreshold)
                    {
                        hoverCue = true;
                        break;
                    }
                }
            }
            Cursor = hoverCue || _isDraggingCue ? new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.SizeWestEast) : null;
            bool showTip = hoverCue && _draggedCue == null && CueHoverTip != null;
            if (showTip != _cueTipShown)
            {
                _cueTipShown = showTip;
                ToolTip.SetTip(this, showTip ? CueHoverTip : null);
            }

            if (_triggerPressed && data != null && data.DurationSeconds > 0)
            {
                if (!_isDraggingTrigger && Math.Abs(point.X - _triggerPressX) >= ClickMovementThreshold)
                    _isDraggingTrigger = true;
                if (_isDraggingTrigger)
                {
                    double x = Math.Clamp(point.X, 0, Bounds.Width);
                    var snapCue = HitCue(x, data);
                    _triggerDragSeconds = snapCue != null && !snapCue.IsLoop
                        ? snapCue.Timestamp
                        : Math.Clamp(XToFraction(x, Bounds.Width) * data.DurationSeconds, 0, data.DurationSeconds);
                    Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.SizeWestEast);
                    InvalidateVisual();
                    return;
                }
            }

            // A pressed cue only starts moving once the pointer passed the drag threshold.
            if (_draggedCue != null && !_isDraggingCue && _cueGesture.Move(point.X))
                _isDraggingCue = true;

            if (_isDraggingCue && _draggedCue != null && data != null && data.DurationSeconds > 0)
            {
                double x = Math.Clamp(point.X, 0, Bounds.Width);
                if (IsRolling)
                {
                     // (Rolling logic)
                }
                else
                {
                    _draggedCue.Timestamp = XToFraction(x, Bounds.Width) * data.DurationSeconds;
                }
                InvalidateVisual();
            }
            else if (_isDraggingSegment && _draggedSegment != null && data != null && data.DurationSeconds > 0)
            {
                double x = Math.Clamp(point.X, 0, Bounds.Width);
                float newTime = (float)(XToFraction(x, Bounds.Width) * data.DurationSeconds);

                // Landmarks for snapping
                var landmarks = PhraseSegments?.SelectMany(s => new[] { s.Start, s.Start + s.Duration }) ?? Enumerable.Empty<float>();
                newTime = SnappingEngine.Snap(newTime, SnappingMode, Bpm, landmarks);


                if (_isDraggingStart)
                {
                    float maxStart = _draggedSegment.Start + _draggedSegment.Duration - 0.1f;
                    _draggedSegment.Start = Math.Min(newTime, maxStart);
                }
                else
                {
                    float minEnd = _draggedSegment.Start + 0.1f;
                    _draggedSegment.Duration = Math.Max(newTime - _draggedSegment.Start, 0.1f);
                }

                InvalidateVisual();
            }
            else if (_isDraggingProgress)
            {
                UpdateProgressFromPoint(point);
            }
            else if (_isDraggingPan && Bounds.Width > 0)
            {
                double zoom = Math.Max(1.0, ZoomLevel);
                double deltaFraction = (point.X - _panDragStartX) / Bounds.Width / zoom;
                ViewOffset = _panDragStartOffset - deltaFraction;
                _isDirty = true;
                InvalidateVisual();
            }

            // Update hover cursor (only when not dragging a cue or segment)
            if (!_isDraggingCue && !_isDraggingSegment)
            {
                _hoverX = point.X;
                InvalidateVisual();
            }
        }

        protected override void OnPointerEntered(global::Avalonia.Input.PointerEventArgs e)
        {
            base.OnPointerEntered(e);
            _hoverX = e.GetPosition(this).X;
            InvalidateVisual();
        }

        protected override void OnPointerExited(global::Avalonia.Input.PointerEventArgs e)
        {
            base.OnPointerExited(e);
            _hoverX = -1;
            InvalidateVisual();
        }

        private void UpdateProgressFromPoint(Point point)
        {
             if (IsRolling)
             {
                  // In Rolling mode, clicking left/right of center seeks relative to playhead?
                  // Or we just treat the whole strip as 0-1 range still?
                  // Usually, clicking a rolling waveform seeks to that spot.
                  // For simplicity, let's keep the click 0-1 range for the static view,
                  // and maybe a relative seek for rolling.
             }

             var progress = Math.Clamp(XToFraction(point.X, Bounds.Width), 0.0, 1.0);

             if (SeekCommand != null && SeekCommand.CanExecute(progress))
             {
                 SeekCommand.Execute(progress);
             }
             Progress = (float)progress; // Immediate UI feedback
        }

        protected override void OnPointerReleased(global::Avalonia.Input.PointerReleasedEventArgs e)
        {
            if (_triggerPressed)
            {
                bool dragged = _isDraggingTrigger;
                double dropped = _triggerDragSeconds;
                _triggerPressed = false;
                _isDraggingTrigger = false;
                _triggerDragSeconds = -1;
                e.Pointer.Capture(null);
                var data = WaveformData;
                if (dragged)
                {
                    if (TriggerPointMovedCommand?.CanExecute(dropped) == true) TriggerPointMovedCommand.Execute(dropped);
                }
                else if (data is { DurationSeconds: > 0 })
                {
                    // A click on the marker: same as clicking what is under it.
                    var cue = HitCue(_triggerPressX, data);
                    if (cue != null) { if (CueClickedCommand?.CanExecute(cue.Timestamp) == true) CueClickedCommand.Execute(cue.Timestamp); }
                    else
                    {
                        double clicked = XToFraction(_triggerPressX, Bounds.Width) * data.DurationSeconds;
                        if (PreviewSeekCommand?.CanExecute(clicked) == true) PreviewSeekCommand.Execute(clicked);
                    }
                }
                InvalidateVisual();
                return;
            }

            if (_draggedCue != null && !_isDraggingCue)
            {
                // Pressed a draggable cue and let go without dragging: a click.
                var (clicked, result) = _cueGesture.Release();
                _draggedCue = null;
                if (result == MarkerGestureResult.Click && clicked != null &&
                    CueClickedCommand?.CanExecute(clicked.Timestamp) == true)
                    CueClickedCommand.Execute(clicked.Timestamp);
            }
            else if (_isDraggingCue)
            {
                _isDraggingCue = false;
                _cueGesture.Release();

                // Magnetic beat-grid snapping: snap the cue to the nearest beat when
                // within SnapRadiusSeconds (default 50 ms).
                if (SnapToGridEnabled && _draggedCue != null && Bpm > 0 && WaveformData != null)
                {
                    double? snapped = BeatGridService.GetNearestBeatSeconds(
                        _draggedCue.Timestamp, Bpm, SnapRadiusSeconds);
                    if (snapped.HasValue)
                    {
                        _draggedCue.Timestamp = snapped.Value;
                        ShowSnapHighlight(snapped.Value);
                    }
                }

                // Mark as user-edited so auto-analysis never overwrites it
                if (_draggedCue != null) _draggedCue.Source = CueSource.User;
                if (CueUpdatedCommand != null && CueUpdatedCommand.CanExecute(_draggedCue))
                    CueUpdatedCommand.Execute(_draggedCue);
                _draggedCue = null;
            }
            else if (_isDraggingSegment)
            {
                _isDraggingSegment = false;
                if (SegmentUpdatedCommand != null && SegmentUpdatedCommand.CanExecute(_draggedSegment))
                    SegmentUpdatedCommand.Execute(_draggedSegment);
                _draggedSegment = null;
            }
            else if (_isDraggingPan)
            {
                // Negligible movement between press and release = a plain click, not a pan —
                // audition that point of the track instead of doing nothing.
                double releaseX = e.GetPosition(this).X;
                if (Math.Abs(releaseX - _panDragStartX) < ClickMovementThreshold &&
                    WaveformData is { DurationSeconds: > 0 } data)
                {
                    double clickedSeconds = XToFraction(releaseX, Bounds.Width) * data.DurationSeconds;
                    if (PreviewSeekCommand?.CanExecute(clickedSeconds) == true) PreviewSeekCommand.Execute(clickedSeconds);
                }
            }
            _isDraggingProgress = false;
            _isDraggingPan = false;
            e.Pointer.Capture(null);
        }

        /// <summary>
        /// Briefly flashes a cyan snap-indicator line at <paramref name="positionSeconds"/>
        /// to give the user visual feedback that a cue was snapped to the beat grid.
        /// The indicator fades over ~500 ms.
        /// </summary>
        private void ShowSnapHighlight(double positionSeconds)
        {
            _snapHighlightSeconds = positionSeconds;
            _snapHighlightAlpha = 1.0f;
            _snapHighlightTimer?.Stop();
            _snapHighlightTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(33),
                DispatcherPriority.Render,
                (s, ev) =>
                {
                    _snapHighlightAlpha -= 0.065f; // ~500 ms fade (1.0 / 0.065 ≈ 15 ticks × 33 ms)
                    if (_snapHighlightAlpha <= 0f)
                    {
                        _snapHighlightAlpha = 0f;
                        _snapHighlightSeconds = -1.0;
                        _snapHighlightTimer?.Stop();
                        _snapHighlightTimer = null;
                    }
                    InvalidateVisual();
                });
            _snapHighlightTimer.Start();
            InvalidateVisual();
        }

        private double GetCueX(OrbitCue cue, WaveformAnalysisData data)
        {
            if (IsRolling)
            {
                double center = Bounds.Width / 2;
                double pixelsPerSec = Bounds.Width / 10.0; // 10s window
                return center + (cue.Timestamp - (Progress * data.DurationSeconds)) * pixelsPerSec;
            }
            return FractionToX(cue.Timestamp / data.DurationSeconds, Bounds.Width);
        }

        /// <summary>
        /// Maps a track-position fraction (0..1) to an X pixel, honoring ZoomLevel/ViewOffset —
        /// the single source of truth for "where does this moment in the track appear on screen"
        /// once the waveform can be zoomed into a sub-range (see RenderStaticToContext). At
        /// ZoomLevel == 1 this is exactly the old `fraction * width` behavior.
        /// </summary>
        private double FractionToX(double fraction, double width)
        {
            double zoom = Math.Max(1.0, ZoomLevel);
            return (fraction - ViewOffset) * zoom * width;
        }

        /// <summary>Inverse of <see cref="FractionToX"/> — maps an X pixel back to a track-position
        /// fraction (0..1), for pointer interactions (seek, hover tooltip) against a zoomed view.</summary>
        private double XToFraction(double x, double width)
        {
            double zoom = Math.Max(1.0, ZoomLevel);
            return ViewOffset + (x / width) / zoom;
        }

        public override void Render(DrawingContext context)
        {
            try
            {
                RenderInternal(context);
            }
            catch (Exception ex)
            {
                // Render-thread exceptions bypass all managed exception handling and hard-crash
                // the process with zero trace (same class of bug as VocalGhostDrawOperation
                // below). Skip the frame instead of taking the app down.
                Serilog.Log.Warning(ex, "WaveformControl: render tick failed — skipping frame");
            }
        }

        private void RenderInternal(DrawingContext context)
        {
            var data = WaveformData;
            if (data == null || data.IsEmpty || data.PeakData == null || Bounds.Width <= 0 || Bounds.Height <= 0)
            {
                context.DrawLine(RenderResourceCache.Pen(Colors.Gray, 1, 1), new Point(0, Bounds.Height / 2), new Point(Bounds.Width, Bounds.Height / 2));
                // Not analysed, or still loading: where it is playing shows all the same.
                if (!IsRolling && Progress > 0 && FractionToX(Progress, Bounds.Width) is var at && at >= 0 && at <= Bounds.Width)
                    context.DrawLine(PlayheadPen(), new Point(at, 0), new Point(at, Bounds.Height));
                return;
            }

            // Throttle only the expensive bitmap rebuild (~30 FPS max).
            // Every frame still draws cues, phrases, playhead, and the active overlay.
            bool needsNewBitmap = _isDirty || _baseBitmap == null || _activeBitmap == null ||
                                  Math.Abs(_lastRenderSize.Width - Bounds.Width) > SizeTolerance ||
                                  Math.Abs(_lastRenderSize.Height - Bounds.Height) > SizeTolerance;

            var now = DateTime.UtcNow;
            var elapsed = (now - _lastRenderTime).TotalMilliseconds;
            bool shouldRebuild = needsNewBitmap && (elapsed >= FrameThrottleMs || _isDirty || _baseBitmap == null);

            if (shouldRebuild)
            {
                _lastRenderTime = now;
                UpdateBitmapCache(Bounds.Size);
                _isDirty = false;
                _lastRenderSize = Bounds.Size;
            }


            var width = Bounds.Width;
            var height = Bounds.Height;


            // 0. Draw Vocal Ghost Layer (Behind everything)
            var vocalCurve = VocalCurveList();
            if (ShowVocalGhost && vocalCurve != null && vocalCurve.Count > 0)
            {
                context.Custom(new VocalGhostDrawOperation(new Rect(0, 0, width, height), vocalCurve, data.DurationSeconds, Progress, _ghostOpacity, IsRolling, ZoomLevel, ViewOffset));
            }

            // 1. Draw Phrase Segments (Background blocks)
            RenderPhraseSegments(context, width, height);

            if (IsRolling)
            {
                // For rolling, we just use the direct render for now as it needs continuous updating
                RenderRolling(context, data, width, height, height / 2);
            }
            else
            {
                // fast render using cached bitmaps
                if (_baseBitmap != null)
                    context.DrawImage(_baseBitmap, new Rect(0, 0, width, height));

                if (_activeBitmap != null)
                {
                    double playedWidth = Math.Clamp(FractionToX(Progress, width), 0, width);
                    // Clip to played area
                    using (context.PushClip(new Rect(0, 0, playedWidth, height)))
                    {
                        context.DrawImage(_activeBitmap, new Rect(0, 0, width, height));
                    }
                }
            }

            // 2. Draw Curves (Energy, Vocals)
            RenderCurves(context, width, height);

            // Draw hover seek cursor (semi-transparent white line, only when not dragging)
            if (_hoverX >= 0 && !_isDraggingProgress && !_isDraggingCue)
            {
                context.DrawLine(RenderResourceCache.Pen(OnTheme(HoverColor), 0.35, 1), new Point(_hoverX, 0), new Point(_hoverX, height));

                // Time tooltip: show estimated position as % or mm:ss if duration known
                if (WaveformData != null && WaveformData.DurationSeconds > 0)
                {
                    double hoverFraction = Math.Clamp(XToFraction(_hoverX, width), 0, 1);
                    double hoverSecs = hoverFraction * WaveformData.DurationSeconds;
                    int mm = (int)(hoverSecs / 60);
                    int ss = (int)(hoverSecs % 60);
                    string timeLabel = $"{mm}:{ss:D2}";

                    var tf = _labels.Get(timeLabel, 10, FontWeight.Normal, OnTheme(HoverColor), 0.75);

                    double labelX = (_hoverX + 4 + tf.Width > width) ? _hoverX - tf.Width - 4 : _hoverX + 4;
                    context.DrawText(tf, new Point(labelX, 4));
                }
            }

            // Draw Playhead Line — skipped entirely when zoomed and the actual play position has
            // scrolled outside the visible window, rather than drawing a misleading line pinned
            // to the window's edge.
            double playheadX = IsRolling ? width / 2 : FractionToX(Progress, width);
            if (IsRolling || (playheadX >= 0 && playheadX <= width))
            {
                context.DrawLine(PlayheadPen(), new Point(playheadX, 0), new Point(playheadX, height));
            }

            // Trigger-point marker (Mix Transition Editor) — a persistent flag distinct from the
            // playhead, so "where does this side's mix start/end" stays visible regardless of
            // playback state.
            double? shownTrigger = _isDraggingTrigger && _triggerDragSeconds >= 0 ? _triggerDragSeconds : TriggerPointSeconds;
            if (!IsRolling && shownTrigger.HasValue && data.DurationSeconds > 0)
            {
                double triggerX = FractionToX(shownTrigger.Value / data.DurationSeconds, width);
                if (triggerX >= -1 && triggerX <= width + 1)
                {
                    context.DrawLine(RenderResourceCache.Pen(OnTheme(TriggerColor), 1, 2), new Point(triggerX, 0), new Point(triggerX, height));
                    using (context.PushTransform(Matrix.CreateTranslation(triggerX, 0)))
                        context.DrawGeometry(RenderResourceCache.Brush(OnTheme(TriggerColor)), null, TriggerFlag);
                }
            }

            RenderCues(context, width, height);

            // Snap indicator: brief cyan glow fades after magnetic snap
            if (_snapHighlightSeconds >= 0 && WaveformData != null &&
                WaveformData.DurationSeconds > 0 && _snapHighlightAlpha > 0)
            {
                double snapX = (_snapHighlightSeconds / WaveformData.DurationSeconds) * width;
                context.DrawRectangle(RenderResourceCache.Brush(SnapColor, _snapHighlightAlpha * 0.25f), null, new Rect(snapX - 4, 0, 8, height));
                context.DrawLine(RenderResourceCache.Pen(SnapColor, _snapHighlightAlpha, 2), new Point(snapX, 0), new Point(snapX, height));
            }
        }

        private void UpdateBitmapCache(Size size)
        {
            if (size.Width <= 0 || size.Height <= 0) return;

            // Dispose old bitmaps
            _baseBitmap?.Dispose();
            _activeBitmap?.Dispose();

            // Create new bitmaps
            // Note: Pixel size should match visual size * scaling, but for now 1:1 is likely fine or we get DPI
            var pixelSize = new PixelSize((int)size.Width, (int)size.Height);
            var dpi = new Vector(96, 96); // Standard DPI

            _baseBitmap = new RenderTargetBitmap(pixelSize, dpi);
            _activeBitmap = new RenderTargetBitmap(pixelSize, dpi);

            var data = WaveformData;
            var mid = size.Height / 2;
            var width = size.Width;

            // Render Unplayed (Base) State
            using (var ctx = _baseBitmap.CreateDrawingContext())
            {
                 RenderStaticToContext(ctx, data, width, size.Height, mid, false);
            }

            // Render Played (Active) State
            using (var ctx = _activeBitmap.CreateDrawingContext())
            {
                 RenderStaticToContext(ctx, data, width, size.Height, mid, true);
            }
        }

        private void RenderStaticToContext(DrawingContext context, WaveformAnalysisData data, double width, double height, double mid, bool isActive)
        {
            var samples = data.PeakData!.Length;
            double step = width / samples;

            // Zoom/pan support (Mix Transition Editor's per-side windowed view, and manual
            // scroll-to-zoom): ZoomLevel/ViewOffset were already computed correctly upstream
            // (MixTransitionViewModel) and already drove OnPointerWheelChanged's zoom-around-mouse
            // math, but this render path — the one everything actually looks at — ignored them
            // entirely and always mapped the whole track across the control's width. Widening the
            // per-sample step by ZoomLevel and shifting by ViewOffset maps only the visible
            // fraction [ViewOffset, ViewOffset + 1/ZoomLevel] of the track across [0, width];
            // samples outside that window fall outside [0, width] and are skipped by each render
            // method's existing off-screen clipping check, so no loop-bounds changes are needed.
            // At ZoomLevel == 1 (every caller except the Mix editor: Now Playing, Cue Forge, etc.)
            // zoomedStep == step and xShift == 0, so behavior is unchanged.
            double zoom = Math.Max(1.0, ZoomLevel);
            double zoomedStep = step * zoom;
            double xShift = ViewOffset * width * zoom;

            var lowData  = LowBand  ?? data.LowData;
            var midData  = MidBand  ?? data.MidData;
            var highData = HighBand ?? data.HighData;
            bool hasRgb  = lowData != null && midData != null && highData != null && lowData.Length > 0;

            if (hasRgb)
            {
                RenderTrueRgb(context, data, width, height, mid, samples, zoomedStep, lowData!, midData!, highData!, false, -xShift, isActive, zoom);
            }
            else if (FrequencyColorMode)
            {
                // Synthesize pseudo tri-band data from amplitude so freq colours still show
                // even when full-spectrum analysis hasn't run yet.
                var peak = data.PeakData!;
                var synLow  = new byte[samples];
                var synMid  = new byte[samples];
                var synHigh = new byte[samples];
                for (int i = 0; i < samples; i++)
                {
                    byte p = peak[i];
                    // Loud transients carry more low-end; quiet detail sits in highs.
                    synLow[i]  = (byte)(p > 160 ? p : 0);
                    synMid[i]  = (byte)(p is > 80 and < 220 ? p : 0);
                    synHigh[i] = (byte)(p < 110 ? (byte)(110 - p) : 0);
                }
                RenderTrueRgb(context, data, width, height, mid, samples, zoomedStep, synLow, synMid, synHigh, false, -xShift, isActive, zoom);
            }
            else
            {
                RenderSingleBandCached(context, data, width, mid, samples, zoomedStep, isActive, -xShift, zoom);
            }
        }

        private static readonly Pen StaticBasePen = new Pen(Brushes.DimGray, 1);
        private static readonly Pen StaticPlayedPen = new Pen(Brushes.DeepSkyBlue, 1);

        // Cache for RGB pens to avoid allocations
        private static readonly Pen LowBasePen = new Pen(new SolidColorBrush(Color.FromRgb(100, 0, 0), 0.35f * 0.8f), 1);
        private static readonly Pen LowPlayedPen = new Pen(new SolidColorBrush(Colors.Red, 0.8f), 1);
        private static readonly Pen MidBasePen = new Pen(new SolidColorBrush(Color.FromRgb(0, 100, 0), 0.35f * 0.7f), 1);
        private static readonly Pen MidPlayedPen = new Pen(new SolidColorBrush(Colors.Lime, 0.7f), 1);
        private static readonly Pen HighBasePen = new Pen(new SolidColorBrush(Color.FromRgb(0, 80, 100), 0.35f), 1);
        private static readonly Pen HighPlayedPen = new Pen(new SolidColorBrush(Colors.DeepSkyBlue, 1.0f), 1);

        private void RenderSingleBandCached(DrawingContext context, WaveformAnalysisData data, double width, double mid, int samples, double step, bool isActive, double xOffset = 0, double zoom = 1.0)
        {
            // Draw full waveform in one color. targetColumns is scaled by zoom so the visible
            // (zoomed-in) window still gets ~one rendered point per pixel instead of the same
            // whole-track stride spread thinly across a window a fraction of the control's width.
            int targetColumns = Math.Max(1, (int)(width * Math.Max(1.0, zoom)));
            int stride = Math.Max(1, samples / targetColumns);
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                for (int i = 0; i < samples; i += stride)
                {
                    double x = (i * step) + xOffset;
                    if (x < -step || x > width + step) continue;
                    double h = Math.Min((data.PeakData![i] / 255.0) * mid * (Gain > 0 ? Gain : 1.0), mid);
                    if (h < 0.5) continue;
                    ctx.BeginFigure(new Point(x, mid - h), false);
                    ctx.LineTo(new Point(x, mid + h));
                }
            }
            context.DrawGeometry(null, isActive ? StaticPlayedPen : StaticBasePen, geom);
        }



        // Optimzied TrueRGB: Renders FULL waveform with specific opacity/brightness
        private void RenderTrueRgb(DrawingContext context, WaveformAnalysisData data, double width, double height, double mid, int samples, double step, byte[] low, byte[] midB, byte[] high, bool isRolling, double currentXOffset = 0, bool isActive = true, double zoom = 1.0)
        {
            var playedLimit = (int)(Progress * samples);
            var peak = data.PeakData!;
            // targetColumns scaled by zoom so a zoomed-in window (e.g. the Mix Transition
            // Editor's per-side view) still samples at ~one point per pixel of the *visible*
            // window instead of the whole-track stride, which would otherwise spread native
            // detail thinly and only let a quarter of it land on-screen at 4x zoom.
            int targetColumns = Math.Max(1, (int)(width * Math.Max(1.0, zoom)));
            int stride = Math.Max(1, samples / targetColumns);

            // Segmented Energy Tinting (Phase 25)
            var energyList = SegmentedEnergy?.ToList();
            var cuesList = Cues?.OrderBy(c => c.Timestamp).ToList();
            double duration = data.DurationSeconds > 0 ? data.DurationSeconds : samples / 100.0;

            // Palette — Neon (default) or Classic RGB, per the Waveform Appearance setting.
            Color lowColor, midColor, highColor;
            if (UseNeonPalette)
            {
                lowColor = Color.FromRgb(255, 40, 100);   // Hot Pink / Red
                midColor = Color.FromRgb(0, 255, 120);    // Neon Green
                highColor = Color.FromRgb(0, 200, 255);   // Cyan / Blue
            }
            else
            {
                lowColor = Color.FromRgb(255, 68, 68);    // Classic red
                midColor = Color.FromRgb(68, 255, 136);   // Classic green
                highColor = Color.FromRgb(68, 170, 255);  // Classic blue
            }

            double gain = Gain > 0 ? Gain : 1.0;

            int safeLen = Math.Min(samples, Math.Min(peak.Length, Math.Min(low.Length, Math.Min(midB.Length, high.Length))));
            for (int i = 0; i < safeLen; i += stride)
            {

                double h = Math.Min((peak[i] / 255.0) * mid * gain, mid);
                if (h < 0.5) continue;

                double x = (i * step) + currentXOffset;
                if (x < -step || x > width + step) continue;

                    // Resolve Energy Tint
                    float energyTint = 0.5f; // Neutral 5
                    if (energyList != null && cuesList != null)
                    {
                        double sec = (i / (double)samples) * duration;
                        int segmentIdx = 0;
                        for (int j = 0; j < cuesList.Count; j++)
                        {
                            if (sec >= cuesList[j].Timestamp) segmentIdx = j;
                            else break;
                        }
                        if (segmentIdx < energyList.Count) energyTint = energyList[segmentIdx] / 10.0f;
                    }

                    // Intensity-based blending
                    double l = low[i] / 255.0;
                    double m = midB[i] / 255.0;
                    double hf = high[i] / 255.0;
                    double total = l + m + hf;

                    if (total > 0)
                    {
                        byte r = (byte)Math.Clamp((l * lowColor.R + m * midColor.R + hf * highColor.R) / total, 0, 255);
                        byte g = (byte)Math.Clamp((l * lowColor.G + m * midColor.G + hf * highColor.G) / total, 0, 255);
                        byte b = (byte)Math.Clamp((l * lowColor.B + m * midColor.B + hf * highColor.B) / total, 0, 255);

                        // Apply Energy Temperature (MIK Parity: Blue -> Green -> Yellow -> Red)
                        // This uses a spectral shift based on energyTint (0.0 - 1.0)
                        float t = energyTint;
                        byte targetR = (byte)(t < 0.5f ? 0 : Math.Clamp((t - 0.5f) * 2 * 255, 0, 255));
                        byte targetG = (byte)Math.Clamp((1.0f - Math.Abs(t - 0.5f) * 2) * 255, 0, 255);
                        byte targetB = (byte)(t > 0.5f ? 0 : Math.Clamp((0.5f - t) * 2 * 255, 0, 255));

                        // Blend the spectral tint into the frequency-based color
                        r = (byte)Math.Clamp((r * 0.7f) + (targetR * 0.3f), 0, 255);
                        g = (byte)Math.Clamp((g * 0.7f) + (targetG * 0.3f), 0, 255);
                        b = (byte)Math.Clamp((b * 0.7f) + (targetB * 0.3f), 0, 255);

                        bool isPlayed = isRolling ? (i <= playedLimit) : isActive;
                        float opacity = isPlayed ? 1.0f : 0.35f;

                    var col = Color.FromArgb((byte)(opacity * 255), r, g, b);
                    context.DrawLine(GetOrCreateRgbColumnPen(col), new Point(x, mid - h), new Point(x, mid + h));
                }
            }
        }

        // RenderTrueRgb draws one column at a time, each with its own (continuously blended, so
        // rarely identical to its neighbor) color — `new Pen(new SolidColorBrush(col), 1)` inside
        // that loop allocated two objects per column, up to ~1000+ per bitmap rebuild (this method
        // only runs on an actual _isDirty rebuild — data/zoom change or an active cue drag — not
        // every frame, but those rebuilds can happen up to 30x/sec while dragging). Caching by
        // exact color reuses the same Pen for any repeat, at zero visual difference. Capped since
        // colors are a continuous blend — an unbounded cache from one long zoom/drag session could
        // otherwise grow without limit.
        private readonly Dictionary<Color, Pen> _rgbColumnPenCache = new();
        private const int MaxRgbColumnPenCacheEntries = 4096;

        private Pen GetOrCreateRgbColumnPen(Color color)
        {
            if (_rgbColumnPenCache.TryGetValue(color, out var pen)) return pen;

            pen = new Pen(new SolidColorBrush(color), 1);
            if (_rgbColumnPenCache.Count >= MaxRgbColumnPenCacheEntries) _rgbColumnPenCache.Clear();
            _rgbColumnPenCache[color] = pen;
            return pen;
        }
        private void DrawBandBatch(DrawingContext context, byte[] data, int samples, double step, double mid, int playedLimit, Pen basePen, Pen playedPen)
        {
            var baseGeom = new StreamGeometry();
            using (var ctx = baseGeom.Open())
            {
                for (int i = playedLimit; i < Math.Min(samples, data.Length); i++)
                {
                    double h = (data[i] / 255.0) * mid;
                    if (h < 0.5) continue;
                    double x = i * step;
                    ctx.BeginFigure(new Point(x, mid - h), false);
                    ctx.LineTo(new Point(x, mid + h));
                }
            }
            context.DrawGeometry(null, basePen, baseGeom);

            var playedGeom = new StreamGeometry();
            using (var ctx = playedGeom.Open())
            {
                for (int i = 0; i < Math.Min(playedLimit, data.Length); i++)
                {
                    double h = (data[i] / 255.0) * mid;
                    if (h < 0.5) continue;
                    double x = i * step;
                    ctx.BeginFigure(new Point(x, mid - h), false);
                    ctx.LineTo(new Point(x, mid + h));
                }
            }
            context.DrawGeometry(null, playedPen, playedGeom);
        }

        private void RenderRolling(DrawingContext context, WaveformAnalysisData data, double width, double height, double mid)
        {
            double windowSec = 10.0;
            double pixelsPerSec = width / windowSec;
            double currentSec = Progress * data.DurationSeconds;
            double startSec = currentSec - (windowSec / 2);

            int samplesPerSec = (int)(data.PeakData!.Length / data.DurationSeconds);
            int startIdx = (int)(startSec * samplesPerSec);
            double startX = (width / 2) + ( (startSec - currentSec) * pixelsPerSec );

            var lowData = LowBand ?? data.LowData;
            var midData = MidBand ?? data.MidData;
            var highData = HighBand ?? data.HighData;
            bool hasRgb = lowData != null && midData != null && highData != null && lowData.Length > 0;

            if (hasRgb)
            {
                // step = pixels per sample.
                // pixelsPerSec = width / 10.0
                // samplesPerSec = total_samples / duration
                // step = pixelsPerSec / samplesPerSec
                double step = pixelsPerSec / samplesPerSec;
                RenderTrueRgb(context, data, width, height, mid, data.PeakData.Length, step, lowData!, midData!, highData!, true, (width / 2) - (currentSec * pixelsPerSec), true);
            }
            else
            {
                // Fallback to static blue if no RGB
                int endIdx = startIdx + (int)(windowSec * samplesPerSec);
                int playedLimit = (int)(Progress * data.PeakData.Length);
                var playedGeom = new StreamGeometry();
                var baseGeom = new StreamGeometry();
                using (var pCtx = playedGeom.Open())
                using (var bCtx = baseGeom.Open())
                {
                    for (int i = startIdx; i <= endIdx; i++)
                    {
                        if (i < 0 || i >= data.PeakData.Length) continue;
                        double sampleSec = (double)i / samplesPerSec;
                        double x = (width / 2) + (sampleSec - currentSec) * pixelsPerSec;
                        double h = (data.PeakData[i] / 255.0) * mid;
                        var ctx = i <= playedLimit ? pCtx : bCtx;
                        ctx.BeginFigure(new Point(x, mid - h), false);
                        ctx.LineTo(new Point(x, mid + h));
                    }
                }
                context.DrawGeometry(null, StaticPlayedPen, playedGeom);
                context.DrawGeometry(null, StaticBasePen, baseGeom);
            }
        }

        // Caches RenderPhraseSegments' sorted-by-start list, keyed by reference to the source
        // IEnumerable — PhraseSegments only gets reassigned when the underlying data actually
        // changes, so a reference-equality check is enough to skip re-sorting. Without this, every
        // single render call re-sorted and reallocated the list, including every hover-triggered
        // InvalidateVisual() from OnPointerMoved (segments don't change between hover frames).
        private System.Collections.Generic.IEnumerable<PhraseSegment>? _sortedPhraseSegmentsSource;
        private List<PhraseSegment>? _sortedPhraseSegmentsCache;

        // ── Per-frame drawing resources (#318): nothing below is allocated inside a frame ──────
        /// <summary>Lines made for a dark background, darkened where the waveform lies on a light one.</summary>
        private Color OnTheme(Color color) => ActualThemeVariant == global::Avalonia.Styling.ThemeVariant.Light ? Utils.ThemedBrush.ReadableOnLight(color) : color;

        private static readonly Color HoverColor = Colors.White;
        private static readonly Color TriggerColor = Color.FromRgb(0xFF, 0xD7, 0x00); // amber — distinct from the white playhead
        private static readonly Color SnapColor = Color.FromRgb(0, 207, 255);
        private static readonly Color EnergyCurveColor = Color.FromRgb(255, 255, 0);
        private static readonly Color VocalCurveColor = Color.FromRgb(189, 16, 224);
        private static readonly Color SuggestedLabelBackground = Color.Parse("#553D2E");
        private static readonly StreamGeometry TriggerFlag = BuildTriggerFlag();
        private readonly FormattedTextCache _labels = new();
        private readonly Dictionary<(System.Collections.Generic.IEnumerable<float> Points, double Width, double Height), StreamGeometry> _curveGeometries = new();
        private readonly List<(double X, OrbitCue Cue, Color Color)> _regularCues = new();
        private readonly Dictionary<(string Name, bool Suggested), string> _shortLabels = new();
        private List<float>? _vocalCurveList;
        private System.Collections.Generic.IEnumerable<float>? _vocalCurveSource;
        private IBrush? _playheadPenBrush;
        private IPen? _playheadPen;

        private static StreamGeometry BuildTriggerFlag()
        {
            const double flagSize = 8;
            var flag = new StreamGeometry();
            using (var ctx = flag.Open())
            {
                ctx.BeginFigure(new Point(0, 0), true);
                ctx.LineTo(new Point(flagSize, flagSize * 0.6));
                ctx.LineTo(new Point(0, flagSize * 1.2));
                ctx.EndFigure(true);
            }
            return flag;
        }

        /// <summary>The vocal curve as a list, re-materialised only when the bound collection changes.</summary>
        private List<float>? VocalCurveList()
        {
            var source = VocalDensityCurve;
            if (!ReferenceEquals(source, _vocalCurveSource))
            {
                _vocalCurveSource = source;
                _vocalCurveList = source?.ToList();
            }
            return _vocalCurveList;
        }

        private IPen PlayheadPen()
        {
            var brush = PlayheadBrush ?? Brushes.White;
            if (!ReferenceEquals(brush, _playheadPenBrush) || _playheadPen is null)
            {
                _playheadPenBrush = brush;
                _playheadPen = RenderResourceCache.Pen(brush, 2);
            }
            return _playheadPen;
        }

        private void RenderPhraseSegments(DrawingContext context, double width, double height)
        {
            if (!ShowPhraseSections) return;

            var segments = PhraseSegments;
            var data = WaveformData;
            if (segments == null || data == null || data.DurationSeconds <= 0) return;

            if (Bpm > 0)
            {
                double phraseSeconds = (16d * 4d * 60d) / Bpm;
                if (phraseSeconds > 0)
                {
                    for (double t = 0; t < data.DurationSeconds; t += phraseSeconds)
                    {
                        double gridX = (t / data.DurationSeconds) * width;
                        context.DrawLine(RenderResourceCache.Pen(OnTheme(Colors.White), 48 / 255.0, 1), new Point(gridX, 0), new Point(gridX, height));
                    }
                }
            }

            List<PhraseSegment> sorted;
            if (ReferenceEquals(segments, _sortedPhraseSegmentsSource) && _sortedPhraseSegmentsCache != null)
            {
                sorted = _sortedPhraseSegmentsCache;
            }
            else
            {
                sorted = System.Linq.Enumerable.OrderBy(segments, s => s.Start).ToList();
                _sortedPhraseSegmentsSource = segments;
                _sortedPhraseSegmentsCache = sorted;
            }
            for (int i = 0; i < sorted.Count; i++)
            {
                var s = sorted[i];
                double x = (s.Start / data.DurationSeconds) * width;
                double nextX = width;

                if (i < sorted.Count - 1)
                    nextX = (sorted[i + 1].Start / data.DurationSeconds) * width;

                if (x >= width || nextX <= 0) continue;

                var (brush, labelColor) = ResolvePhraseVisuals(s);
                context.DrawRectangle(brush, null, new Rect(x, 0, Math.Max(0, nextX - x), height));

                if (IsEditing)
                {
                    var handleBrush = RenderResourceCache.Brush(labelColor, 0.85f);
                    var handlePen = RenderResourceCache.Pen(labelColor, 0.85f, 2);

                    context.DrawRectangle(handleBrush, null, new Rect(x - HandleWidth / 2, 0, HandleWidth, 15));
                    context.DrawLine(handlePen, new Point(x, 15), new Point(x, height));

                    context.DrawRectangle(handleBrush, null, new Rect(nextX - HandleWidth / 2, height - 15, HandleWidth, 15));
                    context.DrawLine(handlePen, new Point(nextX, 0), new Point(nextX, height - 15));
                }

                var formattedText = _labels.Get(s.Label.ToUpperInvariant(), 9, FontWeight.Bold, labelColor, 0.72f);
                context.DrawText(formattedText, new Point(x + 4, height - formattedText.Height - 4));
            }
        }

        private static (IBrush Brush, Color LabelColor) ResolvePhraseVisuals(PhraseSegment segment)
        {
            var label = segment.Label ?? string.Empty;

            if (label.Contains("intro", StringComparison.OrdinalIgnoreCase))
                return (IntroPhraseBrush, Color.Parse("#7FB3FF"));
            if (label.Contains("build", StringComparison.OrdinalIgnoreCase) || label.Contains("riser", StringComparison.OrdinalIgnoreCase))
                return (BuildPhraseBrush, Color.Parse("#FFB347"));
            if (label.Contains("drop", StringComparison.OrdinalIgnoreCase) || label.Contains("chorus", StringComparison.OrdinalIgnoreCase))
                return (DropPhraseBrush, Color.Parse("#FF6A7A"));
            if (label.Contains("break", StringComparison.OrdinalIgnoreCase) || label.Contains("bridge", StringComparison.OrdinalIgnoreCase))
                return (BreakPhraseBrush, Color.Parse("#C084FC"));
            if (label.Contains("outro", StringComparison.OrdinalIgnoreCase))
                return (OutroPhraseBrush, Color.Parse("#AAB7C4"));

            var parsed = RenderResourceCache.ParseColor(segment.Color, Color.FromRgb(0x70, 0x80, 0x90));
            return (RenderResourceCache.Brush(parsed, 0.16f), parsed);
        }

        private void RenderCurves(DrawingContext context, double width, double height)
        {
            var energy = EnergyCurve;
            var vocals = VocalDensityCurve;

            if (energy == null && vocals == null) return;

            // Draw Energy Curve (Yellow glow)
            if (energy != null && ShowEnergyCurve)
            {
                RenderCurve(context, energy, width, height, OnTheme(EnergyCurveColor), 0.6f);
            }

            // Draw Vocal Curve (Purple glow) — same toggle as the vocal ghost pulse layer, one
            // "show vocal info" setting rather than splitting it into two.
            if (vocals != null && ShowVocalGhost)
            {
                RenderCurve(context, VocalCurveList() ?? vocals, width, height, VocalCurveColor, 0.5f);
            }
        }

        private void RenderCurve(DrawingContext context, System.Collections.Generic.IEnumerable<float> points, double width, double height, Color color, float opacity)
        {
            // The curve only changes when its data or the control size does (#318): reuse the geometry.
            var key = (points, width, height);
            if (!_curveGeometries.TryGetValue(key, out var geom))
            {
                var list = points as IReadOnlyList<float> ?? System.Linq.Enumerable.ToList(points);
                if (list.Count < 2) return;

                double step = width / (list.Count - 1);
                geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    ctx.BeginFigure(new Point(0, height - (list[0] * height)), false);
                    for (int i = 1; i < list.Count; i++)
                    {
                        ctx.LineTo(new Point(i * step, height - (list[i] * height)));
                    }
                }
                if (_curveGeometries.Count >= 8) _curveGeometries.Clear();
                _curveGeometries[key] = geom;
            }

            context.DrawGeometry(null, RenderResourceCache.Pen(color, opacity, 1.5, PenLineCap.Round, PenLineJoin.Round), geom);
        }

        private void RenderCues(DrawingContext context, double width, double height)
        {
            var cues = Cues;
            var data = WaveformData;
            if (cues == null || data == null || data.DurationSeconds <= 0) return;

            // Loop regions first (their in/out lines + label are wide apart by nature — the
            // collision problem below is specific to regular point cues, which cluster tightly
            // right before a drop).
            foreach (var cue in cues)
            {
                if (!(cue.IsLoop && cue.LoopEndSeconds > cue.Timestamp)) continue;
                double x = GetCueX(cue, data);
                if (x > width) continue;

                var color = RenderResourceCache.ParseColor(cue.Color, Colors.White);
                double xEnd = FractionToX(cue.LoopEndSeconds / data.DurationSeconds, width);
                if (x < 0) x = 0;
                if (xEnd > width) xEnd = width;
                double bandWidth = xEnd - x;
                if (bandWidth > 0)
                {
                    context.DrawRectangle(RenderResourceCache.Brush(color, 0.18), null, new Rect(x, 0, bandWidth, height));
                    context.DrawLine(RenderResourceCache.Pen(color, 1.0, 2), new Point(x, 0), new Point(x, height));
                    context.DrawLine(RenderResourceCache.Pen(color, 0.7, 2), new Point(xEnd, 0), new Point(xEnd, height));
                    var ft = _labels.Get(cue.Name ?? "Loop", 10, FontWeight.Bold, color);
                    context.DrawRectangle(RenderResourceCache.Brush(Colors.Black, 0.6), null, new Rect(x + 4, 2, ft.Width + 4, ft.Height));
                    context.DrawText(ft, new Point(x + 6, 2));
                }
            }

            // Regular cue points: draw every vertical line first, at its true timestamp — line
            // position must never move to make room for a label. Label PLACEMENT is a separate
            // pass afterward, sorted left-to-right regardless of the Cues collection's own order,
            // so tier assignment is stable and cues that cluster right before a drop (the classic
            // "32 Beats to Drop 1" / "16 Beats to Drop 1" / "Drop 1" trio, a few seconds apart)
            // stagger onto separate rows instead of stacking into illegible mush.
            var regular = _regularCues;
            regular.Clear();
            foreach (var cue in cues)
            {
                if (cue.IsLoop && cue.LoopEndSeconds > cue.Timestamp) continue;
                double x = GetCueX(cue, data);
                if (x > width || x < 0) continue;

                var color = RenderResourceCache.ParseColor(cue.Color, Colors.White);
                bool suggested = cue.IsSuggested;
                context.DrawLine(RenderResourceCache.Pen(color, suggested ? 1.0 : 0.8, suggested ? 3 : 2), new Point(x, 0), new Point(x, height));
                regular.Add((x, cue, color));
            }

            var onLight = ActualThemeVariant == global::Avalonia.Styling.ThemeVariant.Light;
            const double tierHeight = 13.0;
            const int maxTiers = 3;
            const double labelGap = 4.0;
            var tierRightEdge = new double[maxTiers];
            for (int i = 0; i < maxTiers; i++) tierRightEdge[i] = double.NegativeInfinity;

            regular.Sort(static (a, b) => a.X.CompareTo(b.X));
            foreach (var (x, cue, color) in regular)
            {
                bool suggested = cue.IsSuggested;
                var name = cue.Name ?? cue.Role.ToString();
                if (!_shortLabels.TryGetValue((name, suggested), out var label))
                {
                    if (_shortLabels.Count > 512) _shortLabels.Clear();
                    label = ShortenApproachMarkerLabel(name);
                    if (suggested) label = "★ " + label;
                    _shortLabels[(name, suggested)] = label;
                }

                var ft = _labels.Get(label, 10, FontWeight.Bold, suggested ? Colors.Gold : color);

                int tier = 0;
                while (tier < maxTiers - 1 && x < tierRightEdge[tier] + labelGap) tier++;

                double labelX = x + 4;
                if (labelX < tierRightEdge[tier] + labelGap) labelX = tierRightEdge[tier] + labelGap;

                double y = 2 + tier * tierHeight;

                // Micro-stem: only needed when the label had to slide sideways to dodge a
                // collision — a thin connector back to the cue's true x position, so an offset
                // label still reads as "belongs to that line", not "belongs to wherever it landed".
                if (labelX > x + 4 + 0.5)
                {
                    context.DrawLine(RenderResourceCache.Pen(color, 0.5, 1),
                        new Point(x, y + ft.Height), new Point(labelX, y + ft.Height));
                }

                context.DrawRectangle(RenderResourceCache.Brush(suggested ? SuggestedLabelBackground : Colors.Black, suggested || onLight ? 0.85 : 0.6), null, new Rect(labelX, y, ft.Width + 4, ft.Height));
                context.DrawText(ft, new Point(labelX + 2, y));

                tierRightEdge[tier] = labelX + ft.Width + 4;
            }
        }

        /// <summary>CueGenerationService's real schema labels the bars-out-from-a-drop approach
        /// markers "16 Bars to Drop 1" / "8 Bars to Drop 1" — descriptive, but three of these
        /// (the two approach markers plus the actual "Drop 1" cue they lead into) land within a
        /// few seconds of each other, which is exactly the case RenderCues most needs to keep
        /// legible. Shortens the pattern to DJ shorthand ("-16", "-8"); leaves the destination
        /// cue's own label ("Drop 1") untouched — that one still needs its full name.</summary>
        private static string ShortenApproachMarkerLabel(string label)
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                label, @"^(\d+)\s+(?:Bars?|Beats?)\s+to\s+.+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? $"-{match.Groups[1].Value}" : label;
        }
    }

    public class VocalGhostDrawOperation : ICustomDrawOperation
    {
        public Rect Bounds { get; }
        private readonly System.Collections.Generic.List<float> _vocalData;
        private readonly double _duration;
        private readonly float _progress;
        private readonly float _opacity;
        private readonly bool _isRolling;
        private readonly double _zoom;
        private readonly double _offset;

        public VocalGhostDrawOperation(Rect bounds, System.Collections.Generic.List<float> vocalData, double duration, float progress, float opacity, bool isRolling, double zoom, double offset)
        {
            Bounds = bounds;
            _vocalData = vocalData;
            _duration = duration;
            _progress = progress;
            _opacity = opacity;
            _isRolling = isRolling;
            _zoom = zoom;
            _offset = offset;
        }

        public void Dispose() { }

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Render(ImmediateDrawingContext context)
        {
            try
            {
            var lease = context.TryGetFeature<ISkiaSharpApiLease>();
            if (lease == null) return;

            using var canvas = lease.SkCanvas;
            canvas.Save();

            var width = (float)Bounds.Width;
            var height = (float)Bounds.Height;
            var samples = _vocalData.Count;

            // Neon Purple (#B450FF) -> SKColor
            var baseColor = new SKColor(180, 80, 255, (byte)(_opacity * 255));

            using var paint = new SKPaint
            {
                Color = baseColor,
                BlendMode = SKBlendMode.Screen,
                IsAntialias = true,
                Style = SKPaintStyle.Fill
            };

            // Create Gradient Shader (Vertical)
            var colors = new SKColor[] { SKColors.Transparent, baseColor, SKColors.Transparent };
            var pos = new float[] { 0.0f, 0.5f, 1.0f };
            using var shader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(0, height),
                colors,
                pos,
                SKShaderTileMode.Clamp);

            paint.Shader = shader;

            double duration = _duration > 0 ? _duration : 1.0;

            // Visible Range
            double visibleDuration = duration / _zoom;
            double startTime = _offset * duration;
            double endTime = startTime + visibleDuration;

            int startIndex = (int)((startTime / duration) * samples);
            int endIndex = (int)((endTime / duration) * samples);

            startIndex = Math.Clamp(startIndex, 0, samples - 1);
            endIndex = Math.Clamp(endIndex, 0, samples - 1);

            int range = endIndex - startIndex;
            if (range <= 0) { canvas.Restore(); return; }

            // Step size for performance
            int step = Math.Max(1, range / (int)width);

            float lastX = -1;

            for (int i = startIndex; i < endIndex; i += step)
            {
                if (i >= _vocalData.Count) break;

                float prob = _vocalData[i];

                // Logic: InstProb < 0.2 means High Vocal Presence (Vocal Pocket)
                if (prob < 0.2f)
                {
                    // Map index to X
                    double sampleTime = (i / (double)samples) * duration;
                    double relTime = sampleTime - startTime;
                    double relPos = relTime / visibleDuration;

                    float x = (float)(relPos * width);
                    float w = Math.Max(1.0f, (float)(width / range) * step);

                    if (x > lastX)
                    {
                        canvas.DrawRect(x, 0, w, height, paint);
                        lastX = x + w;
                    }
                }
            }

            canvas.Restore();
            }
            catch (Exception ex)
            {
                // Render-thread exceptions bypass all managed exception handling and hard-crash
                // the process with zero trace. Skip the frame instead of taking the app down.
                Serilog.Log.Warning(ex, "WaveformControl: vocal-ghost render tick failed — skipping frame");
            }
        }
    }
}
