using System.Collections.Generic;

namespace SLSKDONET.ViewModels.Setup;

/// <summary>One highlight on the "What's new" page.</summary>
public sealed record WhatsNewItem(string Title, string Detail);

/// <summary>
/// Landing page for the upgrade re-onboarding: a short summary of what changed since the
/// first-run wizard. Informational only (like Welcome) — it writes nothing.
/// </summary>
public sealed class WhatsNewStepViewModel : SetupStepViewModel
{
    public override string Title => "What's new in ORBIT";
    public override string ShortTitle => "What's new";
    public override string Subtitle => "Here's what changed since you last set ORBIT up. Your settings are already in place; this page just points out what's new.";
    public override bool AppearsInSummary => false;

    public IReadOnlyList<WhatsNewItem> Items { get; } = new[]
    {
        new WhatsNewItem("Whole folders to Rekordbox", "Right-click a folder in the Library and choose Send to Rekordbox. All its playlists go over in one go, in the same order, after an overview of what will change. Smart playlists can be sent too, and they open in Cue Forge."),
        new WhatsNewItem("Dividers in the Library", "Right-click a playlist and choose Add divider below to put a line between sets or genres, with a name if you like. In Rekordbox a divider becomes an empty playlist with a line as its name."),
        new WhatsNewItem("Songs that could never download", "A ?, * or quotation mark in the artist or title made every attempt fail. That is fixed. Choose Retry all failed on the Downloads page to give those songs another go."),
        new WhatsNewItem("All your downloads in view", "The Downloads page shows every active track again, and says which ones are still waiting their turn to search."),
        new WhatsNewItem("When Soulseek limits you", "Soulseek doesn't say when it stops answering your searches. ORBIT now tests for it, warns you, slows down by itself and goes back to normal when it's over."),
        new WhatsNewItem("Your queue, as you left it", "After a restart the queue keeps each track's tempo, key and cues, so Sync works straight away. Tracks you queued from All tracks no longer disappear."),
        new WhatsNewItem("Calmer errors, better reports", "An error is now a small notice in plain words instead of a window that jumps in front. Send feedback includes the errors of the last 7 days and leaves out IP addresses and your Soulseek name."),
    };
}
