namespace SLSKDONET.Tests;

/// <summary>
/// How long a test waits for work on the thread pool before calling it hung. On a small CI machine other
/// tests can keep the pool busy for seconds, so this only separates "slow" from "never". A test that
/// passes returns as soon as the work is done. To check that something is fast, measure it instead.
/// </summary>
internal static class TestTimeouts
{
    public static readonly TimeSpan Background = TimeSpan.FromSeconds(30);

    /// <summary>Waits for a background result instead of guessing how long it takes. The assertion after it reports a miss.</summary>
    public static async Task Until(Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow + Background;
        while (!await done() && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    public static Task Until(Func<bool> done) => Until(() => Task.FromResult(done()));
}
