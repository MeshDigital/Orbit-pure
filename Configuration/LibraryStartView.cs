namespace SLSKDONET.Configuration;

/// <summary>What the Library shows when it first opens after ORBIT starts (Settings → Playlist panel).</summary>
public enum LibraryStartView
{
    /// <summary>Every track. ORBIT already loads this view at startup.</summary>
    AllTracks = 0,

    /// <summary>The playlist (or All tracks) that was open when ORBIT last closed.</summary>
    LastOpened = 1,

    /// <summary>The most recently created playlist.</summary>
    NewestPlaylist = 2,
}
