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
        new WhatsNewItem("See where the vocals are", "Prep for Mix and Cue Forge find where the vocals start, stop and come back, and show it on the waveform in Cue Forge and Auto-Mix. In Cue Forge, V jumps to the next vocal part and Mark in/out puts cues around them. Auto-Mix uses it to avoid two voices at once. In the Library, More filters → Scan vocals estimates how much singing every track has, in the background; then filter by Vocal, Some vocals or Instrumental, or show the Vocals column. It needs a stem model: download one in Settings → Components."),
        new WhatsNewItem("Better drops, in every genre", "ORBIT now puts the first drop in the right place more than twice as often, whatever the genre. For tracks you already have, use Generate in Cue Forge. Drop 1 and Drop 2 have their own buttons, and setting one no longer moves the other. On Auto, every genre has its own cues before and after the drop: change them under the waveform."),
        new WhatsNewItem("Lyrics", "The microphone button on Now Playing shows the lyrics and follows the song; click a line to jump to it. In Cue Forge, the Lyrics button shows them under the waveform; right-click a line to put a cue on it. Off until you turn it on: ORBIT then sends the artist and title to lrclib.net, and nothing else."),
        new WhatsNewItem("Download what you need: Components", "Settings → Components lists everything ORBIT uses besides itself, such as FFmpeg, stem separation and the analysis models. Download any of them when you want, and remove them from the same list. AI cue points (CUE-DETR) are now one of those downloads. The next page of this wizard offers the same downloads."),
        new WhatsNewItem("Stem separation", "Split tracks into vocals, drums, bass and other for Edit Lab. The standard model (316 MB) takes about 1 minute for a 4-minute track, the high-quality one (1.27 GB) about 4 minutes."),
        new WhatsNewItem("Intake: choose folders and compare copies", "Pick which folders of a drive to check, compare your copy of a track with the incoming one by ear, and turn folders into playlists. If you write to Rekordbox, Intake can also point Rekordbox at a replaced file."),
        new WhatsNewItem("Backup keeps more", "Backups now include album art, Edit Lab projects, three dated copies of your library, and the tracks you removed. You can check a whole backup, and see what a restore will change before you start it."),
        new WhatsNewItem("Take playlists with you", "Backup → Selected playlists copies the playlists you tick to a USB stick, SSD, phone or MP3 player: a folder per playlist, with a playlist file that works there too. It shows the size against the free space first, and copying again only adds what's new. To copy loose tracks, select them in the Library, then More → Move or copy files… → Copy."),
        new WhatsNewItem("Energy you can trust", "Energy 1 to 10 now means the same on every track: a calm track scores low and a peak-time one high, instead of almost everything landing on 7 to 9. For tracks you already have, the Analysis page offers Measure: about a second a track. Right-click → Set energy overrides it by hand."),
        new WhatsNewItem("A clearer Downloads page", "See the speed, how long the queue still takes and what this session brought in. Every row has its cover, quality, size and time left, and says why a track failed. Click a row for the whole story. The queue shows what really starts next, and dragging a playlist up makes it go first. Downloading a search result, or a file from someone's shared files, now asks that person for that exact file instead of searching again, and Search says \"Free slot\" or \"Queue 12\" in words."),
        new WhatsNewItem("Better keys", "A new key detector: on 150 test tracks it agreed with Rekordbox's key 80 % of the time, the old one 40 %. Tracks analysed from now on get it; right-click → Analyse updates a track you already have."),
        new WhatsNewItem("Cleaner mixes", "When Auto-Mix speeds a track up or down to match tempo, the highs stay clear instead of going dull, and mixes start on the track's real beats. With shuffle on, Auto-Mix picks the next track ahead of time, so it is mixed in instead of cut to."),
        new WhatsNewItem("Full-screen player", "The visual fills the whole screen again, with Up next over it. The new button next to the visual's name changes it by itself: on every new track, or every 16 or 32 bars. Playing a single track now shows the player bar at the bottom too."),
        new WhatsNewItem("Import album lists", "A CSV with only artists and albums now imports: ORBIT looks up each album's tracks on MusicBrainz. When it can't find an album, Search this album takes you there."),
        new WhatsNewItem("Faster and steadier", "ORBIT starts faster, no longer freezes while it analyses, and gives every Soulseek search its full time. Clicking in a playing waveform no longer makes a robot sound. A track you download on its own is analysed like any other, and when your Soulseek account logs in somewhere else, ORBIT stops reconnecting instead of fighting over the login."),
        new WhatsNewItem("Easier to read and find", "Counts read naturally (\"1 track\"), hour-long mixes and tracks keep their hours, and screen readers get names for buttons, sliders and waveforms. Keyboard shortcuts follow where you are: Cue Forge, Edit Lab, Auto-Mix and text boxes keep arrows, Space and Ctrl+D, clicking a button with the mouse no longer re-triggers it on Space, and Settings → Shortcuts shows your keys cleanly. Liked songs lists every track with a heart, and the genre list updates immediately after an online lookup. Cue Forge's track list now has Recently added and All tracks, so a track you downloaded on its own is there too."),
        new WhatsNewItem("Replace damaged files", "Analysis → … → Scan library integrity finds damaged files. ORBIT shows the list and asks first, moves them to the Recycle Bin and downloads them again."),
        new WhatsNewItem("Workstation retired", "Its jobs live in Cue Forge, Auto-Mix and Edit Lab. Locate file… moved to the Library's right-click menu."),
    };
}
