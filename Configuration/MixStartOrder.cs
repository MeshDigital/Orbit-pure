namespace SLSKDONET.Configuration;

/// <summary>What Mix does when another order would have fewer big tempo jumps (Settings → Playback).</summary>
public enum MixStartOrder
{
    /// <summary>Say what a better order would change, and ask.</summary>
    Ask = 0,

    /// <summary>Play in the smoother order without asking. The playlist itself keeps its order.</summary>
    BestFlow = 1,

    /// <summary>Always play the list as it is.</summary>
    KeepOrder = 2,
}
