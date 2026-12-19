#include <gst/app/gstappsrc.h>
#include <stdio.h>

// appsrc calls this on its streaming thread. Read exactly one complete
// picture per request and keep the decoder's reference chain in order.
static void picture(GstAppSrc *source, guint requested, gpointer unused)
{
    guint32 header;
    size_t count = fread(&header, 1, sizeof header, stdin);
    if (!count && feof(stdin)) {
        gst_app_src_end_of_stream(source);
        return;
    }
    if (count != sizeof header) {
        GST_ELEMENT_ERROR(source, STREAM, FAILED, ("Truncated picture header"), (NULL));
        return;
    }
    guint32 length = GUINT32_FROM_BE(header);
    if (!length || length > 4 * 1024 * 1024) {
        GST_ELEMENT_ERROR(source, STREAM, FAILED, ("Invalid picture size"), (NULL));
        return;
    }
    GstBuffer *buffer = gst_buffer_new_allocate(NULL, length, NULL);
    GstMapInfo map;
    if (!buffer || !gst_buffer_map(buffer, &map, GST_MAP_WRITE)) {
        if (buffer) gst_buffer_unref(buffer);
        GST_ELEMENT_ERROR(source, RESOURCE, NO_SPACE_LEFT, ("Cannot allocate a picture"), (NULL));
        return;
    }
    count = fread(map.data, 1, length, stdin);
    gst_buffer_unmap(buffer, &map);
    if (count != length) {
        gst_buffer_unref(buffer);
        GST_ELEMENT_ERROR(source, STREAM, FAILED, ("Truncated picture"), (NULL));
        return;
    }
    gst_app_src_push_buffer(source, buffer);
}

int main(int argc, char **argv)
{
    g_set_application_name("Arcsec");
    gst_init(NULL, NULL);
    gboolean software = argc == 2 && g_str_equal(argv[1], "--software");
    // A late presentation can be discarded only after decoding. The
    // single raw slot prevents a blocked compositor from accumulating lag.
    g_autofree char *pipeline = g_strdup_printf(
        "appsrc name=stream is-live=true format=time do-timestamp=true "
        "caps=video/x-h264,stream-format=byte-stream,alignment=au ! h264parse ! "
        "video/x-h264,width=[1,1920],height=[1,1088] ! %s ! "
        "queue max-size-buffers=1 max-size-time=0 max-size-bytes=0 leaky=downstream ! "
        "%s ! waylandsink sync=false enable-last-sample=false",
        software ? "openh264dec" : "vah264dec", software ? "videoconvert" : "vapostproc");
    GError *error = NULL;
    GstElement *video = gst_parse_launch_full(pipeline, NULL, GST_PARSE_FLAG_FATAL_ERRORS, &error);
    if (error) {
        g_printerr("%s\n", error->message);
        return 1;
    }
    GstElement *source = gst_bin_get_by_name(GST_BIN(video), "stream");
    GstAppSrcCallbacks callbacks = { .need_data = picture };
    gst_app_src_set_callbacks(GST_APP_SRC(source), &callbacks, NULL, NULL);
    gst_object_unref(source);
    GstBus *bus = gst_element_get_bus(video);
    if (gst_element_set_state(video, GST_STATE_PLAYING) == GST_STATE_CHANGE_FAILURE) {
        g_printerr("Cannot start the video decoder or Wayland window.\n");
        return 1;
    }
    GstMessage *msg = gst_bus_timed_pop_filtered(bus, GST_CLOCK_TIME_NONE, GST_MESSAGE_ERROR | GST_MESSAGE_EOS);
    if (GST_MESSAGE_TYPE(msg) == GST_MESSAGE_ERROR) {
        gst_message_parse_error(msg, &error, NULL);
        g_printerr("%s\n", error->message);
        return 1; // The streaming thread may still be blocked on the parent pipe.
    }
    gst_message_unref(msg);
    gst_element_set_state(video, GST_STATE_NULL);
    gst_object_unref(bus);
    gst_object_unref(video);
    return 0;
}
