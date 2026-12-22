using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Services.Sharing;
using Xunit;

namespace SLSKDONET.Tests.Services.Sharing;

public sealed class UploadQueueTests
{
    private static UploadQueue Queue(int slots = 2, int filesPerPerson = 100)
        => new(() => new UploadLimits(slots, filesPerPerson));

    private static UploadTicket Ask(UploadQueue queue, string person, string file)
    {
        var (outcome, ticket) = queue.Request(person, file);
        Assert.Equal(UploadRequestOutcome.Accepted, outcome);
        return ticket!;
    }

    [Fact]
    public void OnePersonGetsOneUploadAtATime_EvenWithFreeSlots()
    {
        var queue = Queue(slots: 3);

        var first = Ask(queue, "ann", "a1");
        var second = Ask(queue, "ann", "a2");

        Assert.True(first.WaitForTurnAsync().IsCompletedSuccessfully);
        Assert.False(second.WaitForTurnAsync().IsCompleted);
        Assert.Equal(1, queue.RunningCount);
        Assert.Equal(1, queue.WaitingCount);

        // Ann's waiting file can't start, so a newcomer would still start at once.
        Assert.True(queue.HasFreeSlot);
    }

    [Fact]
    public void PeopleTakeTurns_SoOneBigRequestDoesNotHoldTheQueue()
    {
        var queue = Queue(slots: 1);
        var started = new List<string>();

        var tickets = new List<UploadTicket>();
        foreach (var file in new[] { "a1", "a2", "a3" })
            tickets.Add(Ask(queue, "ann", file));
        tickets.Add(Ask(queue, "bob", "b1"));
        tickets.Add(Ask(queue, "bob", "b2"));

        for (var i = 0; i < 5; i++)
        {
            var running = tickets.Single(t => t.WaitForTurnAsync().IsCompletedSuccessfully && !started.Contains(t.Filename));
            started.Add(running.Filename);
            queue.Finish(running);
        }

        Assert.Equal(new[] { "a1", "b1", "a2", "b2", "a3" }, started);
        Assert.Equal(0, queue.RunningCount);
        Assert.Equal(0, queue.WaitingCount);
    }

    [Fact]
    public void PastTheLimitPerPerson_TheAnswerIsTooManyFiles_UntilOneFinishes()
    {
        var queue = Queue(slots: 1, filesPerPerson: 2);
        var first = Ask(queue, "ann", "a1");
        Ask(queue, "ann", "a2");

        Assert.Equal(UploadRequestOutcome.TooManyFiles, queue.Request("ann", "a3").Outcome);
        Assert.Equal(UploadRequestOutcome.Accepted, queue.Request("bob", "b1").Outcome);

        queue.Finish(first);
        Assert.Equal(UploadRequestOutcome.Accepted, queue.Request("ann", "a3").Outcome);
    }

    [Fact]
    public void AskingTwiceForTheSameFile_QueuesItOnce()
    {
        var queue = Queue(slots: 1);
        Ask(queue, "ann", "a1");
        Ask(queue, "ann", "a2");

        Assert.Equal(UploadRequestOutcome.AlreadyQueued, queue.Request("ANN", "A2").Outcome);
        Assert.Equal(1, queue.WaitingCount);
    }

    [Fact]
    public void PlaceInQueue_FollowsTheTurns()
    {
        var queue = Queue(slots: 1);
        Ask(queue, "ann", "a1"); // uploading
        Ask(queue, "ann", "a2");
        Ask(queue, "ann", "a3");
        Ask(queue, "bob", "b1");

        Assert.Equal(0, queue.PlaceInQueue("ann", "a1"));
        Assert.Equal(1, queue.PlaceInQueue("bob", "b1")); // Bob hasn't had a turn, so he is next
        Assert.Equal(2, queue.PlaceInQueue("ann", "a2"));
        Assert.Equal(3, queue.PlaceInQueue("ann", "a3"));
        Assert.Null(queue.PlaceInQueue("bob", "never-asked"));
        Assert.Null(queue.PlaceInQueue("carl", "c1"));
    }

    [Fact]
    public void FreeSlot_IsReportedOnlyWhenANewRequestWouldStartNow()
    {
        var queue = Queue(slots: 2);
        Ask(queue, "ann", "a1");
        Assert.True(queue.HasFreeSlot);

        Ask(queue, "bob", "b1");
        Assert.False(queue.HasFreeSlot);
    }

    [Fact]
    public void MoreSlots_StartTheNextFilesAtOnce()
    {
        var slots = 1;
        var queue = new UploadQueue(() => new UploadLimits(slots, 100));
        Ask(queue, "ann", "a1");
        var bob = Ask(queue, "bob", "b1");
        Assert.False(bob.WaitForTurnAsync().IsCompleted);

        slots = 2;
        queue.LimitsChanged();

        Assert.True(bob.WaitForTurnAsync().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StopAll_StopsWaitingAndRunningUploads()
    {
        var queue = Queue(slots: 1);
        var running = Ask(queue, "ann", "a1");
        var waiting = Ask(queue, "bob", "b1");

        queue.StopAll();

        Assert.True(running.Token.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitForTurnAsync());

        queue.Finish(running);
        queue.Finish(waiting);
        Assert.Equal(0, queue.RunningCount);
        Assert.Equal(0, queue.WaitingCount);
    }

    [Fact]
    public void StopPerson_StopsOnlyThatPerson()
    {
        var queue = Queue(slots: 2);
        var ann = Ask(queue, "ann", "a1");
        var bob = Ask(queue, "bob", "b1");

        queue.StopPerson("ANN");

        Assert.True(ann.Token.IsCancellationRequested);
        Assert.False(bob.Token.IsCancellationRequested);
    }

    [Fact]
    public void SlotsAreClampedToWhatAUserCanSet()
    {
        Assert.Equal(1, Queue(slots: 0).Slots);
        Assert.Equal(UploadQueue.MostSlots, Queue(slots: 500).Slots);
    }

    [Fact]
    public async Task ManyPeopleFromManyThreads_LeaveNothingBehind_AndNeverPassTheSlots()
    {
        const int slots = 3;
        var queue = Queue(slots: slots, filesPerPerson: 1000);
        var maxRunning = 0;
        var running = 0;

        async Task Person(int id)
        {
            var uploads = new List<Task>();
            for (var f = 0; f < 50; f++)
            {
                var (outcome, ticket) = queue.Request($"p{id}", $"f{f}");
                Assert.Equal(UploadRequestOutcome.Accepted, outcome);
                uploads.Add(Task.Run(async () =>
                {
                    await ticket!.WaitForTurnAsync();
                    var now = Interlocked.Increment(ref running);
                    InterlockedMax(ref maxRunning, now);
                    await Task.Yield();
                    Interlocked.Decrement(ref running);
                    queue.Finish(ticket);
                }));
            }

            await Task.WhenAll(uploads);
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => Person(i)))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, queue.RunningCount);
        Assert.Equal(0, queue.WaitingCount);
        Assert.InRange(maxRunning, 1, slots);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value
               && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }
}
