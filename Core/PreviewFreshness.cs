namespace LanShare;

public sealed class PreviewFreshness(TimeProvider? timeProvider = null)
{
    public static readonly TimeSpan MaximumAge = TimeSpan.FromMilliseconds(750);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private long displayedAt = long.MinValue;

    public void MarkDisplayed() => Volatile.Write(ref displayedAt, clock.GetTimestamp());

    public bool IsFresh
    {
        get
        {
            var last = Volatile.Read(ref displayedAt);
            return last != long.MinValue && clock.GetElapsedTime(last) < MaximumAge;
        }
    }
}
