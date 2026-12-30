# Arcsec for Linux

Share one monitor from an attended Wayland session or view an H.264 stream on a Wayland desktop. Both directions are **view only**. They use a single invitation and the same private IPv4, certificate pinning, TLS framing and frame size limits as Windows. The Linux app cannot send or grant input control, reconnect unattended or start a virtual monitor.

## Run a session

Open `./Arcsec.Linux` from the extracted folder in your Wayland session. Use a trusted local network. The host needs an approved inbound TCP path on port 49321 from the viewer. Arcsec leaves services and firewall rules unchanged.

1. Check the address under **This PC**. Use **Settings → Local network** to refresh or select another address. Enable **Use software video** if your driver lacks VA-API support. Arcsec saves the video choice for future desktop sessions.
2. On the host choose **Share this PC**, enter the viewer’s local IP address and select **Create invitation**. Send the host address and copied code privately. The code expires in two minutes.
3. On the viewer choose **Connect** and enter the host address and code. On a Windows viewer, open **Use an invitation code** and choose **Join once**.
4. Check the viewer address on the host. Click **Choose screen** and select a monitor in the desktop picker within 30 seconds. Use **Stop** to cancel or end a session.

## Terminal commands

You can also use the graphical user’s terminal. The commands use hardware video unless you pass `--software`.

1. In the extracted directory, run `./Arcsec.Linux host HOST_PRIVATE_IP VIEWER_PRIVATE_IP --software`. For example, `./Arcsec.Linux host 192.168.1.20 192.168.1.35 --software` listens on .20 and accepts the specified viewer on .35. Share the short-lived invitation privately.
2. In Arcsec on the Windows viewer, use **Connect** with the host address and invitation. The viewer must be able to decode H.264.
3. Check the viewer address on the host. Type `yes` and choose one monitor in the desktop picker within 30 seconds. Declining sends no picture. The desktop portal manages screen selection.
4. Press Ctrl+C on the host or end sharing from the portal. Closing the viewer also ends the session. Start a new invitation to share again or after a display configuration change.

## View from Linux

On the host, create a one-time invitation for the viewer's address. On Windows, select **Standard video** in **Settings → Windows video**, then open **Invite on local network** in **Share this PC**. JPEG fallback and HEVC are unavailable on this viewer. The Linux host uses H.264 automatically.

Run `./Arcsec.Linux view HOST_PRIVATE_IP --software`. Paste the invitation at the prompt. Leave the terminal open and press Ctrl+C there to disconnect. The viewer passes complete pictures to the decoder in order. A one-frame queue after decoding discards late presentations. See [GStreamer appsrc](https://gstreamer.freedesktop.org/documentation/app/appsrc.html) and [waylandsink](https://gstreamer.freedesktop.org/documentation/waylandsink/index.html).

## Requirements

The x64 preview includes the .NET runtime. The desktop interface requires GTK 4 and its standard SVG loader. The terminal commands work without the GTK interface. Use a recent glibc Linux distribution with a working Wayland [ScreenCast portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.ScreenCast.html), PipeWire, [libportal](https://libportal.org/method.Portal.create_screencast_session.html), GLib and GStreamer. These system components and codecs are not bundled.

Check the local GStreamer plugins with `gst-inspect-1.0` for each name. Both roles use `queue` and `h264parse`. The host needs `pipewiresrc` with the `keepalive-time` property, `identity` and `appsink`. The viewer needs `appsrc` and `waylandsink`.

- **Software** uses `videoconvertscale`, [capssetter](https://gstreamer.freedesktop.org/documentation/debug/capssetter.html) and [x264enc](https://gstreamer.freedesktop.org/documentation/x264/index.html) on the host, [openh264dec](https://gstreamer.freedesktop.org/documentation/openh264/openh264dec.html) and `videoconvert` on the viewer.
- **Hardware** is selected by omitting `--software`. It needs `vapostproc` and a compatible VA driver. The host needs [vah264enc](https://gstreamer.freedesktop.org/documentation/va/vah264enc.html) with H.264 CBR encoding. The viewer needs [vah264dec](https://gstreamer.freedesktop.org/documentation/va/vah264dec.html). Hardware still needs validation on a physical GPU. A missing plugin or incompatible driver stops the session.

## Scope

The stream carries SDR H.264 4:2:0 at up to 1920 × 1080 and approximately 60 fps, with a 16 Mbit/s target. Actual performance depends on desktop activity, the driver, CPU and network. The cursor is embedded. The helper keeps one replaceable raw frame, passes every encoded picture in order and leaves the capture buffers in the GStreamer process. Neither zero-copy capture nor a physical-device frame rate has been verified. The Windows 4K HEVC measurements do not apply to this preview.

## Build from source

Install the .NET 10 SDK, a C11 compiler, make, pkg-config, and development files for libportal and gstreamer-app-1.0. Run `make -C Linux` from the repository root. The local build in `Linux/bin/arcsec` uses the installed .NET 10 runtime. Run the common tests with `dotnet run --project Tests/Arcsec.Tests.csproj -c Release`.
