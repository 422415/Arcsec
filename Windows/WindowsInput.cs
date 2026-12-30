using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arcsec;

internal sealed class WindowsInput(string displayName)
{
    // Same QPC time base as WGC. Sign identifies a typing hint so the
    // capture thread can read both the event and its time atomically.
    internal long ResponseHint100ns;
    internal volatile bool LocalCursor;
    internal volatile bool Dragging;
    private long lastInput;
    private long lastWheel;
    // Keep capture responsive through the app's short smooth-scroll tail.
    internal bool Scrolling => Stopwatch.GetElapsedTime(Volatile.Read(ref lastWheel)) < TimeSpan.FromMilliseconds(300);
    private int wheelEvents;
    internal int TakeWheelEvents() => Interlocked.Exchange(ref wheelEvents, 0);
    internal bool RecentlyActive => Stopwatch.GetElapsedTime(Volatile.Read(ref lastInput)) < TimeSpan.FromMilliseconds(60);
    private const uint MoveAbsolute = 0xc001U; // MOVE | ABSOLUTE | VIRTUALDESK
    private readonly HashSet<ushort> keys = new();
    private readonly HashSet<InputKind> buttons = new();
    private volatile Screen? target;
    private readonly HostCaret caret = new();
    internal FramePointer? ReadCaret() => target is { } display ? caret.Read(display.Bounds) : null;
    internal string DisplayName => target?.DeviceName ?? displayName;

    // A listening host can restore its original display between requests.
    // Resolve the output when accepting this viewer, before any control grant.
    internal void SelectDisplay(string? temporary = null) => target = DesktopCapture.Display(temporary ?? displayName);

    internal bool RefreshDisplay(InputGrant grant)
    {
        var next = DesktopCapture.Display(DisplayName);
        if (next.Bounds == target?.Bounds) return false;
        grant.DisplayChanged();
        target = next;
        return true;
    }

    public void Apply(RemoteInput input)
    {
        DesktopCapture.RequireInteractiveDesktop();
        var display = DesktopCapture.Display(DisplayName).Bounds;
        if (display != target?.Bounds)
        {
            // Input can arrive before capture observes a layout change.
            Release();
            return;
        }
        if (input.Kind == InputKind.LeftDown)
            caret.BeforeLeftDown(new Point(display.Left + FramePointer.ToPixel(input.A, display.Width),
                display.Top + FramePointer.ToPixel(input.B, display.Height)));
        if (input.Kind is >= InputKind.Move and <= InputKind.MiddleUp)
        {
            var desktop = SystemInformation.VirtualScreen;
            input = input with {
                A = VirtualCoordinate(input.A, display.Width, display.X - desktop.X, desktop.Width),
                B = VirtualCoordinate(input.B, display.Height, display.Y - desktop.Y, desktop.Height)
            };
        }
        switch (input.Kind)
        {
            case InputKind.KeyDown:
            case InputKind.KeyUp:
                bool up = input.Kind == InputKind.KeyUp;
                if (up && !keys.Contains(input.A)) return;
                Send(Keyboard(input.A, up));
                if (up) keys.Remove(input.A);
                else
                {
                    caret.ClearClick();
                    keys.Add(input.A);
                    if (input.A is 0x08 or 0x0D or 0x20 or 0x2E or >= 0x30 and <= 0x6F or >= 0xBA)
                        Interlocked.Exchange(ref ResponseHint100ns, -Stopwatch.GetElapsedTime(0).Ticks);
                }
                break;
            case InputKind.Wheel:
                Send(Mouse(0, 0, 0x0800, unchecked((uint)(int)(short)input.A)));
                Interlocked.Increment(ref wheelEvents);
                Volatile.Write(ref lastWheel, Stopwatch.GetTimestamp());
                break;
            case InputKind.Move:
                Send(Mouse(input.A, input.B, MoveAbsolute));
                if (buttons.Count != 0) Dragging = true;
                break;
            case InputKind.LeftDown:
            case InputKind.RightDown:
            case InputKind.MiddleDown:
                Send(Mouse(input.A, input.B, MoveAbsolute | MouseFlag(input.Kind)));
                buttons.Add(input.Kind);
                // Match WGC SystemRelativeTime. Only successful, granted presses count.
                Interlocked.Exchange(ref ResponseHint100ns, Stopwatch.GetElapsedTime(0).Ticks);
                break;
            case InputKind.LeftUp:
            case InputKind.RightUp:
            case InputKind.MiddleUp:
                var down = (InputKind)((byte)input.Kind - 1);
                if (!buttons.Contains(down)) return;
                Send(Mouse(input.A, input.B, MoveAbsolute | MouseFlag(input.Kind)));
                buttons.Remove(down);
                if (buttons.Count == 0) Dragging = false;
                break;
        }
        Volatile.Write(ref lastInput, Stopwatch.GetTimestamp());
    }

    public void Release()
    {
        caret.ClearClick();
        LocalCursor = false;
        Dragging = false;
        Volatile.Write(ref lastWheel, 0);
        Interlocked.Exchange(ref ResponseHint100ns, 0);
        var pending = keys.Select(key => Keyboard(key, up: true))
            .Concat(buttons.Select(button => Mouse(0, 0, MouseFlag((InputKind)((byte)button + 1)))))
            .ToArray();
        keys.Clear();
        buttons.Clear();
        if (pending.Length == 0) return;
        try
        {
            DesktopCapture.RequireInteractiveDesktop();
            _ = SendInput((uint)pending.Length, pending, Marshal.SizeOf<NativeInput>());
        }
        catch (InvalidOperationException)
        {
            // Never send input to a noninteractive or secure desktop.
        }
    }

    internal static ushort VirtualCoordinate(ushort coordinate, int displaySize, int offset, int desktopSize)
    {
        int pixel = offset + FramePointer.ToPixel(coordinate, displaySize);
        // SendInput maps a 16-bit absolute coordinate into a pixel bin.
        // Aim at its center so an edge click stays on the selected monitor.
        return (ushort)Math.Clamp((pixel * 65536L + 32768) / desktopSize, 0, 65535);
    }

    private static uint MouseFlag(InputKind input) => input switch {
        InputKind.LeftDown => 0x0002, InputKind.LeftUp => 0x0004,
        InputKind.RightDown => 0x0008, InputKind.RightUp => 0x0010,
        InputKind.MiddleDown => 0x0020, InputKind.MiddleUp => 0x0040,
        _ => 0
    };

    private static NativeInput Mouse(int x, int y, uint flags, uint data = 0) => new() {
        Type = 0, Data = new() { Mouse = new() { X = x, Y = y, Flags = flags, Data = data } }
    };

    private static NativeInput Keyboard(ushort key, bool up)
    {
        uint flags = up ? 0x0002U : 0;
        if (key is >= 0x21 and <= 0x28 or 0x2D or 0x2E or 0x6F)
            flags |= 0x0001;
        return new NativeInput {
            Type = 1, Data = new() { Keyboard = new() { VirtualKey = key, Flags = flags } }
        };
    }

    private static void Send(NativeInput input)
    {
        if (SendInput(1, new[] { input }, Marshal.SizeOf<NativeInput>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Windows blocked remote input. Control is available only on the regular, unlocked desktop.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseData Mouse;
        [FieldOffset(0)] public KeyboardData Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardData
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
}
