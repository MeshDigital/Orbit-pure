namespace SLSKDONET.Models;

/// <summary>
/// Structured failure reasons for download diagnostics.
/// Replaces generic string messages with actionable categories.
/// </summary>
public enum DownloadFailureReason
{
    None,
    NoSearchResults,
    AllResultsRejectedQuality,
    AllResultsRejectedFormat,
    AllResultsBlacklisted,
    TransferFailed,
    TransferCancelled,
    FileVerificationFailed,
    SonicIntegrityFailed,
    AtomicRenameFailed,
    MaxRetriesExceeded,
    NetworkError,
    Timeout,
    DiskFull,
    PermissionDenied,
    RemoteQueueDenied,
    RemoteAccessDenied,
    PeerRejected,
    UserCancelled,
    Interrupted,        // App closed mid-download
    DiscoveryTimeout,   // 90s search timeout
    OnlyBusyPeers,      // the file is there, but no peer has a free slot and their queues are over the limit
    OnlyLockedFiles,    // the file is there, but its owners only share it with their own list
    SeemsBlocked        // searches for this artist get no reply at all while others do (BlockedNameMonitor)
}

/// <summary>
/// Extension methods for mapping failure reasons to user-facing messages and suggestions.
/// </summary>
public static class DownloadFailureReasonExtensions
{
    public static string ToDisplayMessage(this DownloadFailureReason reason)
    {
        return reason switch
        {
            DownloadFailureReason.NoSearchResults => "No search results found",
            DownloadFailureReason.AllResultsRejectedQuality => "All results rejected: Quality too low",
            DownloadFailureReason.AllResultsRejectedFormat => "All results rejected: Wrong format",
            DownloadFailureReason.AllResultsBlacklisted => "All results rejected: Blacklisted users",
            DownloadFailureReason.TransferFailed => "Network transfer failed",
            DownloadFailureReason.TransferCancelled => "Transfer cancelled by peer",
            DownloadFailureReason.FileVerificationFailed => "File verification failed: Invalid or corrupted",
            DownloadFailureReason.SonicIntegrityFailed => "Rejected: Suspected upscale/fake detected",
            DownloadFailureReason.AtomicRenameFailed => "System error: File rename failed",
            DownloadFailureReason.MaxRetriesExceeded => "Max retry attempts exceeded",
            DownloadFailureReason.NetworkError => "Network error: Connection timeout",
            DownloadFailureReason.Timeout => "Operation timed out (stalled)",
            DownloadFailureReason.DiskFull => "System error: No space left on device",
            DownloadFailureReason.PermissionDenied => "System error: Permission denied",
            DownloadFailureReason.RemoteQueueDenied => "Peer queue rejected transfer",
            DownloadFailureReason.RemoteAccessDenied => "Peer denied transfer access",
            DownloadFailureReason.PeerRejected => "Peer rejected transfer",
            DownloadFailureReason.UserCancelled => "Cancelled by user",
            DownloadFailureReason.Interrupted => "App closed during download (Incomplete)",
            DownloadFailureReason.DiscoveryTimeout => "Search timed out after 90s",
            DownloadFailureReason.OnlyBusyPeers => "Only at peers with no free slot and a long queue",
            DownloadFailureReason.OnlyLockedFiles => "Only as locked files",
            DownloadFailureReason.SeemsBlocked => "Soulseek seems to block searches for this name",
            _ => "Unknown failure"
        };
    }

    public static string ToActionableSuggestion(this DownloadFailureReason reason)
    {
        return reason switch
        {
            DownloadFailureReason.NoSearchResults => 
                "Check your Soulseek connection or try broader search terms",
            DownloadFailureReason.AllResultsRejectedQuality => 
                "Try lowering your Bitrate threshold in Settings",
            DownloadFailureReason.AllResultsRejectedFormat => 
                "Adjust allowed formats in Settings or enable format conversion",
            DownloadFailureReason.AllResultsBlacklisted => 
                "Review your user blacklist in Settings",
            DownloadFailureReason.OnlyBusyPeers =>
                "Try again later, when one of them has a free slot",
            DownloadFailureReason.SeemsBlocked =>
                "Searches for other titles by this artist got no reply at all. You can still search by hand",
            DownloadFailureReason.OnlyLockedFiles =>
                "Their owners share these files only with people they choose",
            DownloadFailureReason.NetworkError => 
                "Ensure your firewall allows Soulseek connections",
            DownloadFailureReason.RemoteQueueDenied =>
                "Peer is overloaded. ORBIT will retry another lane later",
            DownloadFailureReason.RemoteAccessDenied =>
                "Peer denied access. Try another uploader",
            DownloadFailureReason.DiskFull => 
                "Free up disk space in your download directory",
            DownloadFailureReason.AtomicRenameFailed => 
                "Check antivirus interference or file permissions",
            DownloadFailureReason.SonicIntegrityFailed =>
                "Source file quality is suspicious. Try a different uploader",
            _ => ""
        };
    }

    /// <summary>
    /// Determines if this failure reason benefits from automatic retry.
    /// Quality/format rejections should NOT retry automatically.
    /// </summary>
    public static bool ShouldAutoRetry(this DownloadFailureReason reason)
    {
        return reason switch
        {
            DownloadFailureReason.AllResultsRejectedQuality => false,
            DownloadFailureReason.AllResultsRejectedFormat => false,
            DownloadFailureReason.AllResultsBlacklisted => false,
            DownloadFailureReason.UserCancelled => false,
            DownloadFailureReason.DiskFull => false,
            DownloadFailureReason.PermissionDenied => false,
            DownloadFailureReason.Interrupted => true,       // Should retry on next boot
            DownloadFailureReason.DiscoveryTimeout => true,  // Should retry with different timing
            _ => true
        };
    }
}
