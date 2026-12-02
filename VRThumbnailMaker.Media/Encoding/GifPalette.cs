using FFmpeg.AutoGen;
using VRThumbnailMaker.Core.Models;

namespace VRThumbnailMaker.Media.Encoding;

internal static unsafe class GifPalette
{
    private static readonly int[] Bayer = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    internal static void Map(BgraFrame input, AVFrame* output, int colors, bool dither)
    {
        const int bins = 32 * 32 * 32;
        var histogram = new int[bins];
        var pixels = input.Pixels;
        for (var i = 0; i < pixels.Length; i += 4)
            histogram[Bucket(pixels[i + 2], pixels[i + 1], pixels[i])]++;

        var selected = Enumerable.Range(0, bins).Where(index => histogram[index] != 0)
            .OrderByDescending(index => histogram[index]).Take(colors).ToArray();
        var palette = (uint*)output->data[1];
        var lookup = new short[bins];
        Array.Fill(lookup, (short)-1);
        for (var i = 0; i < 256; i++)
        {
            var color = selected[Math.Min(i, selected.Length - 1)];
            palette[i] = 0xff000000u | (uint)(R(color) << 16 | G(color) << 8 | B(color));
            if (i < selected.Length) lookup[color] = (short)i;
        }
        for (var y = 0; y < input.Height; y++)
            for (var x = 0; x < input.Width; x++)
            {
                var offset = y * input.Stride + x * 4;
                var adjustment = dither ? Bayer[(y & 3) * 4 + (x & 3)] - 8 : 0;
                var key = Bucket(Math.Clamp(pixels[offset + 2] + adjustment, 0, 255),
                    Math.Clamp(pixels[offset + 1] + adjustment, 0, 255), Math.Clamp(pixels[offset] + adjustment, 0, 255));
                var index = lookup[key];
                if (index < 0)
                {
                    var nearest = int.MaxValue;
                    for (short i = 0; i < selected.Length; i++)
                    {
                        var candidate = selected[i];
                        var r = R(key) - R(candidate);
                        var g = G(key) - G(candidate);
                        var b = B(key) - B(candidate);
                        var distance = 2 * r * r + 4 * g * g + b * b;
                        if (distance >= nearest) continue;
                        nearest = distance;
                        index = i;
                    }
                    lookup[key] = index;
                }
                output->data[0][y * output->linesize[0] + x] = (byte)index;
            }
    }

    private static int Bucket(int r, int g, int b) => (r >> 3) << 10 | (g >> 3) << 5 | b >> 3;
    private static int R(int index) => Expand(index >> 10);
    private static int G(int index) => Expand((index >> 5) & 31);
    private static int B(int index) => Expand(index & 31);
    private static int Expand(int component) => component << 3 | component >> 2;
}
