using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia.Controls;

public partial class TrackCueEditorStrip : UserControl
{
    public TrackCueEditorStrip()
    {
        InitializeComponent();
        // Same rename contract as Cue Forge: Enter / focus out applies, Esc cancels.
        CueNameBox.KeyDown += OnCueNameKeyDown;
        CueNameBox.LostFocus += (_, _) => Session?.CommitCueName();
    }

    private CueEditorSession? Session => (DataContext as TrackCueEditorViewModel)?.Session;

    private CueEditorSession? _listening;

    private void Listen(CueEditorSession? session)
    {
        if (_listening != null) _listening.RenameRequested -= OnRenameRequested;
        _listening = session;
        if (_listening != null) _listening.RenameRequested += OnRenameRequested;
    }

    protected override void OnDataContextChanged(EventArgs e) { base.OnDataContextChanged(e); if (VisualRoot != null) Listen(Session); }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Listen(Session); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { Listen(null); base.OnDetachedFromVisualTree(e); }

    // Later: the strip may only now be opening for this.
    private void OnRenameRequested(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        CueNameBox.Focus();
        CueNameBox.SelectAll();
    }, DispatcherPriority.Background);

    /// <summary>Done naming: the editor's shortcuts work again.</summary>
    private void LeaveNameBox() => this.FindAncestorOfType<TransitionDesigner>()?.Focus();

    private void OnCueNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (Session is not { } session) return;
        if (e.Key == Key.Enter)
        {
            session.CommitCueName();
            LeaveNameBox();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            session.RevertCueName();
            LeaveNameBox();
            e.Handled = true;
        }
    }
}
