namespace Agropecuaria.Application;

public readonly record struct ClockReading(DateTimeOffset Now, bool Reliable, bool WentBack);

// The time an offline lease is measured with. It never goes back: it is the latest wall time seen, by this process or by an
// earlier one, plus the monotonic time elapsed since. Only an answer of the authority may correct it.
public sealed class SessionClock(TimeProvider time)
{
    // Ordinary corrections of a healthy computer are smaller. docs/offline-session-security.md explains the limits.
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
    private readonly Lock gate = new();
    private DateTimeOffset latest = DateTimeOffset.MinValue;
    private long stamp = time.GetTimestamp();
    private bool measured = true;

    // While this process runs, the monotonic counter measures the lease even if somebody changes the date (on Windows it also
    // counts suspension and hibernation). After a start with an earlier date than the saved one, nobody measured the time
    // that the computer was off, so the reading is not reliable until the date is right or the authority answers.
    public ClockReading Read()
    {
        lock (gate)
        {
            var wall = time.GetUtcNow(); var proven = latest + time.GetElapsedTime(stamp);
            if (wall >= proven) Set(proven = wall, true);
            var back = wall < proven - Tolerance;
            measured |= !back;
            return new(proven, measured, back);
        }
    }
    public void Resume(DateTimeOffset saved) { lock (gate) Set(saved, false); }
    public void Trust(DateTimeOffset authority) { lock (gate) Set(authority, true); }
    private void Set(DateTimeOffset utc, bool known) { latest = utc; stamp = time.GetTimestamp(); measured = known; }
}
