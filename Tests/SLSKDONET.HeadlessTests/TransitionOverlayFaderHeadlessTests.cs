using System;
using System.Linq;
using System.Threading;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SLSKDONET.Models.Timeline;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// The transition overlay's fader-shape drag handles: each one is separately grabbable (they share
/// a bar line on a double drop), a drag reports its point with the bar-snapped share of the window,
/// and it never starts the mix-in shift drag.
/// </summary>
[Collection("HeadlessMainWindow")]
public sealed class TransitionOverlayFaderHeadlessTests
{
    private sealed class RecordingCommand : ICommand
    {
        public object? Last { get; set; }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => Last = parameter;
    }

    [Fact]
    public void EachFaderGrip_IsGrabbable_SnapsToABarLine_AndDoesNotShiftB()
    {
        HeadlessUiHost.Run(s =>
        {
            var shape = DjFaderShape.DropHandover; // B full and bass swap both at .75, A fade at 1
            var model = TransitionOverlayModel.Build(128, 128, 100, 10, 30, 8, 300, 300, 0,
                new float[] { 1f, 0f }, new float[] { 0f, 1f },
                new[] { new OverlayMarker(30 * 0.75, "Bass swap") }, faderShape: shape);
            var fader = new RecordingCommand();
            var shift = new RecordingCommand();
            var control = new TransitionOverlayControl
            {
                Model = model,
                SetFaderPointCommand = fader,
                ShiftIncomingCommand = shift,
                Width = 600,
                Height = 96,
            };
            var window = new Window { Width = 640, Height = 200, Content = control };
            window.Show();
            try
            {
                s.PumpUi(5);
                Render(s, window, 3);
                var size = control.Bounds.Size;
                Assert.True(size.Width > 100 && size.Height > 50, $"Unexpected overlay size {size}.");

                // Each handle is dragged to the middle of the window: bar 9 of 16 = share 0.5.
                foreach (var point in new[]
                         {
                             OverlayFaderPoint.BassSwap,
                             OverlayFaderPoint.IncomingFullLevel,
                             OverlayFaderPoint.OutgoingFadeStart,
                         })
                {
                    var fromLocal = TransitionOverlayControl.FaderHandleCenter(model, point, size.Width, size.Height)!.Value;
                    var toLocal = new Point(
                        TransitionOverlayControl.TimeToX(model.WindowSeconds * 0.5, model, size.Width), fromLocal.Y);
                    var from = control.TranslatePoint(fromLocal, window)!.Value;
                    var to = control.TranslatePoint(toLocal, window)!.Value;

                    // Hit testing answers from the last frame the render thread finished, which can lag behind a busy start.
                    var hit = window.InputHitTest(from) as Visual;
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    while (hit == null && waited.ElapsedMilliseconds < 5000)
                    {
                        Render(s, window, 1);
                        hit = window.InputHitTest(from) as Visual;
                    }
                    Assert.True(hit != null && (ReferenceEquals(hit, control) || hit.GetVisualAncestors().Any(a => ReferenceEquals(a, control))),
                        $"The {point} handle at {fromLocal} (window {from}) is not hit-testable; hit {hit?.GetType().Name ?? "<null>"}.");

                    fader.Last = null;
                    shift.Last = null;
                    window.MouseMove(from, RawInputModifiers.None);
                    window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
                    s.PumpUi(2);
                    window.MouseMove(new Point((from.X + to.X) / 2, to.Y), RawInputModifiers.None);
                    s.PumpUi(2);
                    window.MouseMove(to, RawInputModifiers.None);
                    s.PumpUi(2);
                    window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
                    s.PumpUi(5);

                    var drag = Assert.IsType<OverlayFaderDrag>(fader.Last);
                    Assert.Equal(point, drag.Point);
                    Assert.Equal(0.5, drag.Share, 6);
                    Assert.Null(shift.Last);
                }
            }
            finally
            {
                window.Close();
                s.PumpUi(3);
            }
        });
    }

    /// <summary>Commits render frames for this test window (hit testing reads the rendered scene).</summary>
    private static void Render(HeadlessSession session, Window window, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            window.UpdateLayout();
            session.PumpUi(2);
            bool frameDone = false;
            window.RequestAnimationFrame(_ => frameDone = true);
            var deadline = DateTime.UtcNow.AddMilliseconds(300);
            while (!frameDone && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                if (!frameDone) Thread.Sleep(5);
            }
            Dispatcher.UIThread.RunJobs();
        }
    }
}
