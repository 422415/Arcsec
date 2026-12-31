using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace Arcsec;

internal sealed class HostCaret
{
    private sealed record Sample(nint Focus, long Started, Point Position);
    private sealed record Click(nint ActiveTarget, long Started);
    private volatile Click? click;
    private volatile Sample? latest;
    private Task? query;
    private long started;

    internal void BeforeLeftDown(Point point)
    {
        // Hit-test before SendInput can activate the window. A taskbar click
        // can also restore a focused edit in an entirely different window.
        const uint GA_ROOT = 2;
        nint active = GetForegroundWindow();
        nint target = GetAncestor(WindowFromPoint(point), GA_ROOT);
        click = new Click(target == active ? active : 0, Stopwatch.GetTimestamp());
    }

    internal void ClearClick() => click = null;

    // Sample only when wheel input coincides with very few desktop updates.
    // Report routing clues without sending window handles, titles or text.
    internal static byte WheelTarget()
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref info)) return 0;
        if (info.Capture != 0) return 3;
        const uint GA_ROOT = 2;
        nint root = GetAncestor(WindowFromPoint(Cursor.Position), GA_ROOT);
        return root == 0 ? (byte)0 : root == info.Active ? (byte)1 : (byte)2;
    }

    internal FramePointer? Read(Rectangle display)
    {
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref info) || info.Focus == 0) return null;

        // During Android's 850 ms tap check, a restored caret is not evidence
        // that the user tapped a field. The next click or keystroke takes over.
        var tap = click;
        if (tap is not null && (tap.ActiveTarget == 0 || tap.ActiveTarget != info.Active)
            && Stopwatch.GetElapsedTime(tap.Started).TotalMilliseconds < 850) return null;

        Point? position = NativePosition(info) ?? AccessiblePosition(info.Focus);
        if (position is not { } point || !display.Contains(point)) return null;
        return new FramePointer(FramePointer.Normalize(point.X - display.Left, display.Width),
            FramePointer.Normalize(point.Y - display.Top, display.Height));
    }

    private static Point? NativePosition(GuiThreadInfo info)
    {
        // rcCaret uses the owning window's logical client coordinates, even
        // when the capture process is per-monitor DPI aware. Ignore blink phase.
        if (info.Caret == 0 || info.Bottom <= info.Top) return null;
        var point = new Point(info.Left, info.Top + (info.Bottom - info.Top) / 2);
        nint previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(info.Caret));
        if (previous == 0) return null;
        try
        {
            return ClientToScreen(info.Caret, ref point) && LogicalToPhysicalPointForPerMonitorDPI(info.Caret, ref point)
                ? point : null;
        }
        finally { SetThreadDpiAwarenessContext(previous); }
    }

    private Point? AccessiblePosition(nint focus)
    {
        // Browser and custom controls can expose only UI Automation ranges.
        // A slow provider must never block capture or build a backlog of queries.
        if (query is null || (query.IsCompleted && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 75))
        {
            long now = started = Stopwatch.GetTimestamp();
            query = Task.Run(() => latest = FocusedPosition() is { } p ? new Sample(focus, now, p) : null);
        }
        var sample = latest;
        return sample?.Focus == focus && Stopwatch.GetElapsedTime(sample.Started).TotalMilliseconds < 350
            ? sample.Position : null;
    }

    private static Point? FocusedPosition()
    {
        try
        {
            var element = AutomationElement.FocusedElement;
            if (element is null || element.Current.IsOffscreen) return null;
            var type = element.Current.ControlType;
            if (type != ControlType.Edit && type != ControlType.Document) return null;
            var bounds = element.Current.BoundingRectangle;
            if (bounds.IsEmpty) return null;
            if (!element.Current.IsPassword && element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)
                && ((TextPattern)pattern).GetSelection() is [var range])
            {
                // An insertion point has no area. Measure just the neighboring
                // character, using its trailing edge at the end of the document.
                range.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
                bool end = range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) == 0;
                if (end) range.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1);
                if (range.GetBoundingRectangles() is [var rect, ..] && rect.Height > 0 && rect.IntersectsWith(bounds))
                    return new Point((int)(end ? rect.Right : rect.Left), (int)(rect.Top + rect.Height / 2));
            }
            // Empty and protected edits may only expose the box itself.
            if (type == ControlType.Edit && bounds.Height > 0 && bounds.Width > 0)
                return new Point((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException
            or COMException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // The focused control may close or stop exposing a range during Tab.
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")]
    private static extern nint GetWindowDpiAwarenessContext(nint window);
    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")]
    private static extern bool LogicalToPhysicalPointForPerMonitorDPI(nint window, ref Point point);
}
