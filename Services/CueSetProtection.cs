using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;

namespace SLSKDONET.Services;

/// <summary>The persisted state of a track's cue-set protection.</summary>
public sealed record CueSetProtectionInfo(bool IsLocked, int Revision, DateTime? LockedAtUtc, string Reason)
{
    public static readonly CueSetProtectionInfo Unlocked = new(false, 0, null, string.Empty);

    /// <summary>Only the user's own lock stops cue edits. A saved transition stops automatic regeneration
    /// and nothing else: preparing a mix is when the DJ still moves cues by hand.</summary>
    public bool BlocksEdits => IsLocked && Reason == CueSetProtectionRules.ManualReason;
}

public enum CueSetWriteStatus
{
    Written = 0,
    Locked = 1,
    Conflict = 2,
}

/// <summary>Result of a guarded cue-set or automatic-regeneration write.</summary>
public sealed record CueSetWriteResult(CueSetWriteStatus Status, CueSetProtectionInfo Protection)
{
    public bool Written => Status == CueSetWriteStatus.Written;
    public static CueSetWriteResult Ok(CueSetProtectionInfo protection) => new(CueSetWriteStatus.Written, protection);
    public static CueSetWriteResult Locked(CueSetProtectionInfo protection) => new(CueSetWriteStatus.Locked, protection);
    public static CueSetWriteResult Conflict(CueSetProtectionInfo protection) => new(CueSetWriteStatus.Conflict, protection);
}

/// <summary>What happened when a caller asked to regenerate cues. Kept richer than a bool so
/// “locked” is never reported as “not analysed” or as a failure.</summary>
public enum CueRegenerationOutcome
{
    Regenerated = 0,
    Locked = 1,
    NoAnalysis = 2,
    NoCues = 3,
    Failed = 4,
}

/// <summary>
/// Optional capability implemented by the real cue store. Test/fake stores without it keep their
/// small in-memory behaviour; production sessions use this guarded path.
/// </summary>
public interface ICueSetProtectionStore
{
    Task<CueSetProtectionInfo> GetCueSetProtectionAsync(string trackUniqueHash, CancellationToken cancellationToken = default);
    Task<CueSetWriteResult> SaveCueSetAsync(string trackUniqueHash, IEnumerable<CuePointEntity> cuePoints,
        int expectedProtectionRevision, CancellationToken cancellationToken = default);
    Task<CueSetProtectionInfo> LockCueSetAsync(string trackUniqueHash, string reason, CancellationToken cancellationToken = default);
    Task<CueSetProtectionInfo> UnlockCueSetAsync(string trackUniqueHash, CancellationToken cancellationToken = default);
}

/// <summary>Database rules shared by repositories, generators and the editor store.</summary>
public static class CueSetProtectionRules
{
    public const string SavedPlaylistTransitionReason = "Saved playlist transition";
    public const string SavedSetTransitionReason = "Saved set transition";
    public const string ManualReason = "Locked by you";

    public static CueSetProtectionInfo ToInfo(CueSetProtectionEntity? row) => row is null
        ? CueSetProtectionInfo.Unlocked
        : new CueSetProtectionInfo(row.IsLocked, row.Revision, row.LockedAtUtc, row.Reason ?? string.Empty);

    public static async Task<CueSetProtectionEntity?> FindAsync(AppDbContext db, string trackUniqueHash,
        CancellationToken ct = default)
    {
        var hash = trackUniqueHash.Trim();
        return await db.CueSetProtections.FirstOrDefaultAsync(p => p.TrackUniqueHash == hash, ct).ConfigureAwait(false);
    }

    public static async Task<CueSetProtectionInfo> GetInfoAsync(AppDbContext db, string trackUniqueHash,
        CancellationToken ct = default) => ToInfo(await FindAsync(db, trackUniqueHash, ct).ConfigureAwait(false));

    public static async Task<bool> IsLockedAsync(AppDbContext db, string trackUniqueHash,
        CancellationToken ct = default)
    {
        var hash = trackUniqueHash.Trim();
        return await db.CueSetProtections.AsNoTracking()
            .AnyAsync(p => p.TrackUniqueHash == hash && p.IsLocked, ct).ConfigureAwait(false);
    }

    /// <summary>Marks a track protected if it is not already locked. The caller owns SaveChanges and
    /// should include that save in the same transaction as the event that earned the protection.</summary>
    public static CueSetProtectionInfo LockInContext(AppDbContext db, string trackUniqueHash, string reason, DateTime utcNow)
    {
        var hash = trackUniqueHash.Trim();
        if (hash.Length == 0) return CueSetProtectionInfo.Unlocked;
        var row = db.CueSetProtections.Local.FirstOrDefault(p => p.TrackUniqueHash == hash)
                  ?? db.CueSetProtections.FirstOrDefault(p => p.TrackUniqueHash == hash);
        if (row is null)
        {
            row = new CueSetProtectionEntity { TrackUniqueHash = hash };
            db.CueSetProtections.Add(row);
        }
        // The user's own lock is stronger than a saved transition's, so it replaces that reason.
        bool strengthens = reason == ManualReason && row.Reason != ManualReason;
        if (!row.IsLocked || strengthens)
        {
            row.IsLocked = true;
            row.LockedAtUtc = utcNow;
            row.Reason = Truncate(reason, 120);
            row.Revision++;
        }
        return ToInfo(row);
    }

    /// <summary>A saved transition keeps both tracks' cues from being regenerated. A kept "Auto" isn't tied
    /// to any cue (playback plans it again every time), so it protects nothing.</summary>
    public static void ProtectSavedPair(AppDbContext db, TransitionOrigin origin, string? outgoingHash, string? incomingHash,
        string reason, DateTime utcNow)
    {
        if (origin == TransitionOrigin.AutoKept) return;
        if (!string.IsNullOrWhiteSpace(outgoingHash)) LockInContext(db, outgoingHash, reason, utcNow);
        if (!string.IsNullOrWhiteSpace(incomingHash)) LockInContext(db, incomingHash, reason, utcNow);
    }

    public static CueSetProtectionInfo UnlockInContext(AppDbContext db, string trackUniqueHash, DateTime utcNow)
    {
        var hash = trackUniqueHash.Trim();
        var row = db.CueSetProtections.Local.FirstOrDefault(p => p.TrackUniqueHash == hash)
                  ?? db.CueSetProtections.FirstOrDefault(p => p.TrackUniqueHash == hash);
        if (row is null)
        {
            // Keep a revision row after an explicit unlock: an editor opened before the lock must
            // still fail its old expected revision instead of becoming valid again.
            row = new CueSetProtectionEntity { TrackUniqueHash = hash, Revision = 1 };
            db.CueSetProtections.Add(row);
            return ToInfo(row);
        }
        if (row.IsLocked)
        {
            row.IsLocked = false;
            row.UnlockedAtUtc = utcNow;
            row.Revision++;
        }
        return ToInfo(row);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
