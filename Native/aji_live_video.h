#ifndef AJI_LIVE_VIDEO_H
#define AJI_LIVE_VIDEO_H
#include <d3d11.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif
typedef struct aji_live_encoder aji_live_encoder;
typedef struct aji_live_decoder aji_live_decoder;

/* Windows live-video ABI. Each instance is used by one caller at a time.
 * A packet is one complete Annex-B HEVC access unit. S_FALSE means no output. */
typedef struct aji_live_video_api {
    HRESULT (*create_encoder)(ID3D11Device *, int width, int height, int fps,
                              int bits_per_second, aji_live_encoder **);
    void (*destroy_encoder)(aji_live_encoder *);
    /* Borrowed until submit or the next acquire. The encoder owns the surface
     * afterwards and keeps it alive until NVENC finishes reading it. */
    HRESULT (*acquire)(aji_live_encoder *, ID3D11Texture2D **bgra);
    HRESULT (*submit)(aji_live_encoder *, int64_t pts);
    HRESULT (*receive)(aji_live_encoder *, uint8_t *, int capacity, int *size, int64_t *pts);
    HRESULT (*create_decoder)(ID3D11Device *, int max_width, int max_height, aji_live_decoder **);
    void (*destroy_decoder)(aji_live_decoder *);
    /* The AYUV texture and array slice are borrowed until the next decode.
     * Submit reads on the same D3D11 immediate context before returning it. */
    HRESULT (*decode)(aji_live_decoder *, const uint8_t *, int size, ID3D11Texture2D **,
                      unsigned *slice, int *width, int *height);
} aji_live_video_api;

typedef const aji_live_video_api *(*aji_live_get_api_fn)(unsigned version);
#ifdef __cplusplus
}
#endif
#endif
