using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Arcsec;

internal sealed class NativeVideoException : InvalidOperationException
{
    public NativeVideoException(int result, string message) : base(message) => HResult = result;
}

internal static class NativeVideo
{
    private const string Library = "ArcsecGpu.dll";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int LanCanCreateTemporaryDisplay();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int LanCreateTemporaryDisplay(int width, int height, int fps,
        System.Text.StringBuilder name, int capacity, out nint handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanCloseTemporaryDisplay(nint handle);

    internal static bool CanCreateTemporaryDisplay()
    {
        try { return LanCanCreateTemporaryDisplay() != 0; }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return false; }
    }

    static NativeVideo()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeVideo).Assembly, (name, _, _) =>
            name == Library ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, Library)) : 0);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int LanOpenVideoEncoder(string? display, int fps, int bitrate, int windowsCapture, int codec,
        int maxWidth, int maxHeight, ref nint device, out nint encoder, out int stage);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanResizeInternetHevc(nint encoder, int fps, int bitrate, int reduced);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint LanFrameTiming(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong LanTakeSourceCounts(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanCreateHevc444Decoder(out nint decoder);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LanIsIndirectDisplay(string? display);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int LanGetSoleDisplayTarget(string? display, out long adapter, out uint targetId);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern SafeFileHandle LanBeginDisplayRequest();
    internal static bool IsIndirectDisplay(string? display)
    {
        try { return LanIsIndirectDisplay(display) != 0; }
        catch (EntryPointNotFoundException) { return false; } // Older native library.
    }
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void LanWaitForGraphicsCapture(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanWaitForScrollFrame(nint encoder, int fps);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanSubmitScrollFrame(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void LanWaitForInteractiveFrame(nint encoder, ref long press100ns);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanConfirmUnchanged(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanCopyStillPixels(nint encoder, [Out] byte[] pixels, int capacity, out int width);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanMaskStillText([In, Out] byte[] pixels, int bytes, int width);
    // A 30 x 135 change map and up to 128 new 64 x 8 BGRA tiles.
    internal const int MixedTextBytes = 30 * 135 + 128 * 64 * 8 * 4;
    internal const int ScrollBytes = Session.MaximumHevcWidth * Session.MaximumHevcHeight / 128 + 768 * 512;
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanSupportsScroll(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanPrepareScroll(nint encoder, [Out] byte[] data, int capacity, out int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanScrollWithoutRefresh(nint encoder, [Out] byte[] data, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void LanCommitScroll(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanReplayScroll(nint decoder, [In] byte[] data, int length,
        [Out] byte[] pixels, int capacity, nint window, int x, int y, int lowLatency, out PreviewSample sample);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanReadMixedText(nint encoder, [Out] byte[] data, int capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanLoadMixedText(nint decoder, byte[] data, int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanShowStillText(nint decoder, nint window, byte[] pixels, int bytes, int width, int height);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanCaptureCursor(nint encoder, int enabled);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanEncodeFrameWithBudget(nint encoder, [Out] byte[] bytes, int capacity,
        int budgetMs, out int length, out int separatePointer);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void LanDestroyEncoder(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanSetEncoderBitrate(nint encoder, int bitrate);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanRequestKeyFrame(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanStageInternetFrame(nint encoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanCreateDecoder(out nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanDecoderSupportsSparseVideo(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanDecoderHasCurrentPicture(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanDecodeFrame(nint decoder, [In] byte[] encoded, int length,
        [Out] byte[] pixels, int capacity, out int width, out int height);
    [StructLayout(LayoutKind.Sequential)]
    internal struct PreviewSample
    {
        public int Width, Height, Mode, PresentationError;
        public double SubmitMilliseconds;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanDecodeFrameToWindow(nint decoder, [In] byte[] encoded, int length,
        [Out] byte[] pixels, int capacity, nint window, int pointerX, int pointerY, out PreviewSample sample);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int LanDecodeFrameToWindowWithOptions(nint decoder, [In] byte[] encoded, int length,
        [Out] byte[] pixels, int capacity, nint window, int pointerX, int pointerY, uint lowLatency, out PreviewSample sample);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void LanDestroyDecoder(nint decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint LanRetireDecoder(nint decoder);

    internal static void Check(int result, string? stage = null)
    {
        if (result < 0)
        {
            var action = stage is null ? "Windows video" : $"Windows video during {stage}";
            throw new NativeVideoException(result, $"{action} returned 0x{result:X8}.");
        }
    }

    internal static string EncoderStage(int stage) => stage switch {
        1 => "COM startup",
        2 => "Media Foundation startup",
        3 => "display selection",
        4 => "Direct3D device creation",
        5 => "desktop capture setup",
        6 => "GPU color conversion setup",
        7 => "hardware encoder discovery",
        8 => "hardware encoder activation",
        9 => "asynchronous encoder unlock",
        10 => "encoder stream discovery",
        11 => "encoder GPU binding",
        12 => "H.264 output negotiation",
        13 => "NV12 input negotiation",
        14 => "encoder start",
        _ => "encoder setup"
    };

    internal static bool CanFallBack(Exception error) => error is InvalidOperationException or DllNotFoundException
        or EntryPointNotFoundException or BadImageFormatException;
}

// One slot per host listener or viewer window. Only the device can survive a session.
internal sealed class VideoDevice : IDisposable
{
    private readonly Lock gate = new();
    private nint idle;
    private System.Threading.Timer? expiry;
    private bool closed;
    internal nint Take() => Interlocked.Exchange(ref idle, 0);

    internal void Park(nint device)
    {
        lock (gate)
        {
            if (!closed)
            {
                device = Interlocked.Exchange(ref idle, device);
                expiry ??= new System.Threading.Timer(_ => Release());
                expiry.Change(10_000, Timeout.Infinite);
            }
        }
        if (device != 0) Marshal.Release(device);
    }

    internal void Release()
    {
        var device = Take();
        if (device != 0) Marshal.Release(device);
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            expiry?.Dispose();
        }
        Release();
    }
}

internal sealed class HostVideo(VideoProfile profile, bool adaptive, Action<string> report, CancellationToken stop,
    string? displayName = null, WindowsInput? input = null, InputGrant? grant = null, VideoDevice? devices = null,
    bool internet = false) : IDisposable
{
    private VideoAdaptation? adaptation = adaptive ? new(profile, internet) : null;
    private int encoderRate = profile.FramesPerSecond;
    private long firstGpuAttempt;
    private byte[]? compressed;
    private byte[]? stillPixels, stillPacket;
    private byte[]? mixedPixels, mixedPacket;
    private bool acceptsMixedText;
    private bool acceptsScroll;
    private byte[]? scrollData;
    private nint encoder;
    private nint activeDevice;
    private DesktopCapture? jpeg;
    private bool restartedAfterDisplayChange, sentGpuFrame, triedOtherCapture;
    private bool? preferWindowsCapture;
    private double appliedBitrate = internet && adaptive ? VideoAdaptation.InternetStartupMbps : profile.Bitrate / 1_000_000;
    private double encoderMbps;
    private string? lastStatus, fallback, reducedRateReason;
    private int forceJpeg;
    private bool acceptsSparseVideo, useHevc, hevcFailed;
    private bool useMain420, main420Failed, reducedResolution;
    private sealed record AndroidSelection(VideoProfile Profile, bool Adaptive);
    private AndroidSelection? pendingAndroid;
    private bool android;
    private bool localVideo;
    private VideoAdaptation? localBudget;
    private volatile bool viewerMain420;
    private volatile bool viewerHevc, viewerLargeHevc;
    private bool WantsHevc => profile.Hevc444 && viewerHevc && !hevcFailed;
    private string? DisplayName => input?.DisplayName ?? displayName;
    private int wakePictures;
    private bool WaitsForSource() => CanConfirmDesktop() && (wakePictures > 0 || FrameRate() == encoderRate);
    private bool CanConfirmDesktop() => useHevc == WantsHevc && encoderRate is 60 or 120 && encoder != 0 && sentGpuFrame
        && acceptsSparseVideo
        && preferWindowsCapture.HasValue && preferWindowsCapture.Value != triedOtherCapture
        && jpeg is null && Volatile.Read(ref forceJpeg) == 0;
    private long lastGpu;
    private bool cursorHidden, cursorSwitchUnavailable;
    private bool HideCursor => !cursorSwitchUnavailable && input?.LocalCursor == true;

    private bool HighRateCapture => android && useMain420 && profile.Width > Session.MaximumWidth &&
        !reducedResolution && FrameRate() == 120;

    public bool WaitForSource()
    {
        // A repeat can consume a whole 30/60 fps timer slot. Once the
        // last real picture is old enough, let WGC wake the next swipe
        // immediately. A successful submission goes back on the cap timer.
        int rate = FrameRate();
        bool resumeSwipe = SkippedIdle && input?.Scrolling == true &&
            (rate == encoderRate || (internet && encoderRate == 120 && profile.Height == 2160 &&
                rate is 30 or 60 && Stopwatch.GetElapsedTime(lastGpu).TotalMilliseconds >= 1000.0 / rate));
        // Wake on the first real change, even before the first wheel event
        // or after the app continues scrolling past the input tail.
        if (android && useMain420 && encoder != 0 && sentGpuFrame && encoderRate is 60 or 120 &&
            (HighRateCapture || resumeSwipe))
        {
            stop.ThrowIfCancellationRequested();
            return NativeVideo.LanWaitForScrollFrame(encoder, encoderRate) != 0;
        }
        if (!WaitsForSource()) return false;
        stop.ThrowIfCancellationRequested();
        // During a drag the moving region can fall between the sampled
        // rows. Keep the capture grid until release instead of advancing
        // it repeatedly on an apparently stationary background.
        if (input is not null && !input.Dragging)
            NativeVideo.LanWaitForInteractiveFrame(encoder, ref input.ResponseHint100ns);
        else
            NativeVideo.LanWaitForGraphicsCapture(encoder);
        return true;
    }

    private bool RefreshDisplay()
    {
        if (grant is null || input?.RefreshDisplay(grant) != true) return false;
        // Discard queued output and confirmations for the old desktop.
        DisposeEncoder();
        restartedAfterDisplayChange = sentGpuFrame = false;
        firstGpuAttempt = lastGpu = 0;
        return true;
    }

    public bool ConfirmUnchanged()
    {
        // Send the first response immediately. Comparing the desktop with
        // the cached picture is only useful while the user is idle.
        // A displayed receipt already follows a settled presentation. Another
        // 60 ms host delay would reject it on continuously repeated captures.
        if (!CanConfirmDesktop() || input?.RecentlyActive == true || HideCursor != cursorHidden || RefreshDisplay()) return false;
        DesktopCapture.RequireInteractiveDesktop();
        if (NativeVideo.LanConfirmUnchanged(encoder) == 0) return false;
        // A key can wake the compositor one picture before the app paints.
        // Keep WGC pacing for that pair, then resume any reduced send rate.
        wakePictures = 2;
        stop.ThrowIfCancellationRequested();
        DesktopCapture.RequireInteractiveDesktop();
        lastGpu = Stopwatch.GetTimestamp();
        return true;
    }

    public void RequestJpeg() => Interlocked.Exchange(ref forceJpeg, 1);

    // Called on the capture thread. Hardware that declines a refresh keeps
    // its normal reference chain and the viewer continues repairing it.
    private int stagedResult;
    public void SubmitScrollFrame()
    {
        if (!HighRateCapture || input?.Scrolling != true || encoder == 0 || stagedResult < 0 || stop.IsCancellationRequested) return;
        DesktopCapture.RequireInteractiveDesktop();
        stagedResult = NativeVideo.LanSubmitScrollFrame(encoder);
    }

    public void StageLatest()
    {
        if (!internet || encoder == 0 || useHevc || stagedResult < 0) return;
        DesktopCapture.RequireInteractiveDesktop();
        stagedResult = NativeVideo.LanStageInternetFrame(encoder);
    }

    public void RequestKeyFrame()
    {
        if ((internet || android) && encoder != 0 && !useHevc) NativeVideo.LanRequestKeyFrame(encoder);
    }

    public Task<ReadOnlyMemory<byte>> StillText()
    {
        if (!WaitsForSource() || input?.RecentlyActive == true) return Task.FromResult(ReadOnlyMemory<byte>.Empty);
        var pixels = stillPixels ??= GC.AllocateUninitializedArray<byte>(profile.Width * profile.Height * 4);
        int n = NativeVideo.LanCopyStillPixels(encoder, pixels, pixels.Length, out int width);
        if (n == 0) return Task.FromResult(ReadOnlyMemory<byte>.Empty);

        // The session allows only one refinement at a time. Its worker never
        // touches the encoder or the video packet buffer, even during teardown.
        var packet = stillPacket ??= new byte[Session.MaximumStillText];
        return Task.Run<ReadOnlyMemory<byte>>(() =>
        {
            if (NativeVideo.LanMaskStillText(pixels, n, width) == 0) return ReadOnlyMemory<byte>.Empty;
            int bytes = Arcsec.StillText.Compress(pixels.AsSpan(0, n), width, packet);
            return packet.AsMemory(0, bytes);
        });
    }

    private ReadOnlyMemory<byte> MixedText()
    {
        mixedPixels ??= new byte[NativeVideo.MixedTextBytes];
        int raw = NativeVideo.LanReadMixedText(encoder, mixedPixels, mixedPixels.Length);
        if (raw == 0) return default;
        if (raw == 1) return mixedPixels.AsMemory(0, 1);
        mixedPacket ??= new byte[Session.MaximumMixedText];
        if (!BrotliEncoder.TryCompress(mixedPixels.AsSpan(0, raw), mixedPacket, out int n, quality: 3, window: 19))
            throw new InvalidDataException("Mixed text update exceeded its packet limit.");
        return mixedPacket.AsMemory(0, n);
    }

    private bool TryScroll(out int length)
    {
        scrollData ??= new byte[NativeVideo.ScrollBytes];
        NativeVideo.Check(NativeVideo.LanPrepareScroll(encoder, scrollData, scrollData.Length, out int raw));
        length = 0;
        int budget = Math.Min(Session.MaximumScroll, (int)(appliedBitrate * 1_000_000) / (8 * encoderRate));
        bool Compress(int size, out int bytes) => BrotliEncoder.TryCompress(scrollData.AsSpan(0, size),
            compressed.AsSpan(0, budget), out bytes, quality: 3, window: 19);
        if (raw == 0) return false;
        if (!Compress(raw, out length))
        {
            raw = NativeVideo.LanScrollWithoutRefresh(encoder, scrollData, scrollData.Length);
            if (raw == 0 || !Compress(raw, out length)) return false;
        }
        NativeVideo.LanCommitScroll(encoder);
        return true;
    }

    // The viewer can announce HEVC before the first capture. Only the capture
    // thread opens or switches encoders, including a later request for H.264.
    public void SetHevc444(bool enabled) => viewerHevc = enabled;
    public void SetHevc420(bool enabled) => viewerMain420 = enabled;
    public void SetAndroidVideo(VideoProfile selected, bool automatic) =>
        Volatile.Write(ref pendingAndroid, new AndroidSelection(selected, automatic));

    // Called on the capture thread only for a proven private UDP route.
    // Keep Internet authentication and control independent of video quality.
    public void SetLocalVideo(bool local)
    {
        if (localVideo == local) return;
        localVideo = local;
        if (android && adaptation is { CanAdjustBitrate: true })
        {
            // A brief relay handoff must not take a struggling local link
            // straight back to the full 4K target on its next UDP picture.
            if (!local) localBudget = adaptation;
            adaptation = local ? localBudget ?? new(profile) : new(profile, internet: true);
        }
    }
    public void AllowLargeHevc444() => viewerLargeHevc = true;
    public int FrameRate() => Math.Min(adaptation?.FramesPerSecond ?? encoderRate,
        profile.UseGpu && jpeg is not null ? VideoProfile.Choices[2].FramesPerSecond : encoderRate);
    public void Observe(VideoDelivery delivery)
    {
        acceptsSparseVideo = delivery.AcceptsSparseVideo;
        acceptsScroll = delivery.AcceptsScroll;
        acceptsMixedText = delivery.AcceptsMixedText &&
            (profile.Width <= Session.MaximumWidth || delivery.AcceptsLargeMixedText);
        adaptation?.Observe(delivery with { Scrolling = android && input?.Scrolling == true });
    }

    private bool CanRetryAt60 => !sentGpuFrame && encoderRate > VideoProfile.StandardGpuFrameRate;

    public bool SkippedIdle { get; private set; }

    public VideoFrame? Capture()
    {
        bool suppressed = SkippedIdle;
        SkippedIdle = false;
        // A LAN viewer without negotiated setup can select a codec after capture starts.
        // Switch sources only on the capture thread, never on the input reader.
        if (!android && Volatile.Read(ref pendingAndroid) is { } phone)
        {
            android = true;
            DisposeEncoder();
            jpeg?.Dispose();
            jpeg = null;
            preferWindowsCapture = null;
            triedOtherCapture = false;
            firstGpuAttempt = lastGpu = 0;
            sentGpuFrame = false;
            profile = phone.Profile;
            adaptive = phone.Adaptive;
            encoderRate = profile.FramesPerSecond;
            adaptation = adaptive ? new(profile, internet && !localVideo) : null;
            appliedBitrate = adaptation?.BitrateMbps ?? profile.Bitrate / 1_000_000;
        }
        RefreshDisplay();
        if (!profile.UseGpu)
            return Jpeg(profile);
        if (jpeg is not null)
            return JpegFallback();
        if (Volatile.Read(ref forceJpeg) != 0)
            return FallBack("Viewer requested JPEG.");

        // Never fall back across the Windows desktop boundary.
        DesktopCapture.RequireInteractiveDesktop();
        bool wantHevc = WantsHevc;
        // Delivery pressure changes the rate and size. Keep the negotiated
        // codec across route changes unless the encoder itself fails.
        bool wantMain420 = !wantHevc && viewerMain420 && !main420Failed;
        // Reopen on a clean reference boundary with new parameter sets.
        // Only the encoded image changes size. The desktop stays native.
        bool reduce = internet && !wantHevc && profile.Height > 720 && adaptation?.ReducedResolution == true;
        bool resizing = reduce != reducedResolution;
        bool resizeInPlace = resizing && encoder != 0 && useMain420 && wantMain420 && profile.Height == 1080;
        if (wantHevc != useHevc || useMain420 != wantMain420 || resizing)
        {
            if (!resizeInPlace) DisposeEncoder();
            useHevc = wantHevc;
            useMain420 = wantMain420;
            reducedResolution = reduce;
            sentGpuFrame = restartedAfterDisplayChange = false;
            firstGpuAttempt = lastGpu = 0;
        }
        if (firstGpuAttempt == 0)
            firstGpuAttempt = Stopwatch.GetTimestamp();
        int stage = 0;
        try
        {
            // Route display-loss and capture errors through normal encoder recovery.
            NativeVideo.Check(stagedResult, "Internet capture");
            // Desktop Duplication can open without delivering a first frame.
            // Start high-resolution phone streams on WGC so they keep HEVC.
            preferWindowsCapture ??= profile.MixedText || profile.Scroll ||
                (android && profile.Width > Session.MaximumWidth) || NativeVideo.IsIndirectDisplay(DisplayName);
            bool useWindowsCapture = preferWindowsCapture.Value != triedOtherCapture;
            if (encoder == 0 || resizeInPlace)
            {
                bool large = (useHevc && viewerLargeHevc || useMain420 && android) && profile.Width > Session.MaximumWidth;
                int bitrate = profile.EncoderBitrate(large && useHevc, encoderRate);
                if (adaptation is not null && !useHevc)
                {
                    // A capture retry can reopen the encoder before picture two.
                    double requested = internet ? adaptation.BitrateMbps : appliedBitrate;
                    bitrate = (int)(Math.Min(VideoAdaptation.MaximumBitrateMbps, requested) * 1_000_000);
                }
                double targetMbps = bitrate / 1_000_000.0;
                if (resizeInPlace)
                    NativeVideo.Check(NativeVideo.LanResizeInternetHevc(encoder, encoderRate, bitrate,
                        reducedResolution ? 1 : 0), "HEVC resize");
                else
                {
                    activeDevice = devices?.Take() ?? 0;
                    // The mobile encoder flag bounds keyframe bursts and suppresses
                    // idle copies. Local Wi-Fi needs the same pacing as Internet video.
                    var result = NativeVideo.LanOpenVideoEncoder(DisplayName, encoderRate, bitrate, useWindowsCapture ? 1 : 0,
                        (useHevc ? 1 : useMain420 ? 2 : 0) | (internet || android ? 4 : 0),
                        reducedResolution ? 1280 : large ? profile.Width : Math.Min(profile.Width, Session.MaximumWidth),
                        reducedResolution ? 720 : large ? profile.Height : Math.Min(profile.Height, Session.MaximumHeight),
                        ref activeDevice, out encoder, out stage);
                    NativeVideo.Check(result, NativeVideo.EncoderStage(stage));
                }
                // The live HEVC encoder accepts its bitrate only at creation.
                // Give each Media Foundation encoder its own chance to adapt.
                encoderMbps = appliedBitrate = bitrate / 1_000_000.0;
                adaptation?.EncoderStarted(targetMbps, canAdjustBitrate: !useHevc);
                compressed ??= new byte[Session.MaximumFrame];
            }

            if (sentGpuFrame) ApplyBitrate(suppressed && Stopwatch.GetElapsedTime(lastGpu).TotalMilliseconds >= 120);
            if (useWindowsCapture && HideCursor != cursorHidden)
            {
                // Suppress only the pointer embedded in this capture. The
                // host's system cursor remains unchanged.
                int result = NativeVideo.LanCaptureCursor(encoder, cursorHidden ? 1 : 0);
                if (result == 0) cursorHidden = !cursorHidden;
                else if (!cursorHidden) cursorSwitchUnavailable = true;
                else return RetryOtherCapture("Could not restore the host pointer.");
            }
            if (useWindowsCapture && acceptsSparseVideo && !WaitsForSource())
                NativeVideo.LanWaitForGraphicsCapture(encoder);
            if (wakePictures > 0) --wakePictures;
            stop.ThrowIfCancellationRequested();
            bool canScroll = profile.Scroll && acceptsScroll && useWindowsCapture && useHevc;
            int length = 0, separatePointer = 0;
            bool scroll = canScroll && TryScroll(out length);
            if (!scroll)
            {
                int rate = FrameRate();
                // Use the remainder of the 8.33 ms slot for a 4K frame.
                // Poll returns as soon as the encoder produces a picture.
                int budget = HighRateCapture ? 8 : Math.Min(22, 2000 / (3 * rate));
                int result = NativeVideo.LanEncodeFrameWithBudget(encoder, compressed!, compressed!.Length, budget,
                    out length, out separatePointer);
                NativeVideo.Check(result);
                // The first desktop capture at the new size can consume the
                // entire poll budget. Give its keyframe one more short poll
                // before returning the unused slot to the ACK gate.
                if (resizing && length == 0)
                {
                    stop.ThrowIfCancellationRequested();
                    result = NativeVideo.LanEncodeFrameWithBudget(encoder, compressed!, compressed!.Length, budget,
                        out length, out separatePointer);
                    NativeVideo.Check(result);
                }
                SkippedIdle = result == 2; // LanEncodeFrameWithBudget suppressed a desktop repeat.
            }
            if (length > 0)
            {
                DesktopCapture.RequireInteractiveDesktop();
                lastGpu = Stopwatch.GetTimestamp();
                sentGpuFrame = true;
                restartedAfterDisplayChange = false;
                string codec = useHevc ? "libaji HEVC 4:4:4" : useMain420 ? "GPU HEVC 4:2:0" : "GPU H.264";
                if (android) codec = "Android · " + codec;
                if (reducedResolution || profile.Height == 720) codec += " · 720p cap";
                else if (profile.Width > Session.MaximumWidth && !(useHevc && viewerLargeHevc || useMain420 && android))
                    codec += " · 1080p cap";
                else if (android) codec += $" · {profile.Height}p cap";
                var status = adaptation is null
                    ? $"{codec} · Hardware capture and encoding active · {FrameRate()} fps cap"
                    : !adaptation.CanAdjustBitrate
                        ? $"Adaptive {codec} · Fixed encoder bitrate · {FrameRate()} fps cap"
                        : $"Adaptive {codec} · {appliedBitrate} Mb/s target · {FrameRate()} fps cap";
                if (useWindowsCapture) status += " · Windows Graphics Capture";
                if (canScroll) status += " · Fast scrolling";
                var text = profile.MixedText && useWindowsCapture && useHevc && acceptsMixedText ? MixedText() : default;
                if (!text.IsEmpty) status += " · Text beside video";
                PublishStatus(reducedRateReason is null ? status : $"{status} · {reducedRateReason}");
                var pointer = separatePointer != 0 ? HostPointer.Read(DesktopCapture.Display(DisplayName).Bounds) : null;
                var wireCodec = useHevc ? FrameCodec.Hevc444 : useMain420 ? FrameCodec.Hevc420 : FrameCodec.H264;
                ulong counts = android && useWindowsCapture ? SourceCounts() : 0;
                return new VideoFrame(wireCodec, compressed.AsMemory(0, length), pointer) {
                    SourceCounts = counts,
                    WheelTarget = ((counts >> 56) & 127) >= 2 && ((counts >> 48) & 255) <= 2 &&
                        ((counts >> 32) & 255) >= 4 ? HostCaret.WheelTarget() : (byte)0,
                    MixedText = text, Scroll = scroll, TargetMbps = appliedBitrate,
                    CaptureEncodeTiming = useHevc ? 0 : NativeVideo.LanFrameTiming(encoder)
                };
            }
        }
        catch (NativeVideoException error) when (encoder != 0 && !restartedAfterDisplayChange
            && error.HResult == unchecked((int)0x887A0026))
        {
            // Desktop Duplication can lose its session during a display transition.
            restartedAfterDisplayChange = true;
            DisposeEncoder();
            firstGpuAttempt = lastGpu = 0;
            PublishStatus("GPU capture interrupted by a display change · Restarting hardware capture");
            return null;
        }
        catch (Exception error) when (NativeVideo.CanFallBack(error))
        {
            if (!useHevc && !triedOtherCapture && error is NativeVideoException && (stage == 5 || encoder != 0))
                return RetryOtherCapture(error.Message);
            if (useMain420)
            {
                if (CanRetryAt60 && profile.Width > Session.MaximumWidth && error is NativeVideoException)
                    return RetryAt60(error.Message);
                main420Failed = true;
                PublishStatus($"HEVC 4:2:0 unavailable ({error.Message}) · Switching to H.264");
                return null;
            }
            if (useHevc)
            {
                if (CanRetryAt60 && profile.Width == Session.MaximumHevcWidth && viewerLargeHevc
                    && error is NativeVideoException)
                    return RetryAt60(error.Message);
                hevcFailed = true;
                PublishStatus($"HEVC 4:4:4 unavailable ({error.Message}) · Switching to H.264");
                return null;
            }
            if (error is NativeVideoException && CanRetryAt60)
                return RetryAt60(error.Message);
            return FallBack(encoder == 0 ? $"GPU encoding unavailable ({error.Message})" : error.Message);
        }

        if (Stopwatch.GetElapsedTime(lastGpu == 0 ? firstGpuAttempt : lastGpu) > TimeSpan.FromSeconds(2))
        {
            const string reason = "GPU encoder did not produce a frame.";
            // Retry capture at the negotiated size and rate before downgrading
            // HEVC to 60 fps or switching to the 1080p-only AVC encoder.
            if (!triedOtherCapture) return RetryOtherCapture(reason);
            if (useMain420 && CanRetryAt60 && profile.Width > Session.MaximumWidth) return RetryAt60(reason);
            if (useMain420) { main420Failed = true; return null; }
            return CanRetryAt60 ? RetryAt60(reason) : FallBack(reason);
        }
        return null;
    }

    private ulong SourceCounts()
    {
        int wheels = Math.Min(127, input?.TakeWheelEvents() ?? 0);
        int activity = wheels | (input?.Scrolling == true ? 128 : 0);
        return ((ulong)activity << 56) | NativeVideo.LanTakeSourceCounts(encoder);
    }

    private VideoFrame? RetryOtherCapture(string reason)
    {
        DisposeEncoder();
        triedOtherCapture = true;
        restartedAfterDisplayChange = sentGpuFrame = false;
        firstGpuAttempt = lastGpu = 0;
        PublishStatus(preferWindowsCapture == true
            ? $"Windows Graphics Capture unavailable ({reason}) · Trying Desktop Duplication"
            : $"Desktop Duplication unavailable ({reason}) · Trying Windows Graphics Capture");
        return null;
    }

    private VideoFrame? RetryAt60(string reason)
    {
        DisposeEncoder();
        encoderRate = VideoProfile.StandardGpuFrameRate;
        firstGpuAttempt = lastGpu = 0;
        if (adaptive)
            adaptation = new VideoAdaptation(profile with { FramesPerSecond = encoderRate }, internet);
        reducedRateReason = $"120 fps unavailable ({reason})";
        PublishStatus($"{reducedRateReason} · Trying 60 fps {(useHevc ? "HEVC 4:4:4" : useMain420 ? "HEVC 4:2:0" : "H.264")}");
        return null;
    }

    private VideoFrame? FallBack(string reason)
    {
        DisposeEncoder();
        fallback = reason;
        return JpegFallback();
    }

    private VideoFrame JpegFallback() => Jpeg(VideoProfile.Choices[2]);

    private VideoFrame Jpeg(VideoProfile settings)
    {
        jpeg ??= new DesktopCapture(settings, DisplayName);
        long target = adaptation?.JpegQuality ?? settings.JpegQuality;
        jpeg.SetQuality(target);
        string label = fallback is null ? "JPEG" : "JPEG fallback";
        if (adaptation is not null)
            label = $"Adaptive {label} · Quality {target} · {FrameRate()} fps cap";
        PublishStatus(fallback is null ? label : $"{label} · {fallback}");
        var data = jpeg.NextFrame(out var pointer);
        return new VideoFrame(FrameCodec.Jpeg, data, pointer);
    }

    private void ApplyBitrate(bool settling)
    {
        if (adaptation is null || !adaptation.CanAdjustBitrate) return;
        double requested = adaptation.EncoderMbps(settling);
        if (requested == encoderMbps)
        {
            appliedBitrate = adaptation.BitrateMbps;
            return;
        }
        try
        {
            if (NativeVideo.LanSetEncoderBitrate(encoder, (int)(requested * 1_000_000)) == 0)
            {
                encoderMbps = requested;
                appliedBitrate = adaptation.BitrateMbps;
                return;
            }
        }
        catch (EntryPointNotFoundException) { }
        // Keep hardware encoding on drivers that limit bitrate changes to initialization.
        adaptation.UseFrameRateOnly();
    }

    private void PublishStatus(string message)
    {
        if (message == lastStatus) return;
        lastStatus = message;
        report(message);
    }

    private void DisposeEncoder()
    {
        stagedResult = 0;
        if (encoder != 0) NativeVideo.LanDestroyEncoder(encoder);
        encoder = 0;
        if (activeDevice != 0)
        {
            if (devices is null) Marshal.Release(activeDevice);
            else devices.Park(activeDevice);
            activeDevice = 0;
        }
        wakePictures = 0;
        cursorHidden = cursorSwitchUnavailable = false;
        compressed = null;
    }

    public void Dispose()
    {
        DisposeEncoder();
        jpeg?.Dispose();
    }
}

internal sealed class PreviewUpdate(Bitmap? image, FramePointer? pointer, uint revision = 0) : IDisposable
{
    public Bitmap? Image { get; } = image;
    public Size DirectSize { get; }
    public FramePointer? Pointer { get; } = pointer;
    public uint Revision { get; } = revision;
    internal bool CanRefine => held != null;
    private readonly ConcurrentQueue<byte[]>? pool;
    private byte[]? held;

    internal PreviewUpdate(Size directSize) : this(null, null) => DirectSize = directSize;

    // Called on the UI thread for the exact bitmap that requested the update.
    internal void Refine(ReadOnlySpan<byte> detail)
    {
        if (held == null || Image == null) return;
        var size = Image.Size;
        if (detail.Length != size.Width * size.Height * 4)
            throw new InvalidDataException("The still text update does not match the bitmap.");
        // Match the host's 64 × 8 coverage flags, including partial edge tiles.
        int stride = size.Width * 4;
        for (int y = 0; y < size.Height; y += 8)
        for (int x = 0; x < size.Width; x += 64)
        {
            int start = y * stride + x * 4;
            if (detail[start + 3] == 0) continue;
            int bytes = Math.Min(64, size.Width - x) * 4;
            for (int row = 0; row < Math.Min(8, size.Height - y); row++, start += stride)
                detail.Slice(start, bytes).CopyTo(held.AsSpan(start, bytes));
        }
    }

    internal PreviewUpdate(byte[] pinned, int width, int height, FramePointer? pointer, uint revision,
        ConcurrentQueue<byte[]> pool) : this(new Bitmap(width, height, width * 4, PixelFormat.Format32bppRgb,
            Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0)), pointer, revision)
    {
        held = pinned;
        this.pool = pool;
    }

    // The decoder already provides a top-down, tightly packed 32-bit DIB.
    // At 1:1, copy it directly into the control's paint buffer.
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public ushort Planes, BitCount;
        // Remaining BITMAPINFOHEADER fields are zero for uncompressed RGB.
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetDIBitsToDevice(nint dc, int x, int y, int width, int height,
        int sourceX, int sourceY, int start, int lines, byte[] data, in BitmapInfoHeader header, int usage);

    internal bool DrawNativeSize(Graphics graphics, Size client)
    {
        if (held is not { } data || Image?.Size != client) return false;
        var header = new BitmapInfoHeader {
            Size = 40, Width = client.Width, Height = -client.Height, Planes = 1, BitCount = 32
        };
        var dc = graphics.GetHdc();
        try
        {
            return SetDIBitsToDevice(dc, 0, 0, client.Width, client.Height, 0, 0, 0,
                client.Height, data, in header, 0) == client.Height;
        }
        finally { graphics.ReleaseHdc(dc); }
    }

    public void Dispose()
    {
        // GDI+ borrows the decoder's bytes until the bitmap is destroyed.
        Image?.Dispose();
        if (Interlocked.Exchange(ref held, null) is { } returned) pool!.Enqueue(returned);
    }
}

internal readonly record struct ViewerFrame(PreviewUpdate? Picture, Size DirectSize);

internal sealed class ViewerVideo(nint previewWindow, bool lowLatency, Func<bool> useLocalCursor,
    Action<InputKind> sendVideoFeedback, Action<string> report, VideoDevice? devices = null) : IDisposable
{
    private byte[]? pixels;
    private ConcurrentQueue<byte[]>? sparePixels;
    private nint decoder;
    private long lastPicture;
    private FrameCodec? decoderCodec;
    private bool rejectedHevc;
    private bool hasMixedText;
    private byte[]? scrollData;
    private bool rejectedGpu, directUnavailable, lowLatencyUnavailable, lastLowLatency;
    private int lastMode, previewUpdates, previewSkips, scrollUpdates;
    private long lastPresentReport;
    private double presentMs;
    private FrameCodec? lastCodec;
    private string? decodeFailure;
    private bool sparseDecoder, settled;
    private uint displayed;
    private Size pictureSize;

    // The capability check already opens a complete decoder. Keep it for
    // this viewer connection and start feedback only with the first packet.
    internal bool SupportsScroll()
    {
        try { return decoder != 0 && NativeVideo.LanSupportsScroll(decoder) != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    internal bool PrepareHevc444()
    {
        if (decoder != 0) return decoderCodec == FrameCodec.Hevc444;
        try
        {
            if (NativeVideo.LanCreateHevc444Decoder(out decoder) < 0) return false;
            devices?.Release();
            decoderCodec = FrameCodec.Hevc444;
            return true;
        }
        catch (Exception e) when (NativeVideo.CanFallBack(e)) { return false; }
    }

    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rectangle bounds);
    private Size displayedAt;
    private Size ViewSize() => GetClientRect(previewWindow, out var client) ? client.Size : Size.Empty;

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);

    public void Receipt(uint count, ViewerInputQueue input)
    {
        // Sample transport receipts as before. Presentation feedback needs
        // the current revision even when motion stops between those samples.
        if (count == 1 || count % 3 == 0)
            input.TryWrite(new ControlInput(0, RemoteInput.VideoReceipt(count)));
        if (!settled) return;
        displayedAt = ViewSize();
        displayed = count;
        input.TryWrite(new ControlInput(0, RemoteInput.Displayed(count)));
        if (displayedAt == pictureSize) input.TryWrite(new ControlInput(0, RemoteInput.Displayed(count, refine: true)));
    }

    private void EnsurePixels()
    {
        if (pixels is null && sparePixels?.TryDequeue(out pixels) != true)
            pixels = GC.AllocateUninitializedArray<byte>(decoderCodec == FrameCodec.Hevc444
                ? Session.MaximumHevcWidth * Session.MaximumHevcHeight * 4
                : Session.MaximumWidth * Session.MaximumHeight * 4, pinned: true);
    }

    private int ReadDetail(ReadOnlyMemory<byte> detail)
    {
        int expected = pictureSize.Width * pictureSize.Height * 4;
        EnsurePixels();
        if (!BrotliDecoder.TryDecompress(detail.Span, pixels.AsSpan(0, expected), out int bytes) || bytes != expected)
            throw new InvalidDataException("The still text update does not match the displayed picture.");
        return bytes;
    }

    public void Confirm(uint count, ReadOnlyMemory<byte> detail, PreviewFreshness freshness, ViewerInputQueue input,
        Action<uint, ReadOnlyMemory<byte>>? confirmBitmap = null)
    {
        if (lastMode == 1 && displayed == count && count != 0)
        {
            // No input packet was due at the decoder during this quiet interval.
            lastPicture = Stopwatch.GetTimestamp();
            if (detail.IsEmpty) confirmBitmap?.Invoke(count, default);
            else if (freshness.IsFresh)
            {
                int bytes = ReadDetail(detail);
                confirmBitmap?.Invoke(count, pixels.AsMemory(0, bytes));
            }
            return;
        }
        if (displayed != count || !settled || !IsWindowVisible(previewWindow)
            || IsIconic(GetAncestor(previewWindow, 2)) || !freshness.IsFresh) return;
        // A quiet desktop can stay on the screen indefinitely. Let the host
        // refresh it after a resize so the swap chain gets the new dimensions.
        if (ViewSize() != displayedAt) return;
        if (!detail.IsEmpty && displayedAt == pictureSize && decoder != 0)
        {
            int bytes = ReadDetail(detail);
            if (freshness.IsFresh)
            {
                int result = NativeVideo.LanShowStillText(decoder, previewWindow, pixels!, bytes, pictureSize.Width, pictureSize.Height);
                if (result == 1) return; // The previous viewport or a busy swap chain needs a fresh picture.
                NativeVideo.Check(result);
            }
        }
        if (!freshness.IsFresh) return;
        freshness.MarkDisplayed();
        lastPicture = Stopwatch.GetTimestamp();
        input.TryWrite(new ControlInput(0, RemoteInput.Displayed(count)));
    }

    public ViewerFrame Decode(VideoFrame frame)
    {
        displayed = 0;
        settled = false;
        if (frame.Codec == FrameCodec.Jpeg)
        {
            DisposeDecoder();
            lastMode = 0;
            if (lastCodec != FrameCodec.Jpeg)
            {
                lastCodec = FrameCodec.Jpeg;
                report(decodeFailure is null ? "JPEG · CPU decoding" : $"JPEG fallback · Viewer: {decodeFailure}");
            }
            return new ViewerFrame(new PreviewUpdate(PreviewDecoder.Decode(frame.Data), frame.Pointer), Size.Empty);
        }
        if (frame.Codec == FrameCodec.Hevc444 && rejectedHevc || rejectedGpu) return default;
        if (decoder != 0 && decoderCodec != frame.Codec) DisposeDecoder();
        try
        {
            if (decoder == 0)
            {
                decoderCodec = frame.Codec;
                NativeVideo.Check(frame.Codec == FrameCodec.Hevc444 ? NativeVideo.LanCreateHevc444Decoder(out decoder)
                    : NativeVideo.LanCreateDecoder(out decoder));
                devices?.Release();
            }
            if (lastPicture == 0)
            {
                try
                {
                    sparseDecoder = NativeVideo.LanDecoderSupportsSparseVideo(decoder) != 0;
                    if (sparseDecoder) sendVideoFeedback(InputKind.SparseVideo);
                }
                catch (EntryPointNotFoundException) { } // Older native decoders need regular packets.
                lastPicture = Stopwatch.GetTimestamp();
            }
            // Direct preview keeps one scratch buffer. Bitmap preview transfers
            // ownership to the UI until that picture is replaced or dropped.
            EnsurePixels();
            var from = MemoryMarshal.TryGetArray(frame.Data, out var slice) && slice.Offset == 0
                ? slice.Array! : frame.Data.ToArray();
            // Apply changes in decode order, even for a skipped presentation.
            if (!frame.MixedText.IsEmpty || hasMixedText)
            {
                var extra = frame.MixedText.Span;
                int raw = extra.Length;
                if (raw == 1) pixels![0] = extra[0];
                if (raw > 1 && (!BrotliDecoder.TryDecompress(extra, pixels.AsSpan(0, NativeVideo.MixedTextBytes), out raw) || raw < 4050))
                    throw new InvalidDataException("Invalid mixed text update.");
                NativeVideo.Check(NativeVideo.LanLoadMixedText(decoder, pixels!, raw));
                hasMixedText = !extra.IsEmpty;
            }
            var sample = ReadFrame(frame, from);
            if (sample.Width == 0 || sample.Height == 0)
            {
                if (Stopwatch.GetElapsedTime(lastPicture) > TimeSpan.FromSeconds(2))
                    throw new InvalidOperationException("The hardware decoder did not produce a frame.");
                return default;
            }
            if (decoderCodec == FrameCodec.Hevc444
                ? sample.Width > Session.MaximumHevcWidth || sample.Height > Session.MaximumHevcHeight
                : sample.Width > Session.MaximumWidth || sample.Height > Session.MaximumHeight)
                throw new InvalidOperationException("The GPU frame dimensions exceeded the preview limit.");
            var previous = lastPicture;
            lastPicture = Stopwatch.GetTimestamp();

            if (sample.Mode == 3)
            {
                if (lastMode == 2)
                {
                    previewSkips++;
                    ReportDirectPreview(sample, lastPicture, lastLowLatency);
                }
                return default; // The swap chain is still presenting a previous frame, or is hidden.
            }
            bool direct = sample.Mode is 2 or 4;
            pictureSize = new Size(sample.Width, sample.Height);
            bool current = sparseDecoder && lastMode == (direct ? 2 : 1) && lastCodec == frame.Codec
                && Stopwatch.GetElapsedTime(previous, lastPicture) >= TimeSpan.FromMilliseconds(60)
                && NativeVideo.LanDecoderHasCurrentPicture(decoder) != 0;
            if (direct)
            {
                settled = current;
                presentMs = lastMode == 2 ? presentMs * 0.85 + sample.SubmitMilliseconds * 0.15 : sample.SubmitMilliseconds;
                previewUpdates++;
                if (frame.Scroll) scrollUpdates++;
                ReportDirectPreview(sample, lastPicture, sample.Mode == 4);
                lastMode = 2;
                lastCodec = frame.Codec;
                return new ViewerFrame(null, pictureSize);
            }

            if (lastCodec != frame.Codec || lastMode != 1)
            {
                lastCodec = frame.Codec;
                lastMode = 1;
                string details = sample.PresentationError < 0
                    ? sample.PresentationError == unchecked((int)0x887A0027)
                        ? " · Recovered from stalled Direct GPU preview"
                        : $" · Direct preview unavailable (0x{sample.PresentationError:X8})"
                    : directUnavailable ? " · Matching GPU helper required for direct preview" : string.Empty;
                report($"{(frame.Codec == FrameCodec.Hevc444 ? "HEVC 4:4:4" : "GPU H.264")} · Bitmap preview · {sample.Width} × {sample.Height}{details}");
            }
            // Queueing a bitmap doesn't guarantee it survives to the next paint.
            displayed = current ? frame.Revision : 0;
            var picture = new PreviewUpdate(pixels!, sample.Width, sample.Height, frame.Pointer, displayed, sparePixels ??= new());
            pixels = null;
            return new ViewerFrame(picture, Size.Empty);
        }
        catch (Exception error) when (NativeVideo.CanFallBack(error))
        {
            if (frame.Codec == FrameCodec.Hevc444)
            {
                rejectedHevc = true;
                DisposeDecoder();
                report($"HEVC 4:4:4 decode failed ({error.Message}) · Requesting H.264");
                sendVideoFeedback(InputKind.RequestH264);
                return default;
            }
            rejectedGpu = true;
            decodeFailure = error.Message;
            DisposeDecoder();
            report($"Viewer hardware decode failed · {decodeFailure} · Switching to JPEG…");
            sendVideoFeedback(InputKind.RequestJpeg);
            return default;
        }
    }

    private void ReportDirectPreview(NativeVideo.PreviewSample sample, long now, bool usingLowLatency)
    {
        var elapsed = Stopwatch.GetElapsedTime(lastPresentReport, now);
        bool sameMode = lastMode == 2 && lastLowLatency == usingLowLatency && lastCodec == decoderCodec;
        if (sameMode && elapsed < TimeSpan.FromSeconds(1)) return;
        var cadence = sameMode
            ? $" · {previewUpdates / elapsed.TotalSeconds:0.0} fps preview · {previewSkips} skipped"
            : string.Empty;
        if (sameMode && scrollData is not null && decoderCodec == FrameCodec.Hevc444 && previewUpdates > 0)
            cadence += $" · {100.0 * scrollUpdates / previewUpdates:0}% scroll";
        var mode = usingLowLatency ? " (low latency)" : lowLatency ? " (standard)" : string.Empty;
        var codec = decoderCodec == FrameCodec.Hevc444 ? "HEVC 4:4:4 · " : "GPU H.264 · ";
        report($"{codec}Direct GPU preview{mode} · {sample.Width} × {sample.Height}{cadence} · Preview submit ~{presentMs:0.0} ms");
        lastLowLatency = usingLowLatency;
        lastPresentReport = now;
        previewUpdates = previewSkips = scrollUpdates = 0;
    }

    private NativeVideo.PreviewSample ReadFrame(VideoFrame frame, byte[] from)
    {
        var pointer = useLocalCursor() ? null : frame.Pointer;
        int x = pointer is { } coordinates ? coordinates.X : -1;
        int y = pointer is { } position ? position.Y : -1;
        if (frame.Scroll)
        {
            scrollData ??= new byte[NativeVideo.ScrollBytes];
            if (!BrotliDecoder.TryDecompress(frame.Data.Span, scrollData, out int length))
                throw new InvalidDataException("Invalid compressed scroll frame.");
            NativeVideo.Check(NativeVideo.LanReplayScroll(decoder, scrollData, length, pixels!, pixels!.Length,
                directUnavailable ? 0 : previewWindow, x, y, lowLatency && !lowLatencyUnavailable ? 1 : 0, out var sample));
            return sample;
        }
        if (previewWindow != 0 && !directUnavailable)
        {
            if (lowLatency && !lowLatencyUnavailable)
            {
                try
                {
                    var status = NativeVideo.LanDecodeFrameToWindowWithOptions(decoder, from, frame.Data.Length,
                        pixels!, pixels!.Length, previewWindow, x, y, 1, out var direct);
                    NativeVideo.Check(status);
                    return direct;
                }
                catch (EntryPointNotFoundException) { lowLatencyUnavailable = true; }
            }
            try
            {
                var status = NativeVideo.LanDecodeFrameToWindow(decoder, from, frame.Data.Length,
                    pixels!, pixels!.Length, previewWindow, x, y, out var direct);
                NativeVideo.Check(status);
                return direct;
            }
            catch (EntryPointNotFoundException) { directUnavailable = true; }
        }

        var result = NativeVideo.LanDecodeFrame(decoder, from, frame.Data.Length, pixels!, pixels!.Length,
            out var width, out var height);
        NativeVideo.Check(result);
        return new NativeVideo.PreviewSample { Width = width, Height = height, Mode = 1 };
    }

    private void DisposeDecoder()
    {
        if (decoder == 0) return;
        if (devices is null) NativeVideo.LanDestroyDecoder(decoder);
        else devices.Park(NativeVideo.LanRetireDecoder(decoder));
        decoder = 0;
        lastPicture = 0;
        sparseDecoder = false;
        hasMixedText = false;
        pixels = null;
        sparePixels = null; // A late UI release belongs to the old codec.
    }

    public void Dispose() => DisposeDecoder();
}
