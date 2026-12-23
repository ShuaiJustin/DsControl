namespace DsControl.TestSupport.Time;

public sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset initialTime)
    {
        _utcNow = initialTime.ToUniversalTime();
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
        {
            return _utcNow;
        }
    }

    public void Advance(TimeSpan amount)
    {
        if (amount < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Time cannot move backward.");
        }

        lock (_sync)
        {
            _utcNow += amount;
        }
    }
}
