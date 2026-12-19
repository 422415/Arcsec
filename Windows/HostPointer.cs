using System.Runtime.InteropServices;

namespace LanShare;

internal static class HostPointer
{
    internal static FramePointer? Read(Rectangle display)
    {
        var info = new CursorInfo { Size = (uint)Marshal.SizeOf<CursorInfo>() };
        const uint showing = 1, suppressed = 2;
        if (!GetCursorInfo(ref info) || (info.Flags & (showing | suppressed)) != showing
            || !display.Contains(info.ScreenPosition))
            return null;
        return new FramePointer(FramePointer.Normalize(info.ScreenPosition.X - display.Left, display.Width),
            FramePointer.Normalize(info.ScreenPosition.Y - display.Top, display.Height));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public uint Size, Flags;
        public nint Handle;
        public Point ScreenPosition;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);
}
