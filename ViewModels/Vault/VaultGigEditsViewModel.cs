using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Services.Vault;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Vault;

/// <summary>One incoming edit in the review list, with its tick.</summary>
public sealed class GigEditRowViewModel : ReactiveObject
{
    private bool _isChecked;

    public GigEditRowViewModel(GigEditReviewItem item, Action changed)
    {
        Item = item;
        _isChecked = item.TickedByDefault;
        _changed = changed;
    }

    private readonly Action _changed;

    public GigEditReviewItem Item { get; }
    public string Label => Item.Edit.Label;
    public string KindText => Item.KindText;
    public string ChangeText => Item.ChangeText;
    public bool CanApply => Item.CanApply;
    public bool IsConflict => Item.Status == GigEditStatus.Conflict;
    public bool IsInfoOnly => !Item.CanApply;

    /// <summary>For a conflict: what this computer has now.</summary>
    public string HereText => $"Here: {Item.HereText}";

    public string StatusText => Item.Status switch
    {
        GigEditStatus.Clean => "Not changed here",
        GigEditStatus.Conflict => "Changed here too",
        GigEditStatus.AlreadyHere => "Already here",
        GigEditStatus.NotHere => Item.Edit.Kind == GigEditKind.Grid ? "Not analysed here" : "Track not in this library",
        _ => string.Empty,
    };

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (!CanApply) return;
            this.RaiseAndSetIfChanged(ref _isChecked, value);
            _changed();
        }
    }
}

/// <summary>
/// The Backup page's "Edits between computers" card (#632 phase 2): on a computer restored from the
/// Vault, send what was edited here; on the main computer, review edits other computers sent and
/// apply the ones the user keeps.
/// </summary>
public sealed class VaultGigEditsViewModel : ReactiveObject
{
    private readonly VaultGigEditService _service;
    private readonly ILogger _logger;
    private readonly Func<string?> _vaultRoot;
    private readonly AsyncRelayCommand _sendCommand;
    private readonly AsyncRelayCommand _reviewCommand;
    private readonly AsyncRelayCommand _applyCommand;
    private readonly RelayCommand _closeReviewCommand;
    private GigEditBaseInfo? _base;
    private int _pendingHere;
    private int _incomingFiles;
    private GigEditReview? _review;
    private bool _isBusy;
    private string? _resultText;
    private bool _resultIsWarning;
    private string? _errorText;

    public VaultGigEditsViewModel(VaultGigEditService service, ILogger logger, Func<string?> vaultRoot)
    {
        _service = service;
        _logger = logger;
        _vaultRoot = vaultRoot;
        _sendCommand = new AsyncRelayCommand(SendAsync, () => !IsBusy && HasBase && _pendingHere > 0 && VaultConnected);
        _reviewCommand = new AsyncRelayCommand(ReviewAsync, () => !IsBusy && _incomingFiles > 0 && VaultConnected);
        _applyCommand = new AsyncRelayCommand(ApplyAsync, () => !IsBusy && _review != null);
        _closeReviewCommand = new RelayCommand(CloseReview, () => !IsBusy && _review != null);
    }

    public AsyncRelayCommand SendCommand => _sendCommand;
    public AsyncRelayCommand ReviewCommand => _reviewCommand;
    public AsyncRelayCommand ApplyCommand => _applyCommand;
    public RelayCommand CloseReviewCommand => _closeReviewCommand;

    public ObservableCollection<GigEditRowViewModel> Rows { get; } = new();

    private bool VaultConnected => _vaultRoot() is { } root && Directory.Exists(root);

    /// <summary>The card shows on a computer that can send edits or has edits to review.</summary>
    public bool IsVisible => HasBase || _incomingFiles > 0 || IsReviewing;

    public bool HasBase => _base != null;
    public bool HasIncoming => _incomingFiles > 0 && !IsReviewing;
    public bool IsReviewing => _review != null;
    public bool IsBusy { get => _isBusy; private set { this.RaiseAndSetIfChanged(ref _isBusy, value); RaiseAll(); } }

    public string PendingText => _base is null ? string.Empty
        : (_pendingHere == 0 ? "No edits made here since " : $"{Edits(_pendingHere)} made here since ")
          + (_base.LastSentUtc is { } sent ? $"you last sent them ({sent.ToLocalTime():g})." : $"this library was restored from the Vault ({_base.RestoredUtc.ToLocalTime():g}).");

    public string IncomingText => _incomingFiles == 1
        ? "Another computer sent edits to the Vault. Review them before they change this library."
        : $"Other computers sent edits to the Vault {CountFormat.N(_incomingFiles)} times. Review them before they change this library.";

    public string ReviewSummaryText => _review is null ? string.Empty
        : $"From {string.Join(", ", _review.Devices)}: {_review.Clean} not changed here"
          + (_review.Conflicts > 0 ? $", {_review.Conflicts} changed here too (unticked: tick the ones to take)" : string.Empty)
          + (_review.AlreadyHere > 0 ? $", {_review.AlreadyHere} already here" : string.Empty)
          + (_review.NotHere > 0 ? $", {_review.NotHere} for tracks this library doesn't have" : string.Empty)
          + (_review.SkippedFiles > 0 ? $". {_review.SkippedFiles} file(s) couldn't be read (see the log)" : string.Empty)
          + ".";

    public int CheckedCount => Rows.Count(r => r.CanApply && r.IsChecked);
    /// <summary>With nothing ticked, applying just marks the edits handled so they aren't offered again.</summary>
    public string ApplyText => CheckedCount switch { 0 => "Mark as handled", 1 => "Apply 1 edit", var n => $"Apply {CountFormat.N(n)} edits" };
    public bool HasNothingToApply => _review != null && !Rows.Any(r => r.CanApply);

    public string? ResultText { get => _resultText; private set { this.RaiseAndSetIfChanged(ref _resultText, value); RaiseAll(); } }
    public bool HasHealthyResult => !string.IsNullOrEmpty(_resultText) && !_resultIsWarning;
    public bool HasWarningResult => !string.IsNullOrEmpty(_resultText) && _resultIsWarning;
    public string? ErrorText { get => _errorText; private set { this.RaiseAndSetIfChanged(ref _errorText, value); RaiseAll(); } }
    public bool HasError => !string.IsNullOrEmpty(_errorText);

    private static string Edits(int n) => n == 1 ? "1 edit" : $"{CountFormat.N(n)} edits";

    /// <summary>Re-reads this computer's base, its unsent edits and the Vault's incoming files.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            _base = _service.LoadBaseInfo();
            _pendingHere = _base is null ? 0 : (await _service.PendingHereAsync()).Count;
            _incomingFiles = _vaultRoot() is { } root && Directory.Exists(root) ? _service.IncomingFiles(root).Count : 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Vault: reading gig edits failed");
            ErrorText = "Couldn't read the edits between computers: " + ex.Message;
        }
        RaiseAll();
    }

    /// <summary>Edits made here that a library restore would discard (0 without a base).</summary>
    public async Task<int> UnsentEditsAsync()
    {
        try
        {
            return _service.LoadBaseInfo() is null ? 0 : (await _service.PendingHereAsync()).Count;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Vault: counting unsent gig edits failed");
            return 0;
        }
    }

    private async Task SendAsync()
    {
        if (_vaultRoot() is not { } root) return;
        ErrorText = null;
        ResultText = null;
        IsBusy = true;
        try
        {
            var result = await _service.SendAsync(root);
            _resultIsWarning = false;
            ResultText = result.Edits == 0
                ? "Nothing new to send."
                : $"Sent {Edits(result.Edits)} to the Vault. The main computer reviews them when it opens this Vault.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Vault: sending gig edits to {Vault} failed", root);
            ErrorText = "Sending the edits failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private async Task ReviewAsync()
    {
        if (_vaultRoot() is not { } root) return;
        ErrorText = null;
        ResultText = null;
        IsBusy = true;
        try
        {
            var review = await _service.ReviewAsync(root);
            Rows.Clear();
            foreach (var item in review.Items)
                Rows.Add(new GigEditRowViewModel(item, RaiseChecks));
            _review = review;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Vault: reviewing gig edits in {Vault} failed", root);
            ErrorText = "Reading the edits failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyAsync()
    {
        if (_review is null) return;
        ErrorText = null;
        IsBusy = true;
        try
        {
            var chosen = Rows.Where(r => r.CanApply && r.IsChecked).Select(r => r.Item).ToList();
            var result = await _service.ApplyAsync(_review, chosen);
            _resultIsWarning = result.Failed > 0 || !result.FilesArchived;
            ResultText = result.Summary;
            CloseReview();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Vault: applying gig edits failed");
            ErrorText = "Applying the edits failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private void CloseReview()
    {
        _review = null;
        Rows.Clear();
        RaiseAll();
    }

    private void RaiseChecks()
    {
        this.RaisePropertyChanged(nameof(CheckedCount));
        this.RaisePropertyChanged(nameof(ApplyText));
        _applyCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
                 {
                     nameof(IsVisible), nameof(HasBase), nameof(HasIncoming), nameof(IsReviewing), nameof(PendingText), nameof(IncomingText),
                     nameof(ReviewSummaryText), nameof(CheckedCount), nameof(ApplyText), nameof(HasNothingToApply),
                     nameof(HasHealthyResult), nameof(HasWarningResult), nameof(HasError),
                 })
            this.RaisePropertyChanged(name);
        _sendCommand.RaiseCanExecuteChanged();
        _reviewCommand.RaiseCanExecuteChanged();
        _applyCommand.RaiseCanExecuteChanged();
        _closeReviewCommand.RaiseCanExecuteChanged();
    }
}
