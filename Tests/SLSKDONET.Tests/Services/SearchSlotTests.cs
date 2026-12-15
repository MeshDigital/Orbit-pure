using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

public class SearchSlotTests
{
    [Fact]
    public async Task TypedSearches_GoAheadOfQueuedAutomaticOnes_InOrder()
    {
        var slot = new SearchSlot();
        await slot.WaitAsync(false, CancellationToken.None);
        var order = new List<string>();

        async Task Run(string name, bool interactive)
        {
            await slot.WaitAsync(interactive, CancellationToken.None);
            order.Add(name); // the slot itself makes this exclusive
            slot.Release();
        }

        var all = Task.WhenAll(Run("auto1", false), Run("auto2", false), Run("typed1", true), Run("typed2", true), Run("auto3", false));
        slot.Release();
        await all.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { "typed1", "typed2", "auto1", "auto2", "auto3" }, order);
    }

    [Fact]
    public async Task AWaiterFromABusyUiThread_GetsTheSlot_WithoutThatThread()
    {
        var slot = new SearchSlot();
        await slot.WaitAsync(false, CancellationToken.None);

        Task waiting;
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new BusyThread());
        try { waiting = slot.WaitAsync(true, CancellationToken.None); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }

        slot.Release();

        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>A UI thread that never gets round to what is posted to it.</summary>
    private sealed class BusyThread : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    [Fact]
    public async Task CancelledWaiter_LeavesTheQueue_AndTheSlotStaysUsable()
    {
        var slot = new SearchSlot();
        await slot.WaitAsync(false, CancellationToken.None);

        using var typedCts = new CancellationTokenSource();
        using var autoCts = new CancellationTokenSource();
        var typed = slot.WaitAsync(true, CancellationToken.None);
        var cancelledTyped = slot.WaitAsync(true, typedCts.Token);
        var cancelledAuto = slot.WaitAsync(false, autoCts.Token);
        typedCts.Cancel();
        autoCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTyped);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledAuto);

        var auto = slot.WaitAsync(false, CancellationToken.None);
        var typedLater = slot.WaitAsync(true, CancellationToken.None);

        foreach (var expected in new[] { typed, typedLater, auto })
        {
            Assert.False(expected.IsCompleted);
            slot.Release();
            await expected.WaitAsync(TimeSpan.FromSeconds(10));
        }

        slot.Release();
        await slot.WaitAsync(false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
