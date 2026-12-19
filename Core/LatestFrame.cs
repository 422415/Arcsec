namespace LanShare;

/// <summary>Owns at most one undrawn frame and releases it when superseded.</summary>
public sealed class LatestFrame<T> : IDisposable where T : class, IDisposable
{
    private readonly object sync = new();
    private T? pending;
    private bool closed;

    // A true result requests one dispatch. The consumer takes the newest frame on that dispatch.
    public bool Publish(T frame)
    {
        T? released;
        bool dispatch;
        lock (sync)
        {
            released = closed ? frame : pending;
            dispatch = !closed && pending is null;
            if (!closed)
                pending = frame;
        }
        released?.Dispose();
        return dispatch;
    }

    public T? Take()
    {
        lock (sync)
        {
            var frame = pending;
            pending = null;
            return frame;
        }
    }

    public void Dispose()
    {
        T? frame;
        lock (sync)
        {
            closed = true;
            frame = pending;
            pending = null;
        }
        frame?.Dispose();
    }
}
