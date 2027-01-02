using System;
using SLSKDONET.Models;

namespace SLSKDONET.Events;

/// <summary>
/// Soulseek seems to hold our searches back, or does so no longer.
/// <paramref name="NextCheckUtc"/>: when ORBIT tests again, if it can.
/// </summary>
public record SearchLimitChangedEvent(ThrottleStatus Status, DateTime? NextCheckUtc);
