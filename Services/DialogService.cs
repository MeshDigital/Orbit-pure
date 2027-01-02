using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using SLSKDONET.Views.Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.ViewModels.Library;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Downloads;

namespace SLSKDONET.Services;

public class DialogService : IDialogService
{
    private readonly IServiceProvider? _services;

    /// <param name="services">Feedback dependencies are resolved lazily so DialogService stays cheap to construct.</param>
    public DialogService(IServiceProvider? services = null)
    {
        _services = services;
    }

    private Window? GetOwnerWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }
        return null;
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmLabel = "Yes", string cancelLabel = "No")
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new ConfirmationDialog(title, message, confirmLabel, cancelLabel);
            var owner = GetOwnerWindow();

            if (owner != null)
            {
                await dialog.ShowDialog(owner);
            }
            else
            {
                // Fallback: If no owner (should unlikely happen in this flow), try to show standalone
               dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
               dialog.Show();
               // We can't await completion easily with Show(). 
               // Assuming MainWindow always exists for user interactions.
            }

            return dialog.IsConfirmed;
        });
    }

    public async Task<bool> ConfirmListAsync(string title, string message, IReadOnlyList<string> items, string confirmLabel = "Yes", string cancelLabel = "No")
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new ConfirmationListDialog(title, message, items, confirmLabel, cancelLabel);
            var owner = GetOwnerWindow();

            if (owner != null)
            {
                await dialog.ShowDialog(owner);
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.Show();
            }

            return dialog.IsConfirmed;
        });
    }

    public async Task<RemoveTrackChoice> ShowRemoveTrackChoiceAsync(string trackLabel, bool canRemoveFromPlaylist, string? playlistName)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new RemoveTrackDialog(trackLabel, canRemoveFromPlaylist, playlistName);
            var owner = GetOwnerWindow();

            if (owner != null)
            {
                await dialog.ShowDialog(owner);
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.Show();
            }

            return dialog.Result;
        });
    }

    public async Task ShowAlertAsync(string title, string message)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
             var dialog = new ConfirmationDialog(title, message, "OK", "");
             // Hide No button for alert
             var noBtn = dialog.FindControl<Button>("NoButton");
             if (noBtn != null) noBtn.IsVisible = false;

             var owner = GetOwnerWindow();
             if (owner != null)
             {
                 await dialog.ShowDialog(owner);
             }
        });
    }

    public async Task<string?> SaveFileAsync(string title, string defaultFileName, string extension = "xml")
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var owner = GetOwnerWindow();
            if (owner?.StorageProvider == null) return null;
            
            var file = await owner.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = defaultFileName,
                DefaultExtension = extension,
                FileTypeChoices = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType($"{extension.ToUpper()} File")
                    {
                        Patterns = new[] { $"*.{extension}" }
                    }
                }
            });

            return file?.Path.LocalPath;
        });
    }


    public async Task<Data.Entities.SmartCrateDefinitionEntity?> ShowSmartCrateEditorAsync(ViewModels.Library.SmartCrateEditorViewModel vm)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new Views.Avalonia.Dialogs.SmartCrateEditorDialog
            {
                DataContext = vm
            };
            
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                var result = await dialog.ShowDialog<Data.Entities.SmartCrateDefinitionEntity?>(owner);
                return result;
            }
            
            return null;
        });
    }

    public async Task<(string Name, SLSKDONET.Models.SmartPlaylistCriteria Criteria)?> ShowCreateSmartPlaylistAsync(string? name = null, SLSKDONET.Models.SmartPlaylistCriteria? criteria = null)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var vm = criteria == null ? new ViewModels.Library.CreateSmartPlaylistViewModel() : new ViewModels.Library.CreateSmartPlaylistViewModel(name ?? string.Empty, criteria);
            var dialog = new Views.Avalonia.Dialogs.CreateSmartPlaylistDialog
            {
                DataContext = vm
            };

            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<(string, SLSKDONET.Models.SmartPlaylistCriteria)?>(owner);
            }

            return null;
        });
    }

    public async Task<string?> ShowPromptAsync(string title, string message, string initialValue = "")
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new PromptDialog(title, message, initialValue);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<string?>(owner);
            }
            return null;
        });
    }

    public async Task<PlaylistJob?> ShowProjectPickerAsync(IEnumerable<PlaylistJob> projects, string heading, string message, string actionLabel)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new ProjectPickerDialog(projects, heading, message, actionLabel);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<PlaylistJob?>(owner);
            }
            return null;
        });
    }

    public async Task<PlaylistPickerResult?> ShowPlaylistPickerDialogAsync(IEnumerable<PlaylistJob> playlists)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var vm = new PlaylistPickerViewModel(playlists);
            var dialog = new Views.Avalonia.Dialogs.PlaylistPickerDialog(vm);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<PlaylistPickerResult?>(owner);
            }
            return null;
        });
    }

    public async Task<CombinePlaylistsResult?> ShowCombinePlaylistsDialogAsync(
        IEnumerable<PlaylistJob> playlists,
        IReadOnlyList<PlaylistJob>? preSelected = null)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var vm = new CombinePlaylistsViewModel(playlists, preSelected);
            var dialog = new Views.Avalonia.Dialogs.CombinePlaylistsDialog(vm);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<CombinePlaylistsResult?>(owner);
            }
            return null;
        });
    }

    public async Task<BatchTagEditResult?> ShowBatchTagEditDialogAsync(string? initialFileName = null, BatchTagEditSeed? seed = null)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var vm = new BatchTagEditViewModel(initialFileName, seed);
            var dialog = new Views.Avalonia.Dialogs.BatchTagEditDialog(vm);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<BatchTagEditResult?>(owner);
            }
            return null;
        });
    }

    public async Task<BulkRenameResult?> ShowBulkRenameDialogAsync(
        int trackCount, System.Collections.Generic.IReadOnlyList<BulkRenamePreviewTrack> previewTracks)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var vm = new BulkRenameViewModel(trackCount, previewTracks);
            var dialog = new Views.Avalonia.Dialogs.BulkRenameDialog(vm);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<BulkRenameResult?>(owner);
            }
            return null;
        });
    }

    public async Task<BulkMoveOrCopyResult?> ShowBulkMoveOrCopyDialogAsync(int trackCount)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var vm = new BulkMoveOrCopyViewModel(trackCount);
            var dialog = new Views.Avalonia.Dialogs.BulkMoveOrCopyDialog(vm);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<BulkMoveOrCopyResult?>(owner);
            }
            return null;
        });
    }

    public async Task<Views.Avalonia.Dialogs.ExportPlaylistChoice?> ShowExportPlaylistChoiceAsync(string playlistTitle)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new Views.Avalonia.Dialogs.ExportPlaylistChoiceDialog(playlistTitle);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<Views.Avalonia.Dialogs.ExportPlaylistChoice?>(owner);
            }
            return null;
        });
    }

    public async Task<Views.Avalonia.Dialogs.ExportPlaylistOptionsResult?> ShowExportPlaylistOptionsAsync(
        string playlistTitle,
        System.Collections.Generic.IReadOnlyList<SLSKDONET.Models.PlaylistTrack> tracks)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new Views.Avalonia.Dialogs.ExportPlaylistChoiceDialog(playlistTitle, tracks);
            var owner = GetOwnerWindow();
            if (owner != null)
            {
                return await dialog.ShowDialog<Views.Avalonia.Dialogs.ExportPlaylistOptionsResult?>(owner);
            }
            return null;
        });
    }

    public async Task<string?> OpenFolderDialogAsync(string title)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var owner = GetOwnerWindow();
            if (owner?.StorageProvider == null) return null;

            var folder = await owner.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false
            });

            return folder?.FirstOrDefault()?.Path.LocalPath;
        });
    }

    public async Task ShowSuggestedFlowImpactAsync(SuggestedFlowImpactViewModel vm)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new Views.Avalonia.Dialogs.SuggestedFlowImpactDialog
            {
                DataContext = vm
            };

            var owner = GetOwnerWindow();
            if (owner != null)
            {
                await dialog.ShowDialog(owner);
            }
        });
    }

    public async Task ShowRekordboxSendAsync(RekordboxSendViewModel vm)
    {
        using (vm)
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (GetOwnerWindow() is not { } owner) return;
                await new Views.Avalonia.Dialogs.RekordboxSendDialog { DataContext = vm }.ShowDialog(owner);
            });
        }
    }

    public async Task ShowSpectralForensicsAsync(UnifiedTrackViewModel vm)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var dialog = new Views.Avalonia.Dialogs.SpectralForensicsDialog
            {
                DataContext = vm
            };

            var owner = GetOwnerWindow();
            if (owner != null)
                await dialog.ShowDialog(owner);
        });
    }

    public async Task ShowFeedbackDialogAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var reports = _services?.GetService(typeof(Diagnostics.FeedbackReportService)) as Diagnostics.FeedbackReportService;
            var logger = _services?.GetService(typeof(ILogger<ViewModels.Diagnostics.FeedbackDialogViewModel>)) as ILogger
                ?? NullLogger.Instance;
            var owner = GetOwnerWindow();
            if (reports == null || owner == null)
            {
                Serilog.Log.Error("Send feedback unavailable: report service {Service}, main window {Window}",
                    reports == null ? "missing" : "ok", owner == null ? "missing" : "ok");
                return;
            }

            if (!owner.IsVisible) owner.Show(); // from the error list while ORBIT is in the tray

            // Before the dialog opens, so the picture shows the problem rather than the dialog.
            var screenshot = CaptureWindowPng(owner);
            using var vm = new ViewModels.Diagnostics.FeedbackDialogViewModel(reports, logger, screenshot);
            await new Views.Avalonia.Dialogs.FeedbackDialog(vm).ShowDialog(owner);
        });
    }

    private static byte[]? CaptureWindowPng(Window window)
    {
        try
        {
            var scaling = window.RenderScaling;
            var size = new PixelSize(
                Math.Max(1, (int)(window.Bounds.Width * scaling)),
                Math.Max(1, (int)(window.Bounds.Height * scaling)));
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(window);
            using var stream = new System.IO.MemoryStream();
            bitmap.Save(stream);
            return stream.ToArray();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Send feedback: couldn't screenshot the main window; continuing without one");
            return null;
        }
    }
}
