using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanShare;

bool software = args.LastOrDefault() == "--software";
if (software) args = args[..^1];
bool viewing = args is ["view", _];
if (!viewing && args is not ["host", _, _])
{
    Console.Error.WriteLine("LanShare.Linux host HOST_PRIVATE_IP VIEWER_PRIVATE_IP [--software]");
    Console.Error.WriteLine("LanShare.Linux view HOST_PRIVATE_IP [--software]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var helper = new Process {
    StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, viewing ? "lanshare-display" : "lanshare-capture")) {
        RedirectStandardOutput = !viewing,
        RedirectStandardInput = viewing,
        UseShellExecute = false
    }
};
if (software) helper.StartInfo.ArgumentList.Add("--software");
Stream? encoded = null;
byte[] prefix = new byte[4], buffer = [];
VideoFrame picture = default;

try
{
    var host = LanAddress.Parse(args[1]);
    if (viewing)
    {
        Console.Write("One-time invitation from the host: ");
        using var pairing = Pairing.Parse(await Task.Run(Console.ReadLine).WaitAsync(stop.Token) ?? "");
        await Session.ViewAsync(host, pairing, () => Console.WriteLine("View only. Press Ctrl+C to disconnect."),
            DisplayAsync, stop.Token, supportsPointerOverlay: false);
        return 0;
    }
    var viewer = LanAddress.Parse(args[2]);
    using var listener = new TcpListener(host, Session.Port);
    listener.Start();
    using var invitation = new Invitation();
    Console.WriteLine($"View only from {viewer}. Share this one-time code privately. Ctrl+C stops sharing.");
    Console.WriteLine(invitation.Code);
    await Session.ShareAsync(listener, viewer, invitation, ApproveAsync, () => picture, stop.Token,
        Console.Error.WriteLine, framesPerSecond: 60, waitForSource: NextPictureAsync,
        requestJpeg: () => throw new InvalidOperationException("The Linux host requires a viewer with H.264 decoding."));
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception e) when (e is IOException or SocketException or FormatException or InvalidOperationException or
    InvalidDataException or TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception
    or System.Security.Authentication.AuthenticationException)
{
    Console.Error.WriteLine(e is OperationCanceledException ? "Connection or approval timed out." : e.Message);
    return 1;
}
finally
{
    if (encoded is not null)
    {
        if (!helper.HasExited) helper.Kill();
        await helper.WaitForExitAsync();
    }
}

async Task<bool> ApproveAsync(IPAddress peer, CancellationToken token)
{
    Console.Write($"Allow {peer} to view one monitor without control? Type yes and select a screen within 30 seconds. ");
    var answer = await Task.Run(Console.ReadLine, token).WaitAsync(token);
    if (answer != "yes") return false;
    helper.Start();
    encoded = helper.StandardOutput.BaseStream;
    // The helper writes its ready marker only after the user selects a
    // monitor and the pipeline delivers a complete first picture.
    if (await encoded.ReadAtLeastAsync(prefix, 4, throwOnEndOfStream: false, token) != 4)
        return false;
    if (!prefix.AsSpan().SequenceEqual("AVC1"u8))
        throw new InvalidDataException("The local capture helper did not start an AVC stream.");
    Console.WriteLine($"Sharing with {peer}. Use Ctrl+C or stop sharing in the desktop portal.");
    return true;
}

async ValueTask<bool> NextPictureAsync(CancellationToken token)
{
    // Each chunk is one complete Annex B access unit. The session awaits the
    // previous TLS write before requesting another, so reuse the array.
    int read = await encoded!.ReadAtLeastAsync(prefix, 4, throwOnEndOfStream: false, token);
    if (read == 0)
    {
        await helper.WaitForExitAsync(token);
        if (helper.ExitCode != 0) throw new IOException("Desktop capture failed.");
        stop.Cancel();
        return true;
    }
    if (read != 4) throw new EndOfStreamException("Truncated H.264 picture header.");
    int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
    if (size is <= 0 or > Session.MaximumFrame)
        throw new InvalidDataException("Invalid H.264 picture size from the local capture helper.");
    if (buffer.Length < size) buffer = new byte[Math.Min(Session.MaximumFrame, size * 2)];
    await encoded.ReadExactlyAsync(buffer.AsMemory(0, size), token);
    picture = new VideoFrame(FrameCodec.H264, buffer.AsMemory(0, size));
    return true;
}

async ValueTask DisplayAsync(VideoFrame frame)
{
    if (frame.Codec != FrameCodec.H264)
        throw new InvalidDataException("This viewer requires the host's GPU H.264 or Linux H.264 profile.");
    if (encoded is null)
    {
        helper.Start();
        encoded = helper.StandardInput.BaseStream;
    }
    // Preserve access unit boundaries. An idle desktop may not produce
    // another packet for a second, so never wait for the next start code.
    BinaryPrimitives.WriteInt32BigEndian(prefix, frame.Data.Length);
    await encoded.WriteAsync(prefix, stop.Token);
    await encoded.WriteAsync(frame.Data, stop.Token);
}
