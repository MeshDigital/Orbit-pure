using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Audio;

namespace SLSKDONET.Services.Transitions;

/// <summary>Remembers the corrections made with the player's nudge buttons, for each pair of tracks.</summary>
public interface IMixNudgeStore
{
    Task<MixNudge?> GetAsync(string? outgoingHash, string? incomingHash);

    /// <summary>Null, or a nudge of 0, forgets the pair. False when it couldn't be saved.</summary>
    Task<bool> SaveAsync(string outgoingHash, string incomingHash, MixNudge? nudge);
}

public sealed class MixNudgeStore : IMixNudgeStore
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<MixNudgeStore> _logger;

    public MixNudgeStore(IDbContextFactory<AppDbContext> dbFactory, ILogger<MixNudgeStore> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    private static string Key(string outgoing, string incoming) => $"{outgoing}|{incoming}";

    public async Task<MixNudge?> GetAsync(string? outgoingHash, string? incomingHash)
    {
        if (string.IsNullOrEmpty(outgoingHash) || string.IsNullOrEmpty(incomingHash)) return null;
        try
        {
            string key = Key(outgoingHash, incomingHash);
            await using var db = await _dbFactory.CreateDbContextAsync().ConfigureAwait(false);
            return await db.MixNudges.AsNoTracking().FirstOrDefaultAsync(n => n.Pair == key).ConfigureAwait(false) is { } row
                ? new MixNudge(row.Milliseconds, row.OutgoingSeconds, row.IncomingSeconds)
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Nudge] Couldn't read the correction for {Out} -> {In}", outgoingHash, incomingHash);
            return null;
        }
    }

    public async Task<bool> SaveAsync(string outgoingHash, string incomingHash, MixNudge? nudge)
    {
        try
        {
            string key = Key(outgoingHash, incomingHash);
            await using var db = await _dbFactory.CreateDbContextAsync().ConfigureAwait(false);
            var row = await db.MixNudges.FirstOrDefaultAsync(n => n.Pair == key).ConfigureAwait(false);
            if (nudge is null || Math.Abs(nudge.Milliseconds) < 0.01)
            {
                if (row == null) return true;
                db.MixNudges.Remove(row);
            }
            else
            {
                if (row == null) db.MixNudges.Add(row = new MixNudgeEntity { Pair = key });
                (row.Milliseconds, row.OutgoingSeconds, row.IncomingSeconds, row.UpdatedAtUtc) =
                    (nudge.Milliseconds, nudge.OutgoingSeconds, nudge.IncomingSeconds, DateTime.UtcNow);
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Nudge] Couldn't save the correction for {Out} -> {In}", outgoingHash, incomingHash);
            return false;
        }
    }
}
