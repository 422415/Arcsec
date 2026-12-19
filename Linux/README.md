# Linux desktop preview

Share one monitor from an attended Wayland session or view an H.264 stream on a Wayland desktop. Both directions are **view only**. They use a single invitation and the same private IPv4, certificate pinning, TLS framing and frame size limits as Windows. The Linux app cannot send or grant input control, reconnect unattended or start a virtual monitor.

## Run a session

Use the graphical user's terminal on a trusted LAN. The host needs an approved inbound TCP path on port 49321 from the viewer. No service or firewall change is made.

1. In the extracted directory, run `./LanShare.Linux host HOST_PRIVATE_IP VIEWER_PRIVATE_IP --software`. For example, `./LanShare.Linux host 192.168.1.20 192.168.1.35 --software` listens on .20 and accepts the specified viewer on .35. Share the short-lived invitation privately.
2. In LAN Share on the Windows viewer, use **Connect** with the host address and invitation. The viewer must be able to decode H.264.
3. Check the viewer address on the host. Type `yes` and choose one monitor in the desktop picker within 30 seconds. Declining sends no picture. The desktop portal manages screen selection.
4. Press Ctrl+C on the host or end sharing from the portal. Closing the viewer also ends the session. Start a new invitation to share again or after a display configuration change.

## View from Linux

On the host, create a one-time invitation for the viewer's address. With a Windows host select a **GPU H.264** profile. JPEG fallback and HEVC are unavailable on this viewer. The Linux host uses H.264 automatically.

Run `./LanShare.Linux view HOST_PRIVATE_IP --software`. Paste the invitation at the prompt. Leave the terminal open and press Ctrl+C there to disconnect. The viewer passes complete pictures to the decoder in order. A one-frame queue after decoding discards late presentations. See [GStreamer appsrc](https://gstreamer.freedesktop.org/documentation/app/appsrc.html) and [waylandsink](https://gstreamer.freedesktop.org/documentation/waylandsink/index.html).

## Requirements

The x64 preview includes the .NET runtime. Use a recent glibc Linux distribution with a working Wayland [ScreenCast portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.ScreenCast.html), PipeWire, [libportal](https://libportal.org/method.Portal.create_screencast_session.html), GLib and GStreamer. These system components and codecs are not bundled.

Check the local GStreamer plugins with `gst-inspect-1.0` for each name. Both roles use `queue` and `h264parse`. The host needs `pipewiresrc` with the `keepalive-time` property, `identity` and `appsink`. The viewer needs `appsrc` and `waylandsink`.

- **Software** uses `videoconvertscale`, [capssetter](https://gstreamer.freedesktop.org/documentation/debug/capssetter.html) and [x264enc](https://gstreamer.freedesktop.org/documentation/x264/index.html) on the host, [openh264dec](https://gstreamer.freedesktop.org/documentation/openh264/openh264dec.html) and `videoconvert` on the viewer.
- **Hardware** is selected by omitting `--software`. It needs `vapostproc` and a compatible VA driver. The host needs [vah264enc](https://gstreamer.freedesktop.org/documentation/va/vah264enc.html) with H.264 CBR encoding. The viewer needs [vah264dec](https://gstreamer.freedesktop.org/documentation/va/vah264dec.html). Hardware still needs validation on a physical GPU. A missing plugin or incompatible driver stops the session.

## Scope

The stream carries SDR H.264 4:2:0 at up to 1920 × 1080 and approximately 60 fps, with a 16 Mbit/s target. Actual performance depends on desktop activity, the driver, CPU and network. The cursor is embedded. The helper keeps one replaceable raw frame, passes every encoded picture in order and leaves the capture buffers in the GStreamer process. Neither zero-copy capture nor a physical-device frame rate has been verified. The Windows 4K HEVC measurements do not apply to this preview.

## Build from source

Install the .NET 10 SDK, a C11 compiler, make, pkg-config, and development files for libportal and gstreamer-app-1.0. Run `make -C Linux` from the repository root. The local build in `Linux/bin/lan-share` uses the installed .NET 10 runtime. Run the common tests with `dotnet run --project Tests/LanShare.Tests.csproj -c Release`.
