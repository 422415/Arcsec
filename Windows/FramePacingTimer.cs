using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LanShare;

internal sealed class FramePacingTimer : WaitHandle
{
    private const uint HighResolution = 0x00000002;
    private const uint TimerModifyStateAndSynchronize = 0x00100002;

    private FramePacingTimer(SafeWaitHandle handle) => SafeWaitHandle = handle;

    public static FramePacingTimer? TryCreate()
    {
        var handle = CreateWaitableTimerExW(0, null, HighResolution, TimerModifyStateAndSynchronize);
        if (!handle.IsInvalid) return new FramePacingTimer(handle);
        handle.Dispose();
        return null;
    }

    public async ValueTask WaitAsync(TimeSpan delay, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        long dueTime = -Math.Max(1, delay.Ticks);
        if (!SetWaitableTimer(SafeWaitHandle, in dueTime, 0, 0, 0, false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), stop);
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(this,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
            completion, Timeout.Infinite, executeOnlyOnce: true);
        try { await completion.Task.WaitAsync(stop); }
        finally { registration.Unregister(null); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period,
        nint completion, nint state, [MarshalAs(UnmanagedType.Bool)] bool resume);
}
