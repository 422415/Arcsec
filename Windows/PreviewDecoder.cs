using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LanShare;

internal static class PreviewDecoder
{
    public static Bitmap Decode(ReadOnlyMemory<byte> jpeg)
    {
        CheckDimensions(jpeg.Span);
        using var stream = MemoryMarshal.TryGetArray(jpeg, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(jpeg.ToArray(), writable: false);
        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
        if (image.Width > Session.MaximumWidth || image.Height > Session.MaximumHeight)
            throw new InvalidDataException("The preview dimensions are too large.");
        return new Bitmap(image);
    }

    private static void CheckDimensions(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xff || jpeg[1] != 0xd8)
            throw new InvalidDataException("The preview is not a JPEG image.");
        for (int offset = 2; offset + 3 < jpeg.Length;)
        {
            if (jpeg[offset++] != 0xff)
                break;
            while (offset < jpeg.Length && jpeg[offset] == 0xff)
                offset++;
            if (offset + 2 >= jpeg.Length)
                break;
            var marker = jpeg[offset++];
            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[offset..]);
            if (length < 2 || offset + length > jpeg.Length)
                break;
            if (marker is 0xc0 or 0xc2 && length >= 8)
            {
                var height = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 3)..]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(offset + 5)..]);
                if (width is > 0 and <= Session.MaximumWidth && height is > 0 and <= Session.MaximumHeight)
                    return;
                break;
            }
            if (marker is 0xda or 0xd9)
                break;
            offset += length;
        }
        throw new InvalidDataException("The preview dimensions are invalid.");
    }
}
