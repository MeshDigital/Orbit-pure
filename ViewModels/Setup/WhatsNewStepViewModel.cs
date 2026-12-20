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
        new WhatsNewItem("Drops on the beat", "ORBIT often put a drop a fraction of a beat early, and the countdown cues moved with it. The first drop now lands within half a beat of the drops you set by hand on half of the tracks, and drum & bass drops twice as often as before. Cues you already have don't change by themselves: use Generate in Cue Forge, or Regenerate cues in the Library."),
        new WhatsNewItem("Auto-Mix ends on the drop", "By default the next track builds in over 16 bars and the current one ends right on its first drop, instead of both playing on past it. Want the classic double drop? Settings → Playback → Allow double-drop overlap in Auto-Mix. Now Playing has a Mix button, and Mix now starts a transition right away."),
        new WhatsNewItem("Search puts the original first", "Remixes, VIPs, DJ-mix cuts and copies of a different length rank below the original recording unless you searched for them. Results read artist and title from more file names, a file you pick is filed by its own tags, and the Ranking sliders now really change the order."),
        new WhatsNewItem("Downloads that keep going", "Downloads that took longer than 45 seconds could be dropped as stalled; ORBIT now counts the bytes as they arrive. A download that does stall is tried again with someone else instead of ending as Cancelled."),
        new WhatsNewItem("Minor keys fixed", "Some minor tracks showed, and exported to Rekordbox, Traktor, Serato and VirtualDJ, as their major key. ORBIT repaired the keys it had copied wrongly when it started; keys from tags or set by hand were left alone. The Camelot wheel filter now finds analysed tracks too."),
        new WhatsNewItem("Cue Forge, tidier", "Cue, Generate and Grid tabs sit next to the cue list, so the waveform gets its room back, and the rare actions are under …. In short windows the pads and cue list shrink instead of disappearing. Zoomed in, the waveform is now in time with the grid."),
        new WhatsNewItem("Analysis page in tabs", "Insights, To do, Queue and Tracks, each at full height. Files with glitches can be played first, then kept or downloaded again, and downloading a damaged file again keeps your rating, colour and play count."),
    };
}
