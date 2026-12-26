using System.Runtime.CompilerServices;

namespace EndoraReplay.Tester.Video;

/// <summary>
/// A picture in 32-bit BGRA (one uint per pixel, 0xAARRGGBB, alpha ignored), the layout WPF's Bgr32 bitmaps use.
/// </summary>
public sealed class Frame
{
    public const int DefaultWidth = 960;
    public const int DefaultHeight = 540;

    public Frame(int width = DefaultWidth, int height = DefaultHeight)
    {
        Width = width;
        Height = height;
        Pixels = new uint[width * height];
    }

    public int Width { get; }
    public int Height { get; }
    public uint[] Pixels { get; }

    public Span<uint> Row(int y) => Pixels.AsSpan(y * Width, Width);

    public void CopyTo(Frame other)
    {
        if (other.Width == Width && other.Height == Height) Pixels.CopyTo(other.Pixels, 0);
        else Scale.Into(this, other, 0, 0, other.Width, other.Height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Rgb(int r, int g, int b) =>
        0xFF000000u | ((uint)Math.Clamp(r, 0, 255) << 16) | ((uint)Math.Clamp(g, 0, 255) << 8) | (uint)Math.Clamp(b, 0, 255);

    /// <summary>Rec. 709 luma, 0-255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Luma(uint c) => (int)((((c >> 16) & 0xFF) * 54 + ((c >> 8) & 0xFF) * 183 + (c & 0xFF) * 19) >> 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Lerp(uint a, uint b, int t256)
    {
        var it = 256 - t256;
        var r = ((((a >> 16) & 0xFF) * (uint)it) + (((b >> 16) & 0xFF) * (uint)t256)) >> 8;
        var g = ((((a >> 8) & 0xFF) * (uint)it) + (((b >> 8) & 0xFF) * (uint)t256)) >> 8;
        var bl = (((a & 0xFF) * (uint)it) + ((b & 0xFF) * (uint)t256)) >> 8;
        return 0xFF000000u | (r << 16) | (g << 8) | bl;
    }

    /// <summary>Average luma over a sparse grid of pixels, 0-255. Used to spot black frames.</summary>
    public double MeanLuma()
    {
        long sum = 0;
        var n = 0;
        for (var y = 4; y < Height; y += 16)
        {
            var row = y * Width;
            for (var x = 4; x < Width; x += 16)
            {
                sum += Luma(Pixels[row + x]);
                n++;
            }
        }
        return n == 0 ? 0 : (double)sum / n;
    }
}

/// <summary>Picture scaling.</summary>
public static class Scale
{
    /// <summary>Scales <paramref name="src"/> into a rectangle of <paramref name="dst"/>: exact 1:1 and 2:1 box filters, otherwise bilinear.</summary>
    public static void Into(Frame src, Frame dst, int dx, int dy, int dw, int dh)
    {
        if (dw <= 0 || dh <= 0) return;
        if (dw == src.Width && dh == src.Height)
        {
            for (var y = 0; y < dh; y++)
            {
                var ty = dy + y;
                if (ty < 0 || ty >= dst.Height) continue;
                var x0 = Math.Max(0, -dx);
                var x1 = Math.Min(dw, dst.Width - dx);
                if (x1 > x0) src.Pixels.AsSpan(y * src.Width + x0, x1 - x0).CopyTo(dst.Pixels.AsSpan(ty * dst.Width + dx + x0));
            }
            return;
        }
        if (dw * 2 == src.Width && dh * 2 == src.Height)
        {
            Parallel.For(0, dh, y =>
            {
                var ty = dy + y;
                if (ty < 0 || ty >= dst.Height) return;
                var s0 = 2 * y * src.Width;
                var s1 = s0 + src.Width;
                var p = src.Pixels;
                for (var x = 0; x < dw; x++)
                {
                    var tx = dx + x;
                    if (tx < 0 || tx >= dst.Width) continue;
                    var a = p[s0 + 2 * x];
                    var b = p[s0 + 2 * x + 1];
                    var c = p[s1 + 2 * x];
                    var d = p[s1 + 2 * x + 1];
                    var r = (((a >> 16) & 0xFF) + ((b >> 16) & 0xFF) + ((c >> 16) & 0xFF) + ((d >> 16) & 0xFF)) >> 2;
                    var g = (((a >> 8) & 0xFF) + ((b >> 8) & 0xFF) + ((c >> 8) & 0xFF) + ((d >> 8) & 0xFF)) >> 2;
                    var bl = ((a & 0xFF) + (b & 0xFF) + (c & 0xFF) + (d & 0xFF)) >> 2;
                    dst.Pixels[ty * dst.Width + tx] = 0xFF000000u | (r << 16) | (g << 8) | bl;
                }
            });
            return;
        }
        Parallel.For(0, dh, y =>
        {
            var ty = dy + y;
            if (ty < 0 || ty >= dst.Height) return;
            var fy = (y + 0.5) * src.Height / dh - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, src.Height - 1);
            var y1 = Math.Min(y0 + 1, src.Height - 1);
            var wy = (int)((fy - Math.Floor(fy)) * 256);
            if (fy < 0) wy = 0;
            for (var x = 0; x < dw; x++)
            {
                var tx = dx + x;
                if (tx < 0 || tx >= dst.Width) continue;
                var fx = (x + 0.5) * src.Width / dw - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, src.Width - 1);
                var x1 = Math.Min(x0 + 1, src.Width - 1);
                var wx = fx < 0 ? 0 : (int)((fx - Math.Floor(fx)) * 256);
                var top = Frame.Lerp(src.Pixels[y0 * src.Width + x0], src.Pixels[y0 * src.Width + x1], wx);
                var bottom = Frame.Lerp(src.Pixels[y1 * src.Width + x0], src.Pixels[y1 * src.Width + x1], wx);
                dst.Pixels[ty * dst.Width + tx] = Frame.Lerp(top, bottom, wy);
            }
        });
    }
}
