#pragma once
#include <algorithm>
#include <cstdint>

inline constexpr unsigned DetailWidth = 64, DetailHeight = 8;

// The shader and CPU use the same palette hash. A collision can admit
// extra pixels, but the pixels we send are always the exact source RGB.
// Both flags mean covered to the viewer, which ignores alpha for RGB.
// The host can drop the extra glyphs (254) to fit a bounded packet.
inline uint8_t StillTextTile(const uint32_t* src, unsigned pitch, unsigned width, unsigned height) {
    uint16_t palette[256]{};
    unsigned colors = 0;
    bool flat = false;
    const unsigned background = (width * height + 2) / 3;
    for (unsigned y = 0; y < height; ++y) {
        const auto* row = src + y * pitch;
        for (unsigned x = 0; x < width; ++x) {
            // Anti-aliased glyphs have many edge colors against a common
            // background. Accept them once one color covers a third of the tile.
            auto& count = palette[(row[x] * 2654435761u) >> 24];
            if (++count == background) flat = true;
            colors += count == 1;
            if (flat && colors > 32) return 254;
        }
    }
    return colors <= 32 ? 255 : 0;
}

// Work in place on tightly packed BGRA. Each tile's first alpha byte
// tells the viewer whether it can replace the corresponding video pixels.
inline bool MaskStillText(uint32_t* pixels, unsigned width, unsigned height) {
    bool any = false;
    for (unsigned y = 0; y < height; y += DetailHeight) {
        for (unsigned x = 0; x < width; x += DetailWidth) {
            auto* tile = pixels + y * width + x;
            const auto w = std::min(DetailWidth, width - x), h = std::min(DetailHeight, height - y);
            const auto flag = StillTextTile(tile, width, w, h);
            if (flag) {
                *tile = (*tile & 0x00ffffffu) | (uint32_t(flag) << 24);
                any = true;
            } else {
                for (unsigned j = 0; j < h; ++j)
                    std::fill_n(tile + j * width, w, 0u);
            }
        }
    }
    return any;
}
