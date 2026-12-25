namespace Agropecuaria.Application;

// Coalesced wake-up, raised only after a commit. Losing one is harmless: the periodic cycle reads SQLite anyway.
public sealed class SyncSignal
{
    private readonly SemaphoreSlim raised = new(0, 1);
    public void Raise() { lock (raised) { if (raised.CurrentCount == 0) raised.Release(); } }
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => raised.WaitAsync(timeout, ct);
}

// "random" is in [0,1) so the schedule can be tested without sleeping.
public static class SyncPace
{
    public static TimeSpan Idle(double random) => TimeSpan.FromSeconds(60 + 6 * random);

    // Half fixed and half random: tills that lost the same server do not come back together.
    public static TimeSpan Retry(int failures, TimeSpan? asked, double random)
    {
        var backoff = Math.Min(60, 2 * Math.Pow(2, Math.Min(failures, 5))) * (0.5 + random / 2);
        var requested = Math.Min(asked?.TotalSeconds ?? 0, 300) * (1 + random / 10);
        return TimeSpan.FromSeconds(Math.Max(backoff, requested));
    }
}

// Decides what may end the wait after each cycle.
public sealed class SyncSchedule(SyncSignal work)
{
    private int failures;
    public SyncSignal Network { get; } = new();

    public async Task WaitAsync(SyncRun last, CancellationToken ct, TimeSpan? idle = null)
    {
        var random = Random.Shared.NextDouble();
        if (last.Healthy)
        {
            failures = 0;
            await work.WaitAsync(idle ?? SyncPace.Idle(random), ct);
            return;
        }
        if (last.Advanced) failures = 0;
        // New work never shortens a failure wait: the retry will read it from SQLite.
        var delay = SyncPace.Retry(++failures, last.RetryAfter, random);
        if (last.RetryAfter != null) await Task.Delay(delay, ct);
        else if (await Network.WaitAsync(delay, ct)) failures = 0;
    }
}
