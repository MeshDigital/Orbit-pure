using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls
{
    /// <summary>One transition laid out for designing; shared by Cue Forge's Mix view and Auto-Mix.</summary>
    public partial class TransitionDesigner : UserControl
    {
        public static readonly StyledProperty<double> OverlayHeightProperty =
            AvaloniaProperty.Register<TransitionDesigner, double>(nameof(OverlayHeight), 96);

        /// <summary>Height of the overlay of both tracks.</summary>
        public double OverlayHeight { get => GetValue(OverlayHeightProperty); set => SetValue(OverlayHeightProperty, value); }

        public static readonly StyledProperty<bool> ShowsWaveformsProperty =
            AvaloniaProperty.Register<TransitionDesigner, bool>(nameof(ShowsWaveforms), true);

        /// <summary>False where the host shows the waveforms itself (Cue Forge V2): then only the settings are here.</summary>
        public bool ShowsWaveforms { get => GetValue(ShowsWaveformsProperty); set => SetValue(ShowsWaveformsProperty, value); }

        public TransitionDesigner()
        {
            InitializeComponent();
            // In Edit cues mode the arrow keys nudge the selected cue (Shift = bar, Ctrl = 10 ms) and
            // D / 1 / 2 place a drop. Space toggles the transition preview. Clicking anywhere focuses it.
            Focusable = true;
            AddHandler(PointerPressedEvent, OnPointerPressedTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(KeyDownEvent, (_, e) => HandleKey(DataContext as MixTransitionViewModel, e), RoutingStrategies.Tunnel);
            Decks.SizeChanged += (_, e) => Decks.Classes.Set("short", e.NewSize.Height < ShortDecksHeight);
        }

        /// <summary>Below this the overlay and both tracks don't fit under each other at full height.</summary>
        private const double ShortDecksHeight = 400;

        private void OnPointerPressedTunnel(object? sender, PointerPressedEventArgs e)
        {
            if (IsInside<TextBox>(e.Source) || IsInside<ComboBox>(e.Source) || IsInside<NumericUpDown>(e.Source)) return;
            Focus();
        }

        /// <summary>The editor's shortcuts. A host with its own focus (the Auto-Mix panel, Cue Forge) calls
        /// this for keys that never reach the control.</summary>
        public static void HandleKey(MixTransitionViewModel? mix, KeyEventArgs e)
        {
            if (mix is null || e.Handled) return;
            if (IsInside<TextBox>(e.Source) || IsInside<ComboBox>(e.Source) || IsInside<NumericUpDown>(e.Source)) return;

            if (mix.IsInCueForge && HandleDeckKey(mix, e)) { e.Handled = true; return; }

            if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
            {
                if (IsKeyboardFocusedButton(e)) return;
                if (mix.IsInCueForge && (mix.OutgoingDeck.Stop() | mix.IncomingDeck.Stop())) { e.Handled = true; return; }
                // A clicked cue that is playing stops first; otherwise Space is the transition preview.
                if (!mix.StopCuePrelisten())
                    mix.TogglePreviewCommand.Execute().Subscribe(_ => { }, _ => { });
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control)
            {
                // Edit mode: undo the last cue edit on the active deck; otherwise the last mix-point change.
                if (mix.IsCueEditMode && mix.ActiveEditor?.Session.CanUndo == true)
                    mix.ActiveEditor.Session.UndoCommand.Execute().Subscribe();
                else if (mix.CanUndoMixPoint)
                    mix.UndoMixPointCommand.Execute().Subscribe();
                e.Handled = true;
                return;
            }

            if (!mix.IsCueEditMode) return;

            if (e.Key is (Key.I or Key.O) && e.KeyModifiers == KeyModifiers.Shift && mix.ActiveEditor is { } deck)
            {
                // Shift+I / Shift+O: Intro end / Outro where you're listening on the last-used deck.
                if (e.Key == Key.I) deck.Session.SetIntroEndAtPlayheadCommand.Execute().Subscribe();
                else deck.Session.SetOutroStartAtPlayheadCommand.Execute().Subscribe();
                e.Handled = true;
                return;
            }

            if (e.Key is (Key.D or Key.D1 or Key.D2 or Key.NumPad1 or Key.NumPad2) && e.KeyModifiers == KeyModifiers.None)
            {
                string key = e.Key switch { Key.D1 or Key.NumPad1 => "1", Key.D2 or Key.NumPad2 => "2", _ => "d" };
                mix.DropKeyCommand.Execute(key).Subscribe();
                e.Handled = true;
                return;
            }

            if (e.Key is not (Key.Left or Key.Right) || mix.ActiveEditor?.Session.SelectedCue == null) return;
            string sign = e.Key == Key.Left ? "-" : "+";
            string unit = e.KeyModifiers.HasFlag(KeyModifiers.Control) ? "fine"
                        : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? "bar"
                        : "beat";
            mix.NudgeActiveCueCommand.Execute(sign + unit).Subscribe();
            e.Handled = true;
        }

        /// <summary>The Cues view's shortcuts, on the track last touched. What only makes sense with the full
        /// tools (beat grid, metronome, tap tempo) stays there.</summary>
        private static bool HandleDeckKey(MixTransitionViewModel mix, KeyEventArgs e)
        {
            var deck = mix.ActiveDeck;
            var session = deck.Session;
            bool none = e.KeyModifiers == KeyModifiers.None, shift = e.KeyModifiers == KeyModifiers.Shift, ctrl = e.KeyModifiers == KeyModifiers.Control;
            int number = e.Key is >= Key.D1 and <= Key.D8 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad8 ? e.Key - Key.NumPad1 : -1;
            var selected = session.SelectedCue;
            switch (e.Key)
            {
                case Key.Z when ctrl: mix.UndoLastEdit(); break;
                case Key.Y when ctrl: session.RedoCommand.Execute().Subscribe(); break;
                case Key.S when ctrl: _ = SaveCuesAsync(mix); break;
                case var _ when number is 0 or 1 && shift: session.SetNumberedDropAtPlayheadCommand.Execute(number + 1).Subscribe(); break;
                case var _ when number >= 0 && none: deck.HoldPad(e.Key, session.HotCuePads[number]); break;
                case Key.Left or Key.Right when selected != null && (none || shift || ctrl):
                    session.NudgeCueCommand.Execute((e.Key == Key.Left ? "-" : "+") + (ctrl ? "fine" : shift ? "bar" : "beat")).Subscribe();
                    break;
                case Key.Left or Key.Up when none: deck.StepCue(-1); break;
                case Key.Right or Key.Down when none: deck.StepCue(1); break;
                case Key.I when shift: session.SetIntroEndAtPlayheadCommand.Execute().Subscribe(); break;
                case Key.O when shift: session.SetOutroStartAtPlayheadCommand.Execute().Subscribe(); break;
                case Key.C when none: deck.HoldCue(e.Key); break;
                case Key.P when none: deck.TogglePlayCommand.Execute().Subscribe(); break;
                case Key.V when none: deck.StepVocal(1); break;
                case Key.V when shift: deck.StepVocal(-1); break;
                case Key.A when none: session.AddCueAtPlayheadCommand.Execute().Subscribe(); break;
                case Key.D when none: session.SetDropAtPlayheadCommand.Execute().Subscribe(); break;
                case Key.I when none: session.SetLoopInCommand.Execute().Subscribe(); break;
                case Key.O when none: session.SetLoopOutCommand.Execute().Subscribe(); break;
                case Key.L when none: session.SetQuickLoopCommand.Execute(4).Subscribe(); break;
                case Key.OemComma when none: session.LoopHalfCommand.Execute().Subscribe(); break;
                case Key.OemPeriod when none: session.LoopDoubleCommand.Execute().Subscribe(); break;
                case Key.OemOpenBrackets when none: deck.BeatJump(-1); break;
                case Key.OemCloseBrackets when none: deck.BeatJump(1); break;
                case Key.Q when none:
                    session.SnapToGrid = !session.SnapToGrid;
                    mix.StatusMessage = session.SnapToGrid ? $"Snap on ({session.SnapResolution})" : "Snap off";
                    break;
                case Key.F when none:
                    deck.FollowPlayhead = !deck.FollowPlayhead;
                    mix.StatusMessage = deck.FollowPlayhead ? "The view follows the playhead" : "The view stays where it is";
                    break;
                case Key.OemPlus or Key.Add when none || shift: deck.Zoom(1.5); break;
                case Key.OemMinus or Key.Subtract when none: deck.Zoom(1 / 1.5); break;
                case Key.Delete or Key.Back when none && selected != null: session.DeleteSelectedCueCommand.Execute().Subscribe(); break;
                case Key.Enter when none && selected != null && !IsKeyboardFocusedButton(e):
                    // Four beats before it, as in the Cues view.
                    deck.PlayFrom(selected.Timestamp - (session.Bpm > 0 ? 240.0 / session.Bpm : 2.0));
                    break;
                case Key.F2 when none && selected != null: deck.Rename(selected); break;
                case Key.Escape when none && selected != null: session.SelectedCue = null; break;
                default: return false;
            }
            return true;
        }

        private static async System.Threading.Tasks.Task SaveCuesAsync(MixTransitionViewModel mix)
        {
            bool dirty = mix.OutgoingDeck.Session.IsDirty || mix.IncomingDeck.Session.IsDirty;
            await mix.FlushCueEditsAsync(); // reports a failed save on its own track
            if (!dirty) mix.StatusMessage = "No cue changes to save";
        }

        /// <summary>A pad or C was let go.</summary>
        public static bool HandleKeyUp(MixTransitionViewModel? mix, KeyEventArgs e) =>
            mix is { IsInCueForge: true } && (mix.OutgoingDeck.Release(e.Key) | mix.IncomingDeck.Release(e.Key));

        private static bool IsKeyboardFocusedButton(KeyEventArgs e)
        {
            var focused = TopLevel.GetTopLevel(e.Source as Visual)?.FocusManager?.GetFocusedElement() as Control;
            var btn = (focused as Button) ?? (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
            return btn != null && btn.Classes.Contains(":focus-visible");
        }

        private static bool IsInside<T>(object? source) where T : Control
        {
            for (var v = source as Visual; v != null; v = v.GetVisualParent())
                if (v is T) return true;
            return false;
        }
    }
}
