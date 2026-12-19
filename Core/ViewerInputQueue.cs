using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace LanShare;

/// <summary>A session's outgoing input. Unsent moves and advisory receipts can be replaced.</summary>
public sealed class ViewerInputQueue(PreviewFreshness? controlPreview = null)
{
    private const int Capacity = 128;
    private readonly object sync = new();
    private readonly LinkedList<ControlInput> pending = new();
    private readonly Channel<byte> wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private ControlInput? receipt;
    private ulong activeGrant;

    public bool TryWrite(ControlInput item)
    {
        // Focus loss and F12 must cancel queued downs and movement just as
        // a stale preview does. A release never waits behind a drag backlog.
        if (item.Event.Kind == InputKind.ReleaseAll)
            return ReleaseAfterStall(item.Permission);
        lock (sync)
        {
            if (item.Permission != 0 && controlPreview?.IsFresh == false)
                return true; // Discard UI messages left over from a stall.
            if (item.Event.Kind == InputKind.VideoReceived)
                receipt = item;
            else if (item.Event.Kind == InputKind.Move && pending.Last is { } previous
                && previous.Value.Event.Kind == InputKind.Move && previous.Value.Permission == item.Permission)
                previous.Value = item;
            else if (pending.Count < Capacity)
                pending.AddLast(item);
            else
                return item.Event.Kind == InputKind.Move;
            if (item.Event.Kind is InputKind.KeyDown or InputKind.LeftDown or InputKind.RightDown or InputKind.MiddleDown)
                activeGrant = item.Permission;
        }
        wake.Writer.TryWrite(0);
        return true;
    }

    public bool ReleaseAfterStall(ulong permission)
    {
        if (permission == 0) return false;
        lock (sync)
        {
            var release = CancelControl(permission);
            if (pending.Count == Capacity)
                return false;
            pending.AddFirst(release);
        }
        wake.Writer.TryWrite(0);
        return true;
    }

    private ControlInput CancelControl(ulong permission)
    {
        if (permission == activeGrant) activeGrant = 0;
        for (var item = pending.First; item is not null;)
        {
            var next = item.Next;
            if (item.Value.Permission == permission || item.Value.Event.Kind == InputKind.LocalCursor)
                pending.Remove(item);
            item = next;
        }
        return new ControlInput(permission, new RemoteInput(InputKind.ReleaseAll));
    }

    public async IAsyncEnumerable<ControlInput> ReadAllAsync([EnumeratorCancellation] CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            ControlInput? next;
            lock (sync)
            {
                // The decoder can keep the host's feedback timer alive while
                // the UI is hung. Release before sending another receipt.
                if (activeGrant != 0 && controlPreview?.IsFresh == false)
                    next = CancelControl(activeGrant);
                else if (pending.First is { } first)
                {
                    next = first.Value;
                    pending.RemoveFirst();
                }
                else
                {
                    next = receipt;
                    receipt = null;
                }
            }

            if (next is { } available)
                yield return available;
            else
                await wake.Reader.ReadAsync(stop).ConfigureAwait(false);
        }
    }
}
