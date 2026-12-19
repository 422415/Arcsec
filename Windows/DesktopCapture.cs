using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace LanShare;

internal sealed class DesktopCapture : IDisposable
{
    private readonly ImageCodecInfo jpeg = ImageCodecInfo.GetImageEncoders().Single(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
    private readonly EncoderParameters quality = new(1);
    private readonly MemoryStream encoded = new();
    private Bitmap? original;
    private Bitmap? preview;

    private readonly VideoProfile profile;
    private readonly string? displayName;
    private long currentQuality;

    internal static Screen Display(string? name) =>
        (name is null ? Screen.PrimaryScreen : Screen.AllScreens.FirstOrDefault(s =>
            string.Equals(s.DeviceName, name, StringComparison.OrdinalIgnoreCase)))
        ?? throw new InvalidOperationException("The selected display is no longer available.");

    public DesktopCapture(VideoProfile profile, string? displayName = null)
    {
        this.profile = profile;
        this.displayName = displayName;
        SetQuality(profile.JpegQuality);
    }

    internal void SetQuality(long target)
    {
        if (currentQuality == target) return;
        var next = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, target);
        quality.Param[0]?.Dispose();
        quality.Param[0] = next;
        currentQuality = target;
    }

    public ReadOnlyMemory<byte> NextFrame(out FramePointer? pointer)
    {
        RequireInteractiveDesktop();
        var bounds = Display(displayName).Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0 || (long)bounds.Width * bounds.Height > 40_000_000)
            throw new InvalidOperationException("The selected display size is unsupported.");

        if (original is null || original.Size != bounds.Size)
        {
            original?.Dispose();
            preview?.Dispose();
            original = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
            double scale = Math.Min(1.0, Math.Min((double)profile.Width / bounds.Width,
                (double)profile.Height / bounds.Height));
            preview = scale < 1
                ? new Bitmap(Math.Max(1, (int)(bounds.Width * scale)),
                    Math.Max(1, (int)(bounds.Height * scale)), PixelFormat.Format24bppRgb)
                : null;
        }

        using (var graphics = Graphics.FromImage(original))
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
        RequireInteractiveDesktop();
        pointer = HostPointer.Read(bounds);

        if (preview is not null)
        {
            using var graphics = Graphics.FromImage(preview);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(original, new Rectangle(Point.Empty, preview.Size));
        }

        encoded.SetLength(0);
        (preview ?? original).Save(encoded, jpeg, quality);
        return encoded.GetBuffer().AsMemory(0, checked((int)encoded.Length));
    }

    internal static void RequireInteractiveDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001); // DESKTOP_READOBJECTS
        if (desktop == IntPtr.Zero)
            throw new InvalidOperationException("Sharing stopped because the interactive desktop is unavailable.");
        try
        {
            var name = new StringBuilder(64);
            if (!GetUserObjectInformation(desktop, 2, name, (uint)(name.Capacity * sizeof(char)), out _)
                || !string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sharing stopped because Windows switched desktops.");
        }
        finally { CloseDesktop(desktop); }
    }

    public void Dispose()
    {
        original?.Dispose();
        preview?.Dispose();
        quality.Dispose();
        encoded.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, uint length, out uint needed);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);
}
