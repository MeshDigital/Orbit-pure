using System;
using System.Collections.Generic;
using System.IO;

namespace SLSKDONET.Services.Setup;

/// <summary>What ORBIT knows about this install at startup, gathered before the main window shows.</summary>
public sealed record FirstRunSignals(
    bool SetupCompleted,
    int SetupVersion,
    string? Username,
    bool HasStoredCredentials,
    string? DownloadDirectory,
    string? SharedFolderPath,
    int TrackCount,
    int LibraryFolderCount);

public enum FirstRunDecision
{
    /// <summary>[Setup] Completed is set at (or past) the current wizard version: nothing to do.</summary>
    AlreadyCompleted,

    /// <summary>A genuinely fresh install: show the full first-run wizard.</summary>
    ShowWizard,

    /// <summary>
    /// An install that completed an older wizard version, or was used before the wizard existed:
    /// show the "what's new" re-onboarding instead of the full first-run flow.
    /// </summary>
    UpgradeWizard,
}

public sealed record FirstRunResult(FirstRunDecision Decision, IReadOnlyList<string> Evidence)
{
    public bool ShouldShowWizard => Decision is FirstRunDecision.ShowWizard or FirstRunDecision.UpgradeWizard;
    public bool IsUpgrade => Decision == FirstRunDecision.UpgradeWizard;
}

/// <summary>
/// Decides whether the setup wizard appears. Pure: no I/O, so every rule is unit-tested.
/// A fresh install sees the full wizard. An install that already completed the wizard at the
/// current version sees nothing. Anything older — a completed wizard from a previous version,
/// or an install used before the wizard existed — is offered the "what's new" re-onboarding.
/// </summary>
public static class FirstRunDetector
{
    /// <summary>
    /// Bump when the wizard gains steps or content an existing user should be offered. On startup,
    /// any install whose saved <see cref="Configuration.AppConfig.SetupVersion"/> is below this is re-onboarded.
    /// </summary>
    // 10 = beat-grid editing epic (#219). 11 = Sets phase 3 (#198). 12 = Library maintenance
    // wizard (#210). 13 = Flow Builder deck controls + Cue Forge "Back to". 14 = acquisition hardening (#231), Sets phase 3 (#198) +
    // exact-duplicate review (#238). 15 = release 0.4.0: genre-accuracy epic (#245)
    // and the EffNet input fix (#270), What's New rewritten to cover the whole 0.4.0 release. Coordinated so each
    // unmerged branch takes the next free number above 10.
    // 16 = Focus & Optimisation (Epic #517): unified transition store, Prep for Mix on playlists,
    // visible Auto-Mix + Technique dropdown, regrouped sidebar, and Labs toggle (Sets/Workstation/Edit Lab).
    // 18 = Epic #543 Search & quality truth pass (placebo controls removed, shared version gate, Unicode-safe matching).
    // 19 = Epics #561 (Genre view), #550 (Library polish), and #551 (DJ ecosystem exports).
    // 20 = v0.5.2: Unified Auto-Mix bus (#600), Pro Cue Forge + CUE-DETR Check-these-first (#603) + 2nd-drop auto-detection,
    //      cleaner Rekordbox cue layout + playlist sync, and 30k-track performance budgets (#598).
    // 22 = v0.5.2 stable: adds Intake (check a drive before it joins the library) and Backup to a drive,
    //      Back/Forward page history, and the 48 kHz crackle + limiter fixes, so beta testers who saw 21 see it too.
    // 23 = Components (Settings + the wizard's new Downloads step, offered to upgraders too), downloadable stem
    //      separation models, shuffle Auto-Mix, Transitions fixes, Workstation retired, Backup/Intake additions.
    // 24 = Essentia removed (#700); optional GPU Stems (htdemucs_ext_stft) & LAION CLAP (genre/mood/similarity)
    //      published in Settings -> Advanced -> Components, so upgraders are prompted clearly to download recommended AI models.
    // 25 = v0.5.4: drops on the beat (#907), Auto-Mix Drop Handover default + double-drop opt-in (#906),
    //      Mix / Mix now (#902), Search ranks the original first (#881), downloads no longer dropped as stalled
    //      (#878), minor keys repaired (#872), Cue Forge and Analysis tabs (#899, #901).
    // 26 = v0.6.0: the UI uplift (8-entry menu, player deck, title-bar search, mini player, light theme),
    //      plus what master gained since: one-tempo mixes, waiting in peers' queues, upload limits, Library freezes fixed,
    //      the Soulseek connection check.
    // 27 = v0.7.0: Cue Forge V2, Send to Rekordbox, loops in a mix, the Sync button, a smoother order at Mix start.
    // 28 = v0.7.1: folders, dividers and smart playlists to Rekordbox, downloads that were hidden or could never
    //      start, the Soulseek limit warning, a calmer error list and a better feedback report.
    public const int CurrentSetupVersion = 28;

    /// <param name="fallbackDownloadDirectory">
    /// The folder ORBIT fills in when config.ini has none (<see cref="Configuration.AppConfig.FallbackDownloadDirectory"/>).
    /// It is not a sign the user chose anything.
    /// </param>
    public static FirstRunResult Evaluate(FirstRunSignals signals, string? fallbackDownloadDirectory)
    {
        ArgumentNullException.ThrowIfNull(signals);

        if (signals.SetupCompleted)
        {
            return signals.SetupVersion < CurrentSetupVersion
                ? new FirstRunResult(FirstRunDecision.UpgradeWizard,
                    new[] { $"[Setup] Completed at version {signals.SetupVersion}, current is {CurrentSetupVersion}" })
                : new FirstRunResult(FirstRunDecision.AlreadyCompleted, new[] { "[Setup] Completed is set" });
        }

        var evidence = new List<string>();
        if (!string.IsNullOrWhiteSpace(signals.Username)) evidence.Add("Soulseek username in config");
        if (signals.HasStoredCredentials) evidence.Add("stored Soulseek credentials");
        if (IsChosenFolder(signals.DownloadDirectory, fallbackDownloadDirectory)) evidence.Add("download folder set");
        if (!string.IsNullOrWhiteSpace(signals.SharedFolderPath)) evidence.Add("shared folder set");
        if (signals.TrackCount > 0) evidence.Add($"{signals.TrackCount} tracks in the library");
        if (signals.LibraryFolderCount > 0) evidence.Add($"{signals.LibraryFolderCount} library folders");

        return evidence.Count > 0
            ? new FirstRunResult(FirstRunDecision.UpgradeWizard, evidence)
            : new FirstRunResult(FirstRunDecision.ShowWizard, new[] { "no account, folders or tracks yet" });
    }

    private static bool IsChosenFolder(string? path, string? fallback)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (string.IsNullOrWhiteSpace(fallback)) return true;
        return !SamePath(path, fallback);
    }

    public static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim(); // not a valid path: compare it as typed
        }
    }
}
