namespace LogHarbor.Tests.Storage;

/// <summary>Runs <paramref name="onGap"/> whenever maintenance pauses between two transactions, and ends the
/// pause at once. What it throws comes out of the pause, as if the process had died there.</summary>
public sealed class GapClock(Action onGap) : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        onGap();
        return base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}
