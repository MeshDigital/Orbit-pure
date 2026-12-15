using System;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Services;
using Xunit;

namespace SLSKDONET.Tests.Services;

public class SearchTimeBudgetTests
{
    [Fact]
    public async Task WaitingForATurn_DoesNotUseUpTheTime()
    {
        using var budget = new SearchTimeBudget(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        await Task.Delay(300);
        Assert.False(budget.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task TimeOnTheNetwork_CancelsWhenUsedUp()
    {
        using var budget = new SearchTimeBudget(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        budget.Resume();
        await AssertCancelledAsync(budget.Token);
    }

    [Fact]
    public async Task Pause_StopsTheClock_UntilEverySearchEnded()
    {
        using var budget = new SearchTimeBudget(TimeSpan.FromSeconds(1), CancellationToken.None);
        budget.Resume();
        budget.Resume();
        budget.Pause();
        budget.Pause();
        await Task.Delay(1500);
        Assert.False(budget.Token.IsCancellationRequested);

        budget.Resume();
        budget.Resume();
        budget.Pause(); // one is still running
        await AssertCancelledAsync(budget.Token);
    }

    [Fact]
    public void CallerCancelling_CancelsEvenWhilePaused()
    {
        using var caller = new CancellationTokenSource();
        using var budget = new SearchTimeBudget(TimeSpan.FromSeconds(60), caller.Token);
        caller.Cancel();
        Assert.True(budget.Token.IsCancellationRequested);
    }

    [Fact]
    public void AfterDispose_LateCallbacksAreHarmless()
    {
        var budget = new SearchTimeBudget(TimeSpan.FromSeconds(1), CancellationToken.None);
        budget.Dispose();
        budget.Resume();
        budget.Pause();
    }

    private static async Task AssertCancelledAsync(CancellationToken token)
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(10), token));
}
