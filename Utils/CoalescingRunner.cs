using System;
using System.Threading.Tasks;

namespace SLSKDONET.Utils;

/// <summary>
/// Runs an async job for a stream of requests: never two at once, and a burst of requests becomes
/// one run. A request waits <c>quiet</c> before the job starts (later requests in that time join
/// it); requests that arrive while the job runs ask for exactly one more run afterwards.
///
/// Made for the Library's reload after "library updated" events: analysis re-files one track every
/// few seconds, and each event started its own full reload, so reloads overlapped and, after the UI
/// had been busy, a backlog of them ran back to back.
/// </summary>
public sealed class CoalescingRunner
{
    private readonly Func<Task> _job;
    private readonly TimeSpan _quiet;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Action<Exception> _onError;
    private readonly object _gate = new();
    private bool _pending;
    private bool _looping;

    public CoalescingRunner(Func<Task> job, TimeSpan quiet, Action<Exception> onError, Func<TimeSpan, Task>? delay = null)
    {
        _job = job;
        _quiet = quiet;
        _onError = onError;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>Asks for a run. Returns at once; the job runs later.</summary>
    public void Request()
    {
        lock (_gate)
        {
            _pending = true;
            if (_looping) return;
            _looping = true;
        }

        _ = LoopAsync();
    }

    private async Task LoopAsync()
    {
        while (true)
        {
            try
            {
                await _delay(_quiet);
            }
            catch (Exception ex)
            {
                _onError(ex);
            }

            lock (_gate) _pending = false;

            try
            {
                await _job();
            }
            catch (Exception ex)
            {
                _onError(ex);
            }

            lock (_gate)
            {
                if (!_pending)
                {
                    _looping = false;
                    return;
                }
            }
        }
    }
}
