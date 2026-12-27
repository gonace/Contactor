namespace Contactor.Tests;

/// <summary>
/// Waits, in any test, for something another thread does, e.g. the poller's loop or the simulated board. The clocks
/// the tests drive are fake, so nothing here waits for time to pass: the deadline only stops a test that would hang.
/// </summary>
internal static class Wait
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    public static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The condition was not met.");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>As <see cref="UntilAsync(Func{bool})"/>, for a condition that has to be awaited, e.g. a database read.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Deadline;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The condition was not met.");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// Awaits a task another thread or an event finishes, e.g. on a fake clock that never moves: a task that never
    /// finishes fails the test at the deadline instead of hanging the run.
    /// </summary>
    public static Task<T> ForAsync<T>(Task<T> task)
    {
        return task.WaitAsync(Deadline, TestContext.Current.CancellationToken);
    }

    /// <summary>As <see cref="ForAsync{T}(Task{T})"/>, for a task with no result.</summary>
    public static Task ForAsync(Task task)
    {
        return task.WaitAsync(Deadline, TestContext.Current.CancellationToken);
    }
}
