using System;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// The mouse pointer as a picture with transparency
    /// </summary>
    static class PointerShape
    {
        const uint Black = 0xff000000;
        const uint White = 0xffffffff;

        /// <summary>
        /// Convert a pointer of the desktop duplication to BGRA with (straight) alpha.
        /// Pixels that invert the screen (ex: the text pointer) can't be drawn like that: they are black with a white outline.
        /// </summary>
        /// <param name="data">The shape</param>
        /// <param name="type">1 = monochrome, 2 = color, 4 = masked color</param>
        /// <param name="width">The width</param>
        /// <param name="height">The height of the data (monochrome shapes have two masks)</param>
        /// <param name="pitch">Bytes per row</param>
        /// <param name="outHeight">The height of the pointer</param>
        /// <returns>The pixels, two larger than the pointer in both directions: it begins at 1, 1 (room for the outline)</returns>
        public static uint[] Get(ReadOnlySpan<Byte> data, uint type, int width, int height, int pitch, out int outHeight)
        {
            var h = type == 1 ? height / 2 : height;
            outHeight = h;
            var w = width + 2;
            var to = new uint[w * (h + 2)];
            var invert = new bool[to.Length];
            var any = false;
            for (int y = 0; y < h; ++y)
            {
                for (int x = 0; x < width; ++x)
                {
                    var i = (y + 1) * w + x + 1;
                    if (type == 1)
                    {
                        var bit = 0x80 >> (x & 7);
                        var and = (data[y * pitch + (x >> 3)] & bit) != 0;
                        var xor = (data[(y + h) * pitch + (x >> 3)] & bit) != 0;
                        if (!and)
                            to[i] = xor ? White : Black;
                        else
                            any |= invert[i] = xor;
                        continue;
                    }
                    var c = BitConverter.ToUInt32(data.Slice(y * pitch + x * 4, 4));
                    if (type != 4)
                        to[i] = c;
                    else if ((c >> 24) == 0)
                        to[i] = c | Black;
                    else
                        any |= invert[i] = (c & 0xffffff) != 0;
                }
            }
            if (!any)
                return to;
            for (int i = 0; i < to.Length; ++i)
            {
                if (invert[i])
                {
                    to[i] = Black;
                    continue;
                }
                if (to[i] >> 24 != 0)
                    continue;
                int x = i % w, y = i / w;
                for (int dy = -1; dy <= 1; ++dy)
                    for (int dx = -1; dx <= 1; ++dx)
                        if ((x + dx >= 0) && (x + dx < w) && (y + dy >= 0) && (y + dy < h + 2) && invert[(y + dy) * w + x + dx])
                            to[i] = White;
            }
            return to;
        }

        /// <summary>
        /// Draw a pointer on a picture (both BGRA)
        /// </summary>
        /// <param name="to">The picture</param>
        /// <param name="toWidth">The width of the picture</param>
        /// <param name="toHeight">The height of the picture</param>
        /// <param name="toPitch">Bytes per row of the picture</param>
        /// <param name="from">The pointer, see <see cref="Get"/></param>
        /// <param name="width">The width of the pointer pixels</param>
        /// <param name="height">The height of the pointer pixels</param>
        /// <param name="left">Where to draw it, may be outside the picture</param>
        /// <param name="top">Where to draw it, may be outside the picture</param>
        public static unsafe void Draw(Byte* to, int toWidth, int toHeight, int toPitch, ReadOnlySpan<uint> from, int width, int height, int left, int top)
        {
            for (int y = Math.Max(0, -top); (y < height) && ((y + top) < toHeight); ++y)
            {
                var row = to + (long)(y + top) * toPitch;
                for (int x = Math.Max(0, -left); (x < width) && ((x + left) < toWidth); ++x)
                {
                    var c = from[y * width + x];
                    var a = c >> 24;
                    if (a == 0)
                        continue;
                    var p = row + (x + left) * 4;
                    for (int k = 0; k < 3; ++k)
                        p[k] = (Byte)((((c >> (k * 8)) & 0xff) * a + p[k] * (255 - a) + 127) / 255);
                }
            }
        }
    }
}
