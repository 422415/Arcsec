using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LanShare;

// The display power APIs act on the session. Bind the host's opt-in to one output.
internal sealed class SharedDisplayPower : NativeWindow, IDisposable
{
    internal readonly record struct Target(string? Name, long Adapter, uint Id);
    private static readonly Guid SessionDisplayState = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private readonly Target target;
    internal Target Output => target;
    private Action? onTargetLost;
    private nint notification;
    private SafeFileHandle? request;
    private uint? inputBeforeWake;
    private bool initialStateReceived, observedOn;
    private readonly System.Windows.Forms.Timer topologyCheck = new() { Interval = 1000 };

    internal static Target? EligibleTarget(string? name)
    {
        try
        {
            if (NativeVideo.LanGetSoleDisplayTarget(name, out long adapter, out uint id) != 0 && NativeVideo.IsIndirectDisplay(name))
                return new Target(name, adapter, id);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        return null;
    }

    internal SharedDisplayPower(nint window, Target target, Action? onTargetLost = null)
    {
        this.target = target;
        this.onTargetLost = onTargetLost;
        AssignHandle(window);
        notification = RegisterPowerSettingNotification(window, in SessionDisplayState, 0);
        topologyCheck.Tick += (_, _) => CheckOutput();
        if (onTargetLost is not null) topologyCheck.Start();
    }

    private void CheckOutput()
    {
        if (SameOutput()) return;
        var lost = onTargetLost;
        onTargetLost = null;
        Disarm();
        lost?.Invoke();
    }

    private bool SameOutput() =>
        NativeVideo.LanGetSoleDisplayTarget(target.Name, out long adapter, out uint id) != 0 &&
        adapter == target.Adapter && id == target.Id;

    private bool CanChangePower()
    {
        if (!SameOutput()) return false;
        try { DesktopCapture.RequireInteractiveDesktop(); return true; }
        catch (InvalidOperationException) { return false; }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x218 && message.WParam == 0x8013 && message.LParam != 0 &&
            Marshal.PtrToStructure<Guid>(message.LParam) == SessionDisplayState &&
            Marshal.ReadInt32(message.LParam, 16) == 4)
        {
            int state = Marshal.ReadInt32(message.LParam, 20);
            if (state is 1 or 2) observedOn = true;
            if (!initialStateReceived)
            {
                initialStateReceived = true;
                if (CanChangePower())
                {
                    if (state == 0) inputBeforeWake = LastInput();
                    if (state is 1 or 2 || state == 0 && inputBeforeWake.HasValue)
                    {
                        request = NativeVideo.LanBeginDisplayRequest();
                        if (request.IsInvalid) ReleaseRequest();
                        else topologyCheck.Start();
                    }
                }
            }
            else if (state == 0 && observedOn && request is not null)
            {
                // Honor a subsequent request to turn the display off.
                Disarm();
            }
        }
        else if (message.Msg == 0x7e) CheckOutput(); // WM_DISPLAYCHANGE
        else if (message.Msg == 0x2) Disarm(); // WM_DESTROY
        base.WndProc(ref message);
    }

    private void ReleaseRequest()
    {
        if (onTargetLost is null) topologyCheck.Stop();
        using var active = request;
        request = null;
        if (active is { IsInvalid: false }) PowerClearRequest(active, 0);
    }

    private void Disarm()
    {
        initialStateReceived = true;
        inputBeforeWake = null;
        ReleaseRequest();
    }

    public void Dispose()
    {
        onTargetLost = null;
        ReleaseRequest();
        if (notification != 0)
        {
            UnregisterPowerSettingNotification(notification);
            notification = 0;
        }
        if (Handle != 0)
        {
            var window = Handle;
            ReleaseHandle();
            if (inputBeforeWake.HasValue && CanChangePower() && LastInput() == inputBeforeWake)
                SendMessageW(window, 0x112, 0xf170, 2); // Restore the previously sleeping output.
        }
        inputBeforeWake = null;
        topologyCheck.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { public uint Size, Tick; }
    private static uint? LastInput()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Tick : null;
    }
    [DllImport("user32")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32")] private static extern nint RegisterPowerSettingNotification(nint window, in Guid setting, uint flags);
    [DllImport("user32")] private static extern bool UnregisterPowerSettingNotification(nint notification);
    [DllImport("user32", ExactSpelling = true)] private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("kernel32")] private static extern bool PowerClearRequest(SafeFileHandle request, int type);
}
