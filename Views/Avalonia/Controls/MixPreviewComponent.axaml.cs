using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.ReactiveUI;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls
{
    public partial class MixPreviewComponent : UserControl
    {
        public MixPreviewComponent()
        {
            InitializeComponent();

            // Arrow keys fine-tune the selected cue in Edit cues mode (← → beat, Shift bar, Ctrl 10 ms),
            // re-auditioning from the cue on every press. Clicking anywhere in the editor gives it
            // keyboard focus so the keys land here; tunnelling so buttons don't swallow the arrows
            // for focus navigation first.
            Focusable = true;
            AddHandler(PointerPressedEvent, OnPointerPressedTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        }

        private void InitializeComponent()
        {
            AvaloniaXamlLoader.Load(this);
        }

        private void OnPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
        {
            if (IsInside<TextBox>(e.Source) || IsInside<ComboBox>(e.Source) || IsInside<NumericUpDown>(e.Source)
                || IsInside<Button>(e.Source) || IsInside<Slider>(e.Source))
                return;
            if (DataContext is MixTransitionViewModel) Focus();
        }

        private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
        {
            if (IsInside<TextBox>(e.Source) || IsInside<ComboBox>(e.Source) || IsInside<NumericUpDown>(e.Source)) return;

            if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && DataContext is MixTransitionViewModel spaceMix)
            {
                var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
                var btn = (focused as Button) ?? (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
                if (btn != null && btn.Classes.Contains(":focus-visible")) return;

                if (!spaceMix.StopCuePrelisten())
                    spaceMix.TogglePreviewCommand.Execute().Subscribe(_ => { }, _ => { });
                e.Handled = true;
                return;
            }

            // D = drop where you're listening (numbered by position), 1 / 2 = Drop 1 / Drop 2.
            if (e.Key is (Key.D or Key.D1 or Key.D2 or Key.NumPad1 or Key.NumPad2) && e.KeyModifiers == KeyModifiers.None)
            {
                if (DataContext is not MixTransitionViewModel { IsCueEditMode: true } mix) return;
                string key = e.Key switch { Key.D1 or Key.NumPad1 => "1", Key.D2 or Key.NumPad2 => "2", _ => "d" };
                mix.DropKeyCommand.Execute(key).Subscribe();
                e.Handled = true;
                return;
            }
            if (e.Key is not (Key.Left or Key.Right)) return;
            if (DataContext is not MixTransitionViewModel { IsCueEditMode: true } vm || vm.ActiveEditor?.Session.SelectedCue == null) return;

            string sign = e.Key == Key.Left ? "-" : "+";
            string unit = e.KeyModifiers.HasFlag(KeyModifiers.Control) ? "fine"
                        : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? "bar"
                        : "beat";
            vm.NudgeActiveCueCommand.Execute(sign + unit).Subscribe();
            e.Handled = true;
        }

        private static bool IsInside<T>(object? source) where T : Control
        {
            for (var v = source as Visual; v != null; v = v.GetVisualParent())
                if (v is T) return true;
            return false;
        }
    }
}
