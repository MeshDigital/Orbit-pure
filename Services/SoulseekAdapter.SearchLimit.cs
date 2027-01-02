using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Events;
using SLSKDONET.Models;

namespace SLSKDONET.Services;

/// <summary>What happens when Soulseek holds our searches back (see <see cref="SearchSilenceWatch"/>).</summary>
public partial class SoulseekAdapter
{
    /// <summary>Replaced in tests.</summary>
    internal SearchSilenceWatch SearchSilence { get; set; } = new();

    // Not disposed: checks may still be ending when the adapter goes.
    private readonly CancellationTokenSource _closing = new();
    private int _checkingSilence;

    internal static bool IsBanMessage(string message) =>
        Regex.IsMatch(message, @"\b(ban|bans|banned)\b", RegexOptions.IgnoreCase);

    private void OnSearchAnswered(string query, int peersAnswered)
    {
        AnnounceSearchLimit(SearchSilence.Searched(query, peersAnswered));
        StartSilenceChecks();
    }

    private void OnServerBan(DateTime untilUtc)
    {
        AnnounceSearchLimit(SearchSilence.Banned(untilUtc));
        StartSilenceChecks();
    }

    private void AnnounceSearchLimit(bool changed)
    {
        if (!changed) return;
        var (status, next) = (SearchSilence.Status, SearchSilence.CheckAt);
        if (status == ThrottleStatus.None)
            _logger.LogInformation("Soulseek answers our searches again.");
        else
            _logger.LogWarning("Soulseek seems to hold our searches back ({Status}); next check: {Next:HH:mm:ss} UTC.", status, next);
        _healthService.RecordThrottle(status);
        _eventBus.Publish(new SearchLimitChangedEvent(status, next));
    }

    private void StartSilenceChecks()
    {
        if (SearchSilence.CheckAt == null || Interlocked.Exchange(ref _checkingSilence, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (SearchSilence.CheckAt is { } at)
                {
                    var wait = at - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero)
                    {
                        // Short steps: a search of the user's own may be answered first, which ends this.
                        await Task.Delay(wait < TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1), _closing.Token);
                        continue;
                    }
                    if (SearchSilence.KnownSearch is { } known)
                        AnnounceSearchLimit(SearchSilence.Checked(await IsAnsweredAsync(known)));
                    else if (SearchSilence.BanEndedWithoutTest())
                        AnnounceSearchLimit(true);
                }
            }
            catch (OperationCanceledException)
            {
                // intentional: ORBIT is closing.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Checking whether Soulseek answers our searches failed");
                AnnounceSearchLimit(SearchSilence.Checked(null));
            }
            finally
            {
                Interlocked.Exchange(ref _checkingSilence, 0);
            }
        });
    }

    /// <summary>Repeats a search that worked before. Null when it could not be sent.</summary>
    private async Task<bool?> IsAnsweredAsync(string query)
    {
        bool? answered = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var profile = SearchLoadSheddingPolicy.Compute(_config, activeSearchCount: 0) with
        {
            Interactive = true, // ahead of the queue, and not held back itself
            IsSilenceCheck = true,
            Dispatched = () => limit.CancelAfter(LongestAutomaticSearch),
            Replied = replies => answered = replies.PeersAnswered > 0
        };
        _logger.LogInformation("Several searches in a row got no reply; repeating one that was answered before: {Query}", query);
        await SearchCoreAsync(query, null, (null, null), DownloadMode.Normal, _ => { }, profile, null, limit.Token);
        return answered;
    }

    /// <summary>Takes the one place for sending a search. Automatic searches wait while Soulseek holds them back.</summary>
    private async Task WaitForSearchTurnAsync(bool interactive, CancellationToken ct)
    {
        while (true)
        {
            while (!interactive && SearchSilence.HoldsSearches) await Task.Delay(500, ct);
            await _outboundSearchSlot.WaitAsync(interactive, ct);
            if (interactive || !SearchSilence.HoldsSearches) return;
            _outboundSearchSlot.Release(); // held back while this one stood in line
        }
    }
}
