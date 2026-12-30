using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Timer = System.Threading.Timer;

namespace Arcsec;

public enum InputKind : byte
{
    Move = 1, LeftDown, LeftUp, RightDown, RightUp, MiddleDown, MiddleUp,
    Wheel, KeyDown, KeyUp, ReleaseAll, RequestJpeg, PointerOverlay, VideoReceived, SparseVideo, AcceptHevc444, RequestH264,
    DisplayedFrame, LocalCursor, RequestStillText, AcceptLargeHevc444, AcceptMixedText, AcceptLargeMixedText,
    AcceptScroll, RequestFrameTiming, AcceptHevc420, ResumeRelay, AcceptXor12, ResumeUdp, VideoArrived,
    RetryCandidate1, RetryCandidate2, RetryCandidate3, RelayRepair, AcceptRelayWindow, RelayCache, AcceptRelayRefresh,
    AcceptPathTiming, AcceptDeliveryTiming, AcceptWaitReason, TrackCaret, AndroidVideo, AndroidTarget, AcceptActivity
}

public readonly record struct RemoteInput(InputKind Kind, ushort A = 0, ushort B = 0)
{
    public const int WireSize = 13;

    public static RemoteInput VideoReceipt(uint count) => new(InputKind.VideoReceived, (ushort)(count >> 16), (ushort)count);
    public static RemoteInput Displayed(uint count, bool refine = false) =>
        new(refine ? InputKind.RequestStillText : InputKind.DisplayedFrame, (ushort)(count >> 16), (ushort)count);

    internal uint ReceivedFrameCount => ((uint)A << 16) | B;

    public bool IsValid => Kind switch {
        >= InputKind.Move and <= InputKind.MiddleUp => true,
        InputKind.Wheel => (short)A is >= -1200 and <= 1200 && B == 0,
        InputKind.KeyDown or InputKind.KeyUp => IsSupportedKey(A) && B == 0,
        InputKind.ReleaseAll or InputKind.RequestJpeg or InputKind.PointerOverlay or InputKind.SparseVideo
            or InputKind.AcceptHevc444 or InputKind.AcceptLargeHevc444 or InputKind.AcceptMixedText or InputKind.AcceptLargeMixedText
            or InputKind.AcceptScroll or InputKind.RequestH264 or InputKind.RequestFrameTiming
            or InputKind.AcceptHevc420 or InputKind.AcceptXor12 or InputKind.AcceptRelayWindow
            or InputKind.AcceptRelayRefresh or InputKind.AcceptPathTiming or InputKind.AcceptDeliveryTiming
            or InputKind.AcceptWaitReason or InputKind.AcceptActivity => A == 0 && B == 0,
        InputKind.VideoReceived or InputKind.DisplayedFrame or InputKind.RequestStillText or InputKind.ResumeRelay
            or InputKind.ResumeUdp or InputKind.VideoArrived => ReceivedFrameCount != 0,
        InputKind.LocalCursor or InputKind.TrackCaret => A <= 1 && B == 0,
        // Maximum landscape height at 60 and 120 fps respectively.
        InputKind.AndroidVideo => A is 1080 or 1440 or 2160 && B is 0 or 720 or 1080 or 1440 or 2160 && B <= A,
        InputKind.AndroidTarget => A is 0 or 720 or 1080 or 1440 or 2160 && B is 0 or 30 or 60 or 120 && (A != 0 || B != 0),
        InputKind.RetryCandidate1 or InputKind.RetryCandidate2 or InputKind.RetryCandidate3 or InputKind.RelayRepair => true,
        InputKind.RelayCache => ReceivedFrameCount < (1u << DirectVideo.Window) && (ReceivedFrameCount & 1) == 0,
        _ => false
    };

    public static bool IsSupportedKey(ushort key) => key is
        0x08 or 0x09 or 0x0D or 0x10 or 0x11 or 0x12 or 0x1B or
        >= 0x20 and <= 0x28 or 0x2D or 0x2E or
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or
        >= 0x60 and <= 0x6F or >= 0x70 and <= 0x7A or
        >= 0xBA and <= 0xC0 or >= 0xDB and <= 0xDE or 0xE2;

    internal void Write(Span<byte> packet, ulong permission)
    {
        BinaryPrimitives.WriteUInt64BigEndian(packet, permission);
        packet[8] = (byte)Kind;
        BinaryPrimitives.WriteUInt16BigEndian(packet[9..], A);
        BinaryPrimitives.WriteUInt16BigEndian(packet[11..], B);
    }

    internal static RemoteInput Read(ReadOnlySpan<byte> packet) => new(
        (InputKind)packet[8], BinaryPrimitives.ReadUInt16BigEndian(packet[9..]),
        BinaryPrimitives.ReadUInt16BigEndian(packet[11..]));
}

public readonly record struct ControlInput(ulong Permission, RemoteInput Event);

// One local grant per session. The lock orders revocation with input application.
public sealed class InputGrant(Action<RemoteInput> apply, Action release, Action<bool>? setLocalCursor = null)
{
    private readonly object sync = new();
    private ulong permission;
    private bool revoked;
    private long lastFeedback;
    private long changedAt;
    private Timer? expiry;

    public ulong Permission { get { lock (sync) return permission; } }
    internal ulong FramePermission { get { lock (sync) return changedAt == 0 ? permission : 0; } }

    internal void UseLocalCursor(bool enabled)
    {
        lock (sync)
            if (permission != 0 && changedAt == 0 && !PauseIfStale()) setLocalCursor?.Invoke(enabled);
    }

    // The viewer may freeze while holding a key. Its own ReleaseAll then
    // cannot get here. Only a current video receipt can resume control.
    internal void AcknowledgeVideo(long sentAt)
    {
        lock (sync)
        {
            if (revoked || sentAt < changedAt) return;
            changedAt = 0;
            // TCP may deliver old receipts followed by old presses together.
            // Once paused, wait for a picture sent after the timeout.
            if (PauseIfStale() && Stopwatch.GetElapsedTime(lastFeedback, sentAt) < PreviewFreshness.MaximumAge)
                return;
            lastFeedback = Stopwatch.GetTimestamp();
            if (permission != 0) WatchFeedback();
        }
    }

    private void WatchFeedback()
    {
        expiry ??= new Timer(_ => {
            lock (sync)
                if (expiry is not null && !PauseIfStale()) WatchFeedback();
        });
        var left = PreviewFreshness.MaximumAge - Stopwatch.GetElapsedTime(lastFeedback);
        expiry.Change(Math.Max(1, (int)Math.Ceiling(left.TotalMilliseconds)), Timeout.Infinite);
    }

    private bool PauseIfStale()
    {
        // Earlier viewers can have no video receipt support.
        if (lastFeedback == 0 || Stopwatch.GetElapsedTime(lastFeedback) < PreviewFreshness.MaximumAge)
            return false;
        if (expiry is not null)
        {
            expiry.Dispose();
            expiry = null;
            release();
        }
        return true;
    }

    private void NewPermission()
    {
        ulong previous = permission;
        Span<byte> bytes = stackalloc byte[8];
        do {
            RandomNumberGenerator.Fill(bytes);
            permission = BinaryPrimitives.ReadUInt64BigEndian(bytes);
        } while (permission == 0 || permission == previous);
    }

    // Called by the capture thread before sending the new geometry. A click
    // queued for the old picture must never act on the resized desktop.
    public void DisplayChanged()
    {
        lock (sync)
        {
            if (revoked) return;
            changedAt = Stopwatch.GetTimestamp();
            expiry?.Dispose();
            expiry = null;
            lastFeedback = 0;
            if (permission == 0) return;
            NewPermission();
            release();
        }
    }

    public void Allow()
    {
        lock (sync)
        {
            if (revoked || permission != 0) return;
            NewPermission();
            if (lastFeedback != 0 && !PauseIfStale()) WatchFeedback();
        }
    }

    public void Revoke()
    {
        lock (sync)
        {
            if (revoked) return;
            revoked = true;
            expiry?.Dispose();
            expiry = null;
            if (permission == 0) return;
            permission = 0;
            release();
        }
    }

    internal void Receive(ulong receivedPermission, RemoteInput input)
    {
        lock (sync)
        {
            if (permission == 0 || permission != receivedPermission || changedAt != 0)
                return;
            if (!input.IsValid)
                throw new InvalidDataException("The viewer sent an unsupported input event.");
            if (input.Kind == InputKind.ReleaseAll)
                release();
            else if (!PauseIfStale())
                apply(input);
        }
    }
}

public sealed record VideoProfile(string Name, int Width, int Height, int FramesPerSecond, long JpegQuality, bool UseGpu = false)
{
    public bool Hevc444 { get; init; }
    public bool MixedText { get; init; }
    public bool Scroll { get; init; }
    public int Bitrate { get; init; } = VideoAdaptation.InitialBitrateMbps * 1_000_000;
    public const int StandardGpuFrameRate = 60;

    public static IReadOnlyList<VideoProfile> Choices { get; } = Array.AsReadOnly(new[] {
        new VideoProfile("Low bandwidth · 720p / 10 fps", 1280, 720, 10, 65),
        new VideoProfile("Balanced · 900p / 15 fps", 1600, 900, 15, 82),
        new VideoProfile("Sharp · 1080p / 20 fps", 1920, 1080, 20, 88),
        new VideoProfile("GPU H.264 · 1080p / 30 fps", 1920, 1080, 30, 88, UseGpu: true),
        new VideoProfile("GPU H.264 · 1080p / 60 fps", 1920, 1080, StandardGpuFrameRate, 88, UseGpu: true),
        new VideoProfile("GPU H.264 · 1080p / 120 fps", 1920, 1080, Session.MaximumFramesPerSecond, 88, UseGpu: true),
        new VideoProfile("HEVC 4:4:4 · Desktop text · 1080p / 60 fps", 1920, 1080, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true },
        new VideoProfile("HEVC 4:4:4 · Desktop text · 1080p / 120 fps", 1920, 1080, Session.MaximumFramesPerSecond, 88, UseGpu: true) { Hevc444 = true, Bitrate = 32_000_000 },
        new VideoProfile("HEVC 4:4:4 · Desktop text · 1440p / 60 fps", 2560, 1440, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true, Bitrate = 24_000_000 },
        new VideoProfile("HEVC 4:4:4 · Desktop text · 1440p / 120 fps", 2560, 1440, Session.MaximumFramesPerSecond, 88, UseGpu: true) { Hevc444 = true, Bitrate = 36_000_000 },
        new VideoProfile("HEVC 4:4:4 · Desktop text · 4K / 60 fps", Session.MaximumHevcWidth, Session.MaximumHevcHeight, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true, Bitrate = 36_000_000 },
        new VideoProfile("HEVC 4:4:4 · Desktop text · 4K / 120 fps", Session.MaximumHevcWidth, Session.MaximumHevcHeight, Session.MaximumFramesPerSecond, 88, UseGpu: true) { Hevc444 = true, Bitrate = 72_000_000 },
        new VideoProfile("HEVC 4:4:4 · Text beside video · 1080p / 60 fps", 1920, 1080, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true, MixedText = true },
        new VideoProfile("HEVC 4:4:4 · Text beside video · 1440p / 60 fps", 2560, 1440, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true, MixedText = true, Bitrate = 24_000_000 },
        new VideoProfile("HEVC 4:4:4 · Text beside video · 4K / 60 fps", 3840, 2160, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true, MixedText = true, Bitrate = 36_000_000 },
        new VideoProfile("Fast scrolling · 4K / 60 fps", 3840, 2160, StandardGpuFrameRate, 88, UseGpu: true) { Hevc444 = true, Scroll = true, Bitrate = 36_000_000 },
        new VideoProfile("Fast scrolling · 4K / 120 fps", 3840, 2160, Session.MaximumFramesPerSecond, 88, UseGpu: true) { Hevc444 = true, Scroll = true, Bitrate = 72_000_000 }
    });

    public static IReadOnlyList<VideoProfile> AndroidChoices { get; } =
        (from height in new[] { 720, 1080, 1440, 2160 }
         from fps in new[] { 30, 60, 120 }
         let resolution = height == 2160 ? "4K" : $"{height}p"
         select new VideoProfile($"{resolution} at {fps} fps", height * 16 / 9, height, fps, 88, UseGpu: true)
         {
             Bitrate = height switch { 2160 => 36_000_000, 1440 => 24_000_000, 720 => 8_000_000,
                 _ => VideoAdaptation.InitialBitrateMbps * 1_000_000 }
         }).ToArray();

    public VideoProfile ForAndroid(int height60, int height120, int targetHeight = 0, int targetFps = 0,
        bool limitToProfile = false)
    {
        if (!UseGpu) return this;
        // A separate Android profile on the PC is a ceiling. Windows quality alone
        // is only the default for a phone that leaves one or both choices unset.
        int height = targetHeight == 0 ? Height : targetHeight;
        int fps = targetFps == 0 ? FramesPerSecond : targetFps;
        height = Math.Min(height, limitToProfile ? Math.Min(Height, height60) : height60);
        if (limitToProfile) fps = Math.Min(fps, FramesPerSecond);
        if (height > height120) fps = Math.Min(fps, StandardGpuFrameRate);
        if (targetHeight != 0 || targetFps != 0)
            return AndroidChoices.Single(p => p.Height == height && p.FramesPerSecond == fps);
        return this with { Width = height * 16 / 9, Height = height, FramesPerSecond = fps,
            Hevc444 = false, MixedText = false, Scroll = false, Bitrate = EncoderBitrate(false, fps) };
    }

    public static VideoProfile Desktop(int width, int height)
    {
        var profiles = Choices.Where(p => p.Hevc444 && !p.MixedText && !p.Scroll && p.FramesPerSecond == StandardGpuFrameRate);
        return profiles.FirstOrDefault(p => width <= p.Width && height <= p.Height) ?? profiles.Last();
    }

    // Reserve the larger per-second budget for the negotiated 4K120 stream.
    // The same profile can start in H.264 or fall back to a smaller stream.
    public int EncoderBitrate(bool largeHevc, int encoderRate) =>
        largeHevc && encoderRate == FramesPerSecond ? Bitrate
            : Math.Min(Bitrate, VideoAdaptation.MaximumBitrateMbps * 1_000_000);

    public override string ToString() => Name;
}
