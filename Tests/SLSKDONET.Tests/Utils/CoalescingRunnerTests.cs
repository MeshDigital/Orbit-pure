using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SLSKDONET.Utils;
using Xunit;

namespace SLSKDONET.Tests.Utils;

/// <summary>
/// The Library reloaded once per "library updated" event, overlapping reloads, and after a busy
/// spell ran the backlog back to back. The runner folds a burst into one run and never overlaps.
/// </summary>
public sealed class CoalescingRunnerTests
{
    /// <summary>Waits that finish only when the test says so.</summary>
    private sealed class ManualDelays
    {
        private readonly Queue<TaskCompletionSource> _waiting = new();
        public int Waiting => _waiting.Count;
        public Task Delay(TimeSpan _) { var t = new TaskCompletionSource(); _waiting.Enqueue(t); return t.Task; }
        public void FinishNext() => _waiting.Dequeue().SetResult();
    }

    private sealed class Job
    {
        private TaskCompletionSource? _current;
        public int Runs { get; private set; }
        public int Running { get; private set; }
        public int MostAtOnce { get; private set; }

        public Task Run()
        {
            Runs++;
            Running++;
            MostAtOnce = Math.Max(MostAtOnce, Running);
            _current = new TaskCompletionSource();
            return _current.Task;
        }

        public void Finish()
        {
            Running--;
            _current!.SetResult();
        }
    }

    [Fact]
    public void ABurstOfRequests_RunsTheJobOnce()
    {
        var delays = new ManualDelays();
        var job = new Job();
        var runner = new CoalescingRunner(job.Run, TimeSpan.FromSeconds(1), ex => throw ex, delays.Delay);

        for (var i = 0; i < 5; i++) runner.Request();
        Assert.Equal(1, delays.Waiting);
        Assert.Equal(0, job.Runs);

        delays.FinishNext();
        Assert.Equal(1, job.Runs);
        job.Finish();

        Assert.Equal(1, job.Runs);
        Assert.Equal(0, delays.Waiting);
    }

    [Fact]
    public void RequestsDuringARun_GiveExactlyOneMoreRun_NeverTwoAtOnce()
    {
        var delays = new ManualDelays();
        var job = new Job();
        var runner = new CoalescingRunner(job.Run, TimeSpan.FromSeconds(1), ex => throw ex, delays.Delay);

        runner.Request();
        delays.FinishNext();
        Assert.Equal(1, job.Running);

        runner.Request();
        runner.Request();
        runner.Request();
        Assert.Equal(1, job.Runs);

        job.Finish();
        Assert.Equal(1, delays.Waiting);
        delays.FinishNext();
        Assert.Equal(2, job.Runs);
        job.Finish();

        Assert.Equal(2, job.Runs);
        Assert.Equal(1, job.MostAtOnce);

        // Idle again: the next request starts a new wait.
        runner.Request();
        Assert.Equal(1, delays.Waiting);
    }

    [Fact]
    public void AFailingRun_IsReported_AndLaterRequestsStillRun()
    {
        var delays = new ManualDelays();
        var errors = new List<Exception>();
        var runs = 0;
        var runner = new CoalescingRunner(
            () => { runs++; return runs == 1 ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask; },
            TimeSpan.FromSeconds(1), errors.Add, delays.Delay);

        runner.Request();
        delays.FinishNext();
        Assert.Single(errors);

        runner.Request();
        delays.FinishNext();
        Assert.Equal(2, runs);
        Assert.Single(errors);
    }
}
