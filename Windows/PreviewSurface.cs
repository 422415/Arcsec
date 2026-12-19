using System.ComponentModel;
using System.Diagnostics;

namespace LanShare;

internal sealed class PreviewSurface : PictureBox
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal ulong Permission
    {
        get => permission;
        set
        {
            permission = value;
            RefreshLocalCursor();
        }
    }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<ControlInput>? Send { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action? EndFocus { get; set; }
    private const int MoveIntervalMs = 8;
    // Leave time for the host to move the window before the next 120 Hz frame.
    // At 6 ms per packet, drags and scrolls leave room under 256/s for
    // 40 video receipts per second at 120 fps and keys.
    private const int ActivePacketMs = 6;
    private readonly System.Windows.Forms.Timer moveTimer = new() { Interval = MoveIntervalMs };
    private readonly System.Windows.Forms.Timer cursorExit = new() { Interval = 60 };
    private ControlInput? pendingMove;
    private RemoteInput wheelPosition;
    private int wheelDelta;
    private long nextMove;
    private PreviewUpdate? current;
    private bool directPreview;
    private MouseButtons heldButtons;
    private PreviewFreshness? freshness;
    private uint bitmapRevision;
    private bool pendingPaint;
    private ulong permission;
    private bool instantCursor, localCursor, cursorRequested;

    private bool CanSend => Permission != 0 && freshness?.IsFresh == true;

    internal bool UsesLocalCursor => Volatile.Read(ref localCursor);
    internal Size PictureSize => Image?.Size ?? current?.DirectSize ?? Size.Empty;

    internal void SetFreshness(PreviewFreshness? session)
    {
        pendingPaint = false;
        bitmapRevision = 0;
        freshness = session;
        RefreshLocalCursor();
    }

    internal void SetInstantCursor(bool enabled)
    {
        instantCursor = enabled;
        RefreshLocalCursor();
    }

    internal void RefreshLocalCursor() => UpdateLocalCursor();

    private void UpdateLocalCursor(Point? point = null) =>
        SetLocalCursor(instantCursor && CanSend && Focused && ImageBounds() is { } area
            && area.Contains(point ?? PointToClient(Cursor.Position)));

    private void SetLocalCursor(bool active)
    {
        // A rapid series of enter/leave events at the picture edge must
        // not spend the entire input budget on pointer preferences.
        if (active || !CanSend || !Focused || !instantCursor) RequestCursor(active);
        else if (cursorRequested) cursorExit.Start();
        if (localCursor == active) return;
        Volatile.Write(ref localCursor, active);
        if (!directPreview) Invalidate();
    }

    private void RequestCursor(bool active)
    {
        cursorExit.Stop();
        if (cursorRequested == active) return;
        cursorRequested = active;
        // This is a video preference. A zero grant lets older hosts ignore it.
        Send?.Invoke(new ControlInput(0, new RemoteInput(InputKind.LocalCursor, active ? (ushort)1 : (ushort)0)));
    }

    internal void ResetMouseCapture()
    {
        ClearMove();
        // ReleaseAll restores the host cursor. Renegotiate if the focused
        // viewer still wants a local cursor after a UI stall.
        cursorExit.Stop();
        cursorRequested = false;
        heldButtons = MouseButtons.None;
        if (Capture) Capture = false;
    }

    public PreviewSurface()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = false;
        moveTimer.Tick += (_, _) => {
            // A timer tick can arrive early. Don't borrow a second packet
            // during a drag and then stall while the next move catches up.
            if (wheelDelta != 0 || heldButtons != MouseButtons.None) ScheduleMove();
            else FlushMove();
        };
        cursorExit.Tick += (_, _) => RequestCursor(localCursor);
    }

    internal nint BeginDirectPreview()
    {
        pendingPaint = false;
        bitmapRevision = 0;
        Refresh();
        directPreview = true;
        return Handle;
    }

    internal void ShowFrame(PreviewUpdate? frame)
    {
        pendingPaint = frame?.Image != null;
        bitmapRevision = frame?.Revision ?? 0;
        bool wasDirect = directPreview;
        directPreview = frame is { DirectSize.IsEmpty: false };
        var previous = current;
        current = frame;
        if (Image != frame?.Image) Image = frame?.Image;
        previous?.Dispose();
        RefreshLocalCursor();
        if (wasDirect && !directPreview) Invalidate();
    }

    private bool BitmapVisible => !directPreview && Image != null && Visible && ClientSize.Width > 0
        && ClientSize.Height > 0 && FindForm()?.WindowState != FormWindowState.Minimized;

    internal void ConfirmBitmap(uint revision, ReadOnlySpan<byte> detail = default)
    {
        if (revision == 0 || pendingPaint || bitmapRevision != revision || !BitmapVisible || freshness?.IsFresh != true) return;
        if (!detail.IsEmpty && PictureSize == ClientSize)
        {
            current!.Refine(detail);
            Invalidate();
        }
        freshness.MarkDisplayed();
        Send?.Invoke(new ControlInput(0, RemoteInput.Displayed(revision)));
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!directPreview) base.OnPaintBackground(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (directPreview) return;
        if (current?.DrawNativeSize(e.Graphics, ClientSize) != true)
            base.OnPaint(e);
        // Repainting a stale bitmap must never renew control. Only a new
        // picture or a confirmation of this exact painted revision can.
        if (pendingPaint && BitmapVisible)
        {
            pendingPaint = false;
            freshness?.MarkDisplayed();
            if (bitmapRevision != 0)
            {
                Send?.Invoke(new ControlInput(0, RemoteInput.Displayed(bitmapRevision)));
                if (current?.CanRefine == true && PictureSize == ClientSize)
                    Send?.Invoke(new ControlInput(0, RemoteInput.Displayed(bitmapRevision, refine: true)));
            }
        }
        if (localCursor || current?.Pointer is not { } pointer || ImageBounds() is not { } area)
            return;

        var hotspot = new Point(area.Left + FramePointer.ToPixel(pointer.X, area.Width),
            area.Top + FramePointer.ToPixel(pointer.Y, area.Height));
        var arrow = Cursors.Arrow;
        var state = e.Graphics.Save();
        try
        {
            e.Graphics.IntersectClip(area);
            arrow.Draw(e.Graphics, new Rectangle(hotspot - new Size(arrow.HotSpot), arrow.Size));
        }
        finally { e.Graphics.Restore(state); }
    }

    protected override bool IsInputKey(Keys keyData) =>
        (Focused && Permission != 0) || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Permission != 0)
        {
            var key = (ushort)e.KeyCode;
            if (e.KeyCode == Keys.F12)
                EndFocus?.Invoke();
            else if (CanSend && RemoteInput.IsSupportedKey(key))
            {
                if (IsModifier(e.KeyCode)) FinishScroll();
                Publish(new RemoteInput(InputKind.KeyDown, key));
            }
            e.Handled = e.SuppressKeyPress = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (Permission != 0 && RemoteInput.IsSupportedKey((ushort)e.KeyCode))
        {
            if (CanSend)
            {
                if (IsModifier(e.KeyCode)) FinishScroll();
                Publish(new RemoteInput(InputKind.KeyUp, (ushort)e.KeyCode));
            }
            else
                ReleaseInput();
            e.Handled = true;
        }
        base.OnKeyUp(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        SetLocalCursor(false);
        ResetMouseCapture();
        ReleaseInput();
        base.OnLostFocus(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        RefreshLocalCursor();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        RefreshLocalCursor();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        SetLocalCursor(false);
        base.OnMouseLeave(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        RefreshLocalCursor();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        UpdateLocalCursor(e.Location);
        if (CanSend && Focused && Map(e.Location, clamp: Capture, out var x, out var y))
        {
            pendingMove = new ControlInput(Permission, new RemoteInput(InputKind.Move, x, y));
            // A scroll already owns the timer. Let its next wheel sample
            // supply the position before sending a separate trailing move.
            if (wheelDelta == 0) ScheduleMove();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (CanSend && ButtonKind(e.Button) is { } kind && Map(e.Location, false, out var x, out var y))
        {
            FinishScroll();
            ClearMove();
            Focus();
            heldButtons |= e.Button;
            Capture = true;
            Publish(new RemoteInput(kind, x, y));
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if ((heldButtons & e.Button) != 0)
        {
            FinishScroll();
            ClearMove();
            heldButtons &= ~e.Button;
            if (CanSend && ButtonKind(e.Button) is { } down && Map(e.Location, true, out var x, out var y))
                Publish(new RemoteInput((InputKind)((byte)down + 1), x, y));
            else
                ReleaseInput();
            if (heldButtons == MouseButtons.None) Capture = false;
        }
        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture && heldButtons != MouseButtons.None)
        {
            heldButtons = MouseButtons.None;
            ClearMove();
            ReleaseInput();
        }
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (CanSend && Focused && e.Delta != 0 && Map(e.Location, false, out var x, out var y))
        {
            // Keep the last scroll position separate from any later pointer
            // motion. Never combine opposite directions or cross a modifier.
            int delta = Math.Clamp(e.Delta, -1200, 1200);
            if (wheelDelta * delta < 0 || Math.Abs(wheelDelta + delta) > 1200)
                FinishScroll();
            wheelPosition = new RemoteInput(InputKind.Move, x, y);
            wheelDelta += delta;
            pendingMove = new ControlInput(Permission, wheelPosition);
            ScheduleMove();
        }
        base.OnMouseWheel(e);
    }

    private void ScheduleMove()
    {
        // Let one point catch up after a delayed paint. FlushMove still
        // charges both intervals against the packet budget.
        int earlyMs = wheelDelta != 0 || heldButtons != MouseButtons.None ? ActivePacketMs : 1;
        if (Stopwatch.GetTimestamp() >= nextMove - Stopwatch.Frequency * earlyMs / 1000)
            FlushMove();
        else
            moveTimer.Start();
    }

    // Modifiers change the meaning of a wheel message. Flushing it for
    // ordinary keystrokes instead can inject two scrolls back to back.
    private static bool IsModifier(Keys key) => key is Keys.ControlKey or Keys.ShiftKey or Keys.Menu;

    private void FinishScroll()
    {
        if (wheelDelta == 0) return;
        nextMove = 0;
        FlushMove();
    }

    private void FlushMove()
    {
        var item = pendingMove;
        int delta = wheelDelta;
        ClearMove();
        if (CanSend && item is { } move && move.Permission == Permission && Focused)
        {
            bool sendMove = delta == 0 || move.Event != wheelPosition;
            int interval = delta != 0 ? ActivePacketMs * (sendMove ? 3 : 2) :
                heldButtons != MouseButtons.None ? ActivePacketMs : MoveIntervalMs;
            nextMove = Math.Max(nextMove, Stopwatch.GetTimestamp()) + Stopwatch.Frequency * interval / 1000;
            if (delta != 0)
            {
                Publish(wheelPosition);
                Publish(new RemoteInput(InputKind.Wheel, unchecked((ushort)(short)delta)));
            }
            if (sendMove) Send?.Invoke(move);
        }
    }

    private void ClearMove()
    {
        moveTimer.Stop();
        pendingMove = null;
        wheelDelta = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearMove();
            moveTimer.Dispose();
            cursorExit.Dispose();
            if (current != null)
            {
                Image = null;
                current.Dispose();
                current = null;
            }
        }
        base.Dispose(disposing);
    }

    private void ReleaseInput()
    {
        RequestCursor(false);
        if (Permission != 0)
            Send?.Invoke(new ControlInput(Permission, new RemoteInput(InputKind.ReleaseAll)));
    }

    private void Publish(RemoteInput input)
    {
        if (CanSend)
            Send?.Invoke(new ControlInput(Permission, input));
    }

    private bool Map(Point point, bool clamp, out ushort x, out ushort y)
    {
        x = y = 0;
        if (ImageBounds() is not { } area || (!clamp && !area.Contains(point)))
            return false;
        x = FramePointer.Normalize(point.X - area.Left, area.Width);
        y = FramePointer.Normalize(point.Y - area.Top, area.Height);
        return true;
    }

    private Rectangle? ImageBounds()
    {
        var source = PictureSize;
        if (source.IsEmpty || ClientSize.Width == 0 || ClientSize.Height == 0)
            return null;
        var scale = Math.Min((float)ClientSize.Width / source.Width, (float)ClientSize.Height / source.Height);
        var width = Math.Max(1, (int)(source.Width * scale));
        var height = Math.Max(1, (int)(source.Height * scale));
        return new Rectangle((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
    }

    private static InputKind? ButtonKind(MouseButtons button) => button switch {
        MouseButtons.Left => InputKind.LeftDown, MouseButtons.Right => InputKind.RightDown,
        MouseButtons.Middle => InputKind.MiddleDown, _ => null
    };
}
