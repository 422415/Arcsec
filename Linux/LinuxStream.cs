using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Arcsec;

internal sealed class LinuxStream(bool software, CancellationTokenSource stop, Action<IPAddress, string> invite,
    Func<IPAddress, CancellationToken, Task<bool>> approve, Action<string> status)
{
    public async Task<string?> RunAsync(string hostAddress, string? viewerAddress, string? code)
    {
        bool viewing = viewerAddress is null;
        using var helper = new Process {
            StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, viewing ? "arcsec-display" : "arcsec-capture")) {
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
            var host = LanAddress.Parse(hostAddress);
            if (viewing)
            {
                using var pairing = Pairing.Parse(code ?? "");
                await Session.ViewAsync(host, pairing, () => status($"Viewing {host}. Remote control is off."),
                    DisplayAsync, stop.Token, supportsPointerOverlay: false);
                return null;
            }
            var viewer = LanAddress.Parse(viewerAddress!);
            using var listener = new TcpListener(host, Session.Port);
            listener.Start();
            using var invitation = new Invitation();
            invite(viewer, invitation.Code);
            await Session.ShareAsync(listener, viewer, invitation, ApproveAsync, () => picture, stop.Token,
                status, framesPerSecond: 60, waitForSource: NextPictureAsync,
                requestJpeg: () => throw new InvalidOperationException("The Linux host requires a viewer with H.264 decoding."));
            return null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or SocketException or FormatException or InvalidOperationException or
            InvalidDataException or TimeoutException or OperationCanceledException or System.ComponentModel.Win32Exception
            or System.Security.Authentication.AuthenticationException)
        {
            return e is OperationCanceledException ? "Connection or approval timed out." : e.Message;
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
            if (!await approve(peer, token)) return false;
            status("Choose one screen in the desktop picker.");
            helper.Start();
            encoded = helper.StandardOutput.BaseStream;
            // The helper writes its ready marker only after the user selects a
            // monitor and the pipeline delivers a complete first picture.
            if (await encoded.ReadAtLeastAsync(prefix, 4, throwOnEndOfStream: false, token) != 4)
                throw new IOException("Screen sharing didn’t start. Check the screen picker and your video settings.");
            if (!prefix.AsSpan().SequenceEqual("AVC1"u8))
                throw new InvalidDataException("The local capture helper did not start an AVC stream.");
            status($"Sharing one screen with {peer}. Remote control is off.");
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
                throw new InvalidDataException("This viewer requires H.264. On Windows, choose Standard video in Settings.");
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
    }
}
