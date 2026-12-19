#include <gio/gio.h>
#include <gst/app/gstappsink.h>
#include <libportal/portal.h>
#include <stdio.h>
#include <unistd.h>

// Only compressed pictures cross the process boundary. Keep the raw queue
// replaceable, and never drop an encoded reference picture under pressure.
static GMainLoop *loop;
static XdpSession *session;
static GstElement *pipeline;
static gboolean software;
static gboolean ready;
static gboolean failed;
static int remote_fd = -1;

static GstFlowReturn picture(GstAppSink *sink, gpointer unused)
{
    GstSample *sample = gst_app_sink_pull_sample(sink);
    if (!sample) return GST_FLOW_EOS;
    GstBuffer *buffer = gst_sample_get_buffer(sample);
    GstMapInfo map;
    gboolean ok = FALSE;
    if (gst_buffer_map(buffer, &map, GST_MAP_READ)) {
        if (map.size && map.size <= 4 * 1024 * 1024) {
            guint32 size = GUINT32_TO_BE(map.size);
            ok = (ready || fwrite("AVC1", 1, 4, stdout) == 4) &&
                fwrite(&size, sizeof size, 1, stdout) == 1 &&
                fwrite(map.data, 1, map.size, stdout) == map.size && fflush(stdout) == 0;
            ready = TRUE;
        }
        gst_buffer_unmap(buffer, &map);
    }
    gst_sample_unref(sample);
    // PipeWire can supply variable-rate frames with no duration. Pace the
    // next raw dequeue after sending this picture. A slow encoder or socket
    // leaves only the latest raw buffer in the leaky queue.
    static gint64 next;
    gint64 now = g_get_monotonic_time();
    if (next > now) g_usleep(next - now);
    next = MAX(now, next) + G_TIME_SPAN_SECOND / 60;
    return ok ? GST_FLOW_OK : GST_FLOW_ERROR;
}

static void fail(GError *error)
{
    failed = TRUE;
    g_printerr("%s\n", error->message);
    g_error_free(error);
    g_main_loop_quit(loop);
}

static gboolean message(GstBus *bus, GstMessage *msg, gpointer unused)
{
    if (GST_MESSAGE_TYPE(msg) == GST_MESSAGE_ERROR) {
        GError *error = NULL;
        gst_message_parse_error(msg, &error, NULL);
        fail(error);
        return G_SOURCE_REMOVE;
    }
    if (GST_MESSAGE_TYPE(msg) == GST_MESSAGE_EOS) {
        g_main_loop_quit(loop);
        return G_SOURCE_REMOVE;
    }
    return G_SOURCE_CONTINUE;
}

static void start_video(const char *source)
{
    const char *encoder = software
        ? "videoconvertscale ! video/x-raw,format=I420,"
          "width=[2,1920,2],height=[2,1080,2],pixel-aspect-ratio=1/1,colorimetry=bt709 ! "
          // With PipeWire's variable 0/1 rate x264 otherwise signals a
          // nanosecond clock as a billion fps. Set a nominal rate for the
          // encoder only. There is no frame duplication on an idle desktop.
          "capssetter caps=video/x-raw,framerate=60/1 ! "
          "x264enc tune=zerolatency bframes=0 key-int-max=120 bitrate=16000 speed-preset=veryfast"
        : "vapostproc ! video/x-raw(memory:VAMemory),format=NV12,"
          "width=[2,1920,2],height=[2,1080,2],pixel-aspect-ratio=1/1,colorimetry=bt709 ! "
          "vah264enc b-frames=0 key-int-max=120 bitrate=16000 rate-control=cbr";
    // Constrain pixel aspect on the capture side too. With only the output
    // constrained, PipeWire can fixate the driver's range at 1/INT_MAX,
    // overflowing the scaler's aspect-ratio calculation.
    g_autofree char *description = g_strdup_printf(
        "%s ! video/x-raw(ANY),pixel-aspect-ratio=1/1 ! "
        "queue leaky=downstream max-size-buffers=1 max-size-time=0 max-size-bytes=0 ! "
        "identity drop-buffer-flags=corrupted ! %s ! h264parse config-interval=-1 ! "
        "video/x-h264,stream-format=byte-stream,alignment=au ! "
        "appsink name=encoded sync=false enable-last-sample=false max-buffers=1", source, encoder);
    GError *error = NULL;
    pipeline = gst_parse_launch_full(description, NULL, GST_PARSE_FLAG_FATAL_ERRORS, &error);
    if (error) { fail(error); return; }

    GstElement *sink = gst_bin_get_by_name(GST_BIN(pipeline), "encoded");
    GstAppSinkCallbacks callbacks = { .new_sample = picture };
    gst_app_sink_set_callbacks(GST_APP_SINK(sink), &callbacks, NULL, NULL);
    gst_object_unref(sink);
    GstBus *bus = gst_element_get_bus(pipeline);
    gst_bus_add_watch(bus, message, NULL);
    gst_object_unref(bus);
    if (gst_element_set_state(pipeline, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE) {
        g_printerr("The capture pipeline failed to start.\n");
        g_main_loop_quit(loop);
    }
}

static void screen_selected(GObject *object, GAsyncResult *result, gpointer unused)
{
    GError *error = NULL;
    if (!xdp_session_start_finish(session, result, &error)) { fail(error); return; }
    g_autoptr(GVariant) streams = xdp_session_get_streams(session);
    if (!streams || g_variant_n_children(streams) != 1) {
        g_printerr("Select exactly one monitor.\n");
        g_main_loop_quit(loop);
        return;
    }
    guint32 node;
    g_variant_get_child(streams, 0, "(u@a{sv})", &node, NULL);
    remote_fd = xdp_session_open_pipewire_remote(session);
    if (remote_fd < 0) {
        g_printerr("Unable to open the portal PipeWire connection.\n");
        g_main_loop_quit(loop);
        return;
    }
    // Keep the existing viewer's six-second read timeout alive on quiet desktops.
    g_autofree char *source = g_strdup_printf(
        "pipewiresrc fd=%d path=%u keepalive-time=1000", remote_fd, node);
    start_video(source);
}

static void created(GObject *object, GAsyncResult *result, gpointer unused)
{
    GError *error = NULL;
    session = xdp_portal_create_screencast_session_finish(XDP_PORTAL(object), result, &error);
    if (!session) { fail(error); return; }
    g_signal_connect_swapped(session, "closed", G_CALLBACK(g_main_loop_quit), loop);
    xdp_session_start(session, NULL, NULL, screen_selected, NULL);
}

int main(int argc, char **argv)
{
    software = argc == 2 && g_str_equal(argv[1], "--software");
    g_set_application_name("Arcsec");
    gst_init(NULL, NULL);
    loop = g_main_loop_new(NULL, FALSE);
    g_autoptr(XdpPortal) portal = xdp_portal_new();
    xdp_portal_create_screencast_session(portal, XDP_OUTPUT_MONITOR, XDP_SCREENCAST_FLAG_NONE,
        XDP_CURSOR_MODE_EMBEDDED, XDP_PERSIST_MODE_NONE, NULL, NULL, created, NULL);
    g_main_loop_run(loop);
    if (session) xdp_session_close(session);
    if (pipeline) {
        gst_element_set_state(pipeline, GST_STATE_NULL);
        gst_object_unref(pipeline);
    }
    if (remote_fd >= 0) close(remote_fd);
    g_clear_object(&session);
    g_main_loop_unref(loop);
    return ready && !failed ? 0 : 1;
}
