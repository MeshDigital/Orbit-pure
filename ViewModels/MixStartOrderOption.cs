using SLSKDONET.Configuration;

namespace SLSKDONET.ViewModels;

/// <summary>One choice for <see cref="MixStartOrder"/> in Settings → Playback.</summary>
public sealed record MixStartOrderOption(MixStartOrder Value, string Name, string Description);
