namespace Ram.Launching;

/// <summary>
/// Tracks consecutive failed rejoin attempts. It is deliberately pure: callers supply
/// the configured base delay and decide when a stable InGame period resets it.
/// </summary>
public sealed class RejoinPolicy
{
    private readonly object _sync = new();
    private int _failedAttempts;

    public int FailedAttempts
    {
        get
        {
            lock (_sync) return _failedAttempts;
        }
    }

    public bool CanRejoin(int maxAttempts)
    {
        lock (_sync) return _failedAttempts < Math.Max(0, maxAttempts);
    }

    public TimeSpan DelayForNextAttempt(int baseDelaySeconds)
    {
        lock (_sync)
        {
            if (_failedAttempts == 0) return TimeSpan.FromSeconds(Math.Max(0, baseDelaySeconds));
            var seconds = _failedAttempts switch
            {
                1 => 10,
                2 => 30,
                3 => 60,
                _ => 120,
            };
            return TimeSpan.FromSeconds(seconds);
        }
    }

    public void RecordFailure()
    {
        lock (_sync) _failedAttempts++;
    }

    public void Reset()
    {
        lock (_sync) _failedAttempts = 0;
    }
}
