using Avalonia.Controls;
using Avalonia.Input;
using System;
using System.Linq;

namespace SLSKDONET.Views.Avalonia;

/// <summary>
/// Phase 6D: Import page for Spotify, CSV, and USB imports.
/// </summary>
public partial class ImportPage : UserControl
{
    public ImportPage()
    {
        InitializeComponent();
        
        var dropZone = this.FindControl<Border>("CsvDropZone");
        if (dropZone != null)
        {
            dropZone.AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
            dropZone.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
            dropZone.AddHandler(DragDrop.DropEvent, OnDrop);
        }
    }

    /// <summary>Below this width the two source columns go under each other.</summary>
    private const double NarrowSourcesWidth = 900;

    private void OnSourcesSizeChanged(object? sender, SizeChangedEventArgs e)
        => (sender as Control)?.Classes.Set("narrow", e.NewSize.Width < NarrowSourcesWidth);

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Refresh "Recent imports" every time the page is shown (a commit may have just added one).
        if (DataContext is ViewModels.SpotifyImportViewModel vm)
            vm.LoadRecentImportsCommand.Execute(null);
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File) && DataContext is ViewModels.SpotifyImportViewModel vm)
        {
            vm.IsCsvDragging = true;
            if (sender is Border b) b.Tag = "Dragging";
        }
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is ViewModels.SpotifyImportViewModel vm)
        {
            vm.IsCsvDragging = false;
            if (sender is Border b) b.Tag = null;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is ViewModels.SpotifyImportViewModel vm)
        {
            vm.IsCsvDragging = false;
            if (sender is Border b) b.Tag = null;
            
            var files = e.DataTransfer.TryGetFiles();
            if (files != null && files.Any())
            {
                var file = files.First();
                var path = file.Path.LocalPath;
                if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    await vm.ProcessCsvFileAsync(path);
                }
            }
        }
    }

    public ImportPage(ViewModels.SpotifyImportViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
