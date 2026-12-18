namespace ManagedCode.FreeHand;

/// <summary>A provider request allowance shared across independent, possibly concurrent run meters.</summary>
public sealed class FreeHandRequestBudget
{
    private long _attempts;

    public FreeHandRequestBudget(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        Maximum = maximum;
    }

    public int Maximum { get; }
    public int Used => (int)Math.Min(Interlocked.Read(ref _attempts), Maximum);

    internal void Acquire()
    {
        if (Interlocked.Increment(ref _attempts) > Maximum)
            throw new FreeHandLimitException(RunLimit.Requests);
    }
}
