#include "../Native/StillText.h"
#include <cassert>

int main() {
    // Padded rows and a partial tile at the right edge of a desktop.
    uint32_t image[8 * 64]{};
    for (unsigned y = 0; y < 8; ++y)
        for (unsigned x = 0; x < 48; ++x)
            image[64*y+x] = 0xff000000u + 48*y+x;
    assert(!StillTextTile(image, 64, 48, 8));
    for (unsigned y = 0; y < 8; ++y)
        for (unsigned x = 0; x < 48; x += 3)
            image[64*y+x] = 0xffffffffu;
    assert(StillTextTile(image, 64, 48, 8) == 254);
    for (unsigned i = 0; i < 8*64; ++i) image[i] = i%16;
    assert(StillTextTile(image, 64, 64, 8) == 255);

    // Masking a noisy tile must leave the next, partial text tile intact.
    uint32_t packed[69 * 7]{};
    for (unsigned y = 0; y < 7; ++y)
        for (unsigned x = 0; x < 69; ++x)
            packed[69*y+x] = x < 64 ? 0xff000000u + 64*y+x : 0xff123456u;
    assert(MaskStillText(packed, 69, 7));
    for (unsigned i = 0; i < 69*7; ++i)
        assert(packed[i] == (i%69 < 64 ? 0 : 0xff123456u));
}
