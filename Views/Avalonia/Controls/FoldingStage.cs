using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace SLSKDONET.Views.Avalonia.Controls;

/// <summary>
/// Cue Forge's waveform area. Three children: the edited track's lane, the other track's lane, and both tracks as
/// one overlapping waveform. It shows one of four views: the overlap, both lanes, or one track by itself.
/// Going from any view to any other is one movement: every part goes from where it is now to where it belongs, on
/// one progress (<see cref="Step"/>) that <see cref="Moved"/> passes on, so the zoom can go along with it.
/// Duration and easing are in Themes/Motion.axaml, so "Reduce motion" switches it off.
/// </summary>
public sealed class FoldingStage : Panel
{
    private const double Gap = 4, SwingDegrees = 30, TiltDegrees = 2.5, Depth = 1400;

    public static readonly StyledProperty<bool> IsSplitProperty = AvaloniaProperty.Register<FoldingStage, bool>(nameof(IsSplit));
    /// <summary>There is a second track. Without one the first child has all the room.</summary>
    public bool IsSplit { get => GetValue(IsSplitProperty); set => SetValue(IsSplitProperty, value); }

    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<FoldingStage, bool>(nameof(IsOpen), true);
    /// <summary>Lanes; closed is the overlap.</summary>
    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    public static readonly StyledProperty<int> SoloProperty = AvaloniaProperty.Register<FoldingStage, int>(nameof(Solo));
    /// <summary>The lane that has all the room: -1 the upper, 1 the lower, 0 neither.</summary>
    public int Solo { get => GetValue(SoloProperty); set => SetValue(SoloProperty, value); }

    public static readonly StyledProperty<bool> EditedIsLowerProperty = AvaloniaProperty.Register<FoldingStage, bool>(nameof(EditedIsLower));
    /// <summary>The edited track comes in, so it is the lower lane.</summary>
    public bool EditedIsLower { get => GetValue(EditedIsLowerProperty); set => SetValue(EditedIsLowerProperty, value); }

    public static readonly StyledProperty<double> StepProperty = AvaloniaProperty.Register<FoldingStage, double>(nameof(Step));
    /// <summary>Counts the movements; its transition is the movement.</summary>
    public double Step { get => GetValue(StepProperty); set => SetValue(StepProperty, value); }

    public static readonly DirectProperty<FoldingStage, double> PartingProperty =
        AvaloniaProperty.RegisterDirect<FoldingStage, double>(nameof(Parting), o => o.Parting);
    private double _parting;
    /// <summary>How far the overlap's own two waveforms are apart, so they go along with the lanes they turn into.</summary>
    public double Parting { get => _parting; private set => SetAndRaise(PartingProperty, ref _parting, value); }

    public static readonly StyledProperty<double> TiltXProperty = AvaloniaProperty.Register<FoldingStage, double>(nameof(TiltX));
    /// <summary>The closed waveform leans towards the pointer: -1 (left) to 1 (right).</summary>
    public double TiltX { get => GetValue(TiltXProperty); set => SetValue(TiltXProperty, value); }

    public static readonly StyledProperty<double> TiltYProperty = AvaloniaProperty.Register<FoldingStage, double>(nameof(TiltY));
    public double TiltY { get => GetValue(TiltYProperty); set => SetValue(TiltYProperty, value); }

    /// <summary>Each frame of a movement, 0 to 1; 1 is the last.</summary>
    public event Action<double>? Moved;

    /// <summary>Where a part is: its place in the stage and how solid it is.</summary>
    private readonly record struct Pose(Rect At, double Opacity)
    {
        public Pose Towards(Pose to, double p) => new(new Rect(
            At.X + (to.At.X - At.X) * p, At.Y + (to.At.Y - At.Y) * p,
            At.Width + (to.At.Width - At.Width) * p, At.Height + (to.At.Height - At.Height) * p), Opacity + (to.Opacity - Opacity) * p);
    }

    private readonly record struct Poses(Pose Upper, Pose Lower, Pose Overlap, double Parting)
    {
        public Poses Towards(Poses to, double p) =>
            new(Upper.Towards(to.Upper, p), Lower.Towards(to.Lower, p), Overlap.Towards(to.Overlap, p), Parting + (to.Parting - Parting) * p);
        public Poses Shift(Vector by) =>
            new(Upper with { At = Upper.At.Translate(by) }, Lower with { At = Lower.At.Translate(by) }, Overlap with { At = Overlap.At.Translate(by) }, Parting);
    }

    private readonly Rotate3DTransform _editedSwing = new() { Depth = Depth }, _partnerSwing = new() { Depth = Depth }, _overlayTilt = new();
    private Poses _from, _goal;
    private double _start, _target; // of Step
    private bool _moving, _starting;
    private Point? _origin;
    private TaskCompletionSource? _arrived;

    static FoldingStage()
    {
        AffectsMeasure<FoldingStage>(IsSplitProperty, IsOpenProperty, SoloProperty, EditedIsLowerProperty);
    }

    private Control? Edited => Children.Count > 0 ? Children[0] : null;
    private Control? Partner => Children.Count > 1 ? Children[1] : null;
    private Control? Closed => Children.Count > 2 ? Children[2] : null;

    public bool IsMoving => _moving;

    /// <summary>Completes when nothing moves any more.</summary>
    public Task Arrived() => _moving ? (_arrived ??= new TaskCompletionSource()).Task : Task.CompletedTask;

    /// <summary>How far the movement is, 0 to 1.</summary>
    public double Progress => _held ?? (_moving ? Math.Clamp((Step - _start) / (_target - _start), 0, 1) : 1);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsSplitProperty) Finish(); // a mix that comes or goes stands in its place at once
        else if (change.Property == IsOpenProperty) Begin(Target(!IsOpen, Solo));
        else if (change.Property == SoloProperty) Begin(Target(IsOpen, change.GetOldValue<int>()));
        // The track you see by itself becomes the other one of the mix: it keeps its place.
        else if (change.Property == EditedIsLowerProperty && Solo == (EditedIsLower ? -1 : 1)) { Finish(); SetCurrentValue(SoloProperty, -Solo); Finish(); }
        else if (change.Property == StepProperty && _moving && !_starting) Advance();
        else if (change.Property == TiltXProperty || change.Property == TiltYProperty) Tilt();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Finish(); // nobody sees the rest, and somebody may be waiting for it
    }

    private void Begin(Poses rest)
    {
        if (!IsSplit || VisualRoot == null || Bounds.Width <= 0) { Finish(); return; }
        _from = _moving ? _from.Towards(_goal, Progress) : rest;
        _goal = Target(IsOpen, Solo);
        _held = null;
        _start = Step;
        _target += 1; // always a new value, so a movement on its way turns to the new view
        _moving = true;
        TiltX = TiltY = 0;
        // Without a transition Step is there at once, and so is everything else.
        _starting = true;
        try { Step = _target; }
        finally { _starting = false; }
        if (Step >= _target) Finish();
        else InvalidateArrange();
    }

    /// <summary>For pictures and tests: stops the movement at this progress.</summary>
    internal void HoldAt(double progress) { if (_moving) Advance((_held = progress).Value); }
    private double? _held;

    private void Advance() => Advance(Progress);

    private void Advance(double p)
    {
        if (p >= 1) { Finish(); return; }
        InvalidateArrange();
        Moved?.Invoke(p);
    }

    private void Finish()
    {
        bool moved = _moving;
        _moving = false;
        _held = null;
        InvalidateArrange();
        if (moved) Moved?.Invoke(1);
        var arrived = _arrived;
        _arrived = null;
        arrived?.TrySetResult();
    }

    // ── Where everything belongs ──────────────────────────────────────────

    /// <summary>The edited lane also has the vocals, lyrics and zoom row, so it gets a little more of the height.</summary>
    private const double EditedExtra = 24;
    private static double LaneHeight(double height, bool edited) =>
        Math.Max(0, (height - Gap) / 2 + (height < 200 ? 0 : edited ? EditedExtra : -EditedExtra));

    private Poses Target(bool open, int solo) => Target(Bounds.Size, open, solo);

    private Poses Target(Size size, bool open, int solo)
    {
        var whole = new Rect(size);
        if (!open) return new(new(whole, 0), new(whole, 0), new(whole, 1), 0);
        double upper = LaneHeight(size.Height, edited: !EditedIsLower), lower = LaneHeight(size.Height, edited: EditedIsLower);
        // The lane that makes room is pushed out over its own edge.
        return new(
            solo < 0 ? new(whole, 1) : new(new Rect(0, solo > 0 ? -upper - Gap : 0, size.Width, upper), solo > 0 ? 0 : 1),
            solo > 0 ? new(whole, 1) : new(new Rect(0, size.Height - lower + (solo < 0 ? lower + Gap : 0), size.Width, lower), solo < 0 ? 0 : 1),
            new(whole, 0), solo == 0 ? 1 : 0);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(availableSize);
        return default;
    }

    protected override void ArrangeCore(Rect finalRect)
    {
        // Rows above can come or go with the view: what moves starts from where it was on the page.
        if (_moving && _origin is { } was && was != finalRect.Position) _from = _from.Shift(was - finalRect.Position);
        _origin = finalRect.Position;
        base.ArrangeCore(finalRect);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (!IsSplit)
        {
            Clip = null;
            Place(Edited, _editedSwing, new(new Rect(finalSize), 1), 0);
            Place(Partner, _partnerSwing, new(new Rect(finalSize), 0), 0);
            Place(Closed, null, new(new Rect(finalSize), 0), 0);
            Parting = 0;
            return finalSize;
        }
        _goal = Target(finalSize, IsOpen, Solo);
        double p = Progress;
        var now = _moving ? _from.Towards(_goal, p) : _goal;
        // Flat at both ends, and the same there as back.
        double swing = _moving ? SwingDegrees * Math.Pow(Math.Sin(Math.PI * p), 2) : 0;
        // Nothing slides over the buttons around it.
        Clip = _moving ? new RectangleGeometry(new Rect(finalSize)) : null;
        Place(EditedIsLower ? Partner : Edited, EditedIsLower ? _partnerSwing : _editedSwing, now.Upper, swing);
        Place(EditedIsLower ? Edited : Partner, EditedIsLower ? _editedSwing : _partnerSwing, now.Lower, -swing);
        Place(Closed, null, now.Overlap, 0);
        Parting = now.Parting;
        return finalSize;
    }

    private void Place(Control? part, Rotate3DTransform? swing, Pose pose, double angle)
    {
        if (part == null) return;
        part.IsVisible = pose.Opacity > 0.001;
        part.IsHitTestVisible = !_moving && pose.Opacity >= 1;
        part.Opacity = pose.Opacity;
        if (!part.IsVisible) { part.RenderTransform = null; return; }
        part.Measure(pose.At.Size);
        part.Arrange(pose.At);
        if (swing == null) return;
        swing.AngleX = angle;
        part.RenderTransform = angle == 0 ? null : swing;
    }

    // ── The overlap leans towards the pointer ─────────────────────────────

    private void Tilt()
    {
        if (Closed is not { } closed) return;
        if (Math.Abs(TiltX) < 0.005 && Math.Abs(TiltY) < 0.005) { closed.RenderTransform = null; return; }
        _overlayTilt.Depth = Depth;
        _overlayTilt.AngleY = TiltX * TiltDegrees;
        _overlayTilt.AngleX = -TiltY * TiltDegrees;
        closed.RenderTransform = _overlayTilt;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        // Flat while it is dragged on or opening, so what you grab stays under the pointer.
        bool lean = IsSplit && !IsOpen && !_moving && Motion.GetIsOn(this) && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && Bounds is { Width: > 0, Height: > 0 };
        TiltX = lean ? Math.Clamp(p.X / Bounds.Width * 2 - 1, -1, 1) : 0;
        TiltY = lean ? Math.Clamp(p.Y / Bounds.Height * 2 - 1, -1, 1) : 0;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        TiltX = TiltY = 0;
    }
}
