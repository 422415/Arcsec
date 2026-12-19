using System.IO.Compression;

namespace LanShare;

internal static class StillText
{
    // The host owns this BGRA buffer until the next idle update.
    internal static int Compress(Span<byte> image, int width, Span<byte> packet)
    {
        if (BrotliEncoder.TryCompress(image, packet, out int bytes, quality: 1, window: 22))
            return bytes;

        // Keep the original small palettes when the extra anti-aliased
        // tiles overflow the packet. Use the same confirmed image.
        int stride = width * 4, height = image.Length / stride;
        bool removed = false, retained = false;
        for (int y = 0; y < height; y += 8)
        for (int x = 0; x < width; x += 64)
        {
            int start = y * stride + x * 4;
            byte flag = image[start + 3];
            if (flag == 0) continue;
            if (flag != 254) { retained = true; continue; }
            removed = true;
            int length = Math.Min(64, width - x) * 4;
            for (int row = 0; row < Math.Min(8, height - y); ++row, start += stride)
                image.Slice(start, length).Clear();
        }
        return removed && retained && BrotliEncoder.TryCompress(image, packet, out bytes, quality: 1, window: 22)
            ? bytes : 0;
    }
}
