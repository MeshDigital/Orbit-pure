using SLSKDONET.Configuration;

namespace SLSKDONET.ViewModels;

/// <summary>One choice for Settings → Playlist panel → "Open the Library on".</summary>
public sealed record LibraryStartViewOption(LibraryStartView Value, string Name, string Description);
