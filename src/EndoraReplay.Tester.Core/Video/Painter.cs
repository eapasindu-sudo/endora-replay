namespace EndoraReplay.Tester.Video;

public enum TextAlign { Left, Center, Right }

/// <summary>Simple drawing on a <see cref="Frame"/>: rectangles, gradients, circles and anti-aliased text.</summary>
public static class Painter
{
    private static readonly byte[] Glyphs = Decode();

    private static byte[] Decode()
    {
        var packed = Convert.FromBase64String(FontData.Glyphs);
        var a = new byte[packed.Length * 2];
        for (var i = 0; i < packed.Length; i++)
        {
            a[2 * i] = (byte)((packed[i] >> 4) * 17);
            a[2 * i + 1] = (byte)((packed[i] & 0xF) * 17);
        }
        return a;
    }

    public static void Fill(Frame f, uint color) => f.Pixels.AsSpan().Fill(color);

    public static void FillRect(Frame f, int x, int y, int w, int h, uint color)
    {
        var x0 = Math.Max(0, x);
        var y0 = Math.Max(0, y);
        var x1 = Math.Min(f.Width, x + w);
        var y1 = Math.Min(f.Height, y + h);
        if (x1 <= x0) return;
        for (var yy = y0; yy < y1; yy++) f.Pixels.AsSpan(yy * f.Width + x0, x1 - x0).Fill(color);
    }

    /// <summary>Blends a rectangle of <paramref name="color"/> at opacity 0-256.</summary>
    public static void BlendRect(Frame f, int x, int y, int w, int h, uint color, int opacity256)
    {
        var x0 = Math.Max(0, x);
        var y0 = Math.Max(0, y);
        var x1 = Math.Min(f.Width, x + w);
        var y1 = Math.Min(f.Height, y + h);
        for (var yy = y0; yy < y1; yy++)
        {
            var row = yy * f.Width;
            for (var xx = x0; xx < x1; xx++) f.Pixels[row + xx] = Frame.Lerp(f.Pixels[row + xx], color, opacity256);
        }
    }

    public static void Border(Frame f, int x, int y, int w, int h, int thickness, uint color)
    {
        FillRect(f, x, y, w, thickness, color);
        FillRect(f, x, y + h - thickness, w, thickness, color);
        FillRect(f, x, y, thickness, h, color);
        FillRect(f, x + w - thickness, y, thickness, h, color);
    }

    public static void VerticalGradient(Frame f, int y, int h, uint top, uint bottom)
    {
        for (var yy = Math.Max(0, y); yy < Math.Min(f.Height, y + h); yy++)
        {
            var c = Frame.Lerp(top, bottom, (yy - y) * 256 / Math.Max(1, h));
            f.Pixels.AsSpan(yy * f.Width, f.Width).Fill(c);
        }
    }

    public static void Circle(Frame f, double cx, double cy, double r, uint color)
    {
        var x0 = (int)Math.Floor(cx - r - 1);
        var x1 = (int)Math.Ceiling(cx + r + 1);
        var y0 = (int)Math.Floor(cy - r - 1);
        var y1 = (int)Math.Ceiling(cy + r + 1);
        for (var y = Math.Max(0, y0); y < Math.Min(f.Height, y1); y++)
        {
            for (var x = Math.Max(0, x0); x < Math.Min(f.Width, x1); x++)
            {
                var d = Math.Sqrt((x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy));
                var a = Math.Clamp(r + 0.5 - d, 0, 1);
                if (a <= 0) continue;
                var i = y * f.Width + x;
                f.Pixels[i] = Frame.Lerp(f.Pixels[i], color, (int)(a * 256));
            }
        }
    }

    /// <summary>A filled quadrilateral (convex), for the pitch and stinger shapes.</summary>
    public static void Quad(Frame f, (double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d, uint color)
    {
        var pts = new[] { a, b, c, d };
        var minY = (int)Math.Max(0, Math.Floor(pts.Min(p => p.Y)));
        var maxY = (int)Math.Min(f.Height - 1, Math.Ceiling(pts.Max(p => p.Y)));
        for (var y = minY; y <= maxY; y++)
        {
            var yc = y + 0.5;
            double lo = double.MaxValue, hi = double.MinValue;
            for (var i = 0; i < 4; i++)
            {
                var p = pts[i];
                var q = pts[(i + 1) % 4];
                if ((p.Y <= yc && q.Y > yc) || (q.Y <= yc && p.Y > yc))
                {
                    var x = p.X + (yc - p.Y) / (q.Y - p.Y) * (q.X - p.X);
                    lo = Math.Min(lo, x);
                    hi = Math.Max(hi, x);
                }
            }
            if (lo > hi) continue;
            var x0 = (int)Math.Max(0, Math.Round(lo));
            var x1 = (int)Math.Min(f.Width, Math.Round(hi));
            if (x1 > x0) f.Pixels.AsSpan(y * f.Width + x0, x1 - x0).Fill(color);
        }
    }

    public static int TextWidth(string text, int height) => (int)Math.Round(text.Length * FontData.CellWidth * height / (double)FontData.CellHeight * 0.92);

    /// <summary>Draws text with its top at <paramref name="y"/>, <paramref name="height"/> pixels tall.</summary>
    public static void Text(Frame f, string text, int x, int y, int height, uint color, TextAlign align = TextAlign.Left)
    {
        if (string.IsNullOrEmpty(text) || height < 4) return;
        var scale = height / (double)FontData.CellHeight;
        var advance = FontData.CellWidth * scale * 0.92;
        var width = TextWidth(text, height);
        double cx = align switch { TextAlign.Center => x - width / 2.0, TextAlign.Right => x - width, _ => x };
        var cellW = (int)Math.Ceiling(FontData.CellWidth * scale);
        foreach (var ch in text)
        {
            var code = ch is >= ' ' and <= '~' ? ch - 32 : '?' - 32;
            if (code != 0) DrawGlyph(f, code, cx - (FontData.CellWidth * scale - advance) / 2, y, scale, cellW, height, color);
            cx += advance;
        }
    }

    private static void DrawGlyph(Frame f, int code, double gx, int gy, double scale, int cellW, int cellH, uint color)
    {
        var baseIndex = code * FontData.CellWidth * FontData.CellHeight;
        var x0 = (int)Math.Floor(gx);
        for (var py = 0; py < cellH; py++)
        {
            var ty = gy + py;
            if (ty < 0 || ty >= f.Height) continue;
            var sy = (py + 0.5) / scale - 0.5;
            var iy = (int)Math.Floor(sy);
            var wy = sy - iy;
            for (var px = 0; px <= cellW; px++)
            {
                var tx = x0 + px;
                if (tx < 0 || tx >= f.Width) continue;
                var sx = (tx + 0.5 - gx) / scale - 0.5;
                var ix = (int)Math.Floor(sx);
                var wx = sx - ix;
                var a = Sample(baseIndex, ix, iy) * (1 - wx) * (1 - wy) + Sample(baseIndex, ix + 1, iy) * wx * (1 - wy)
                        + Sample(baseIndex, ix, iy + 1) * (1 - wx) * wy + Sample(baseIndex, ix + 1, iy + 1) * wx * wy;
                if (a < 4) continue;
                var i = ty * f.Width + tx;
                f.Pixels[i] = Frame.Lerp(f.Pixels[i], color, (int)Math.Min(256, a + 1));
            }
        }
    }

    private static double Sample(int baseIndex, int x, int y) =>
        x < 0 || y < 0 || x >= FontData.CellWidth || y >= FontData.CellHeight ? 0 : Glyphs[baseIndex + y * FontData.CellWidth + x];

    /// <summary>Text on a dark box, the way a broadcast label looks.</summary>
    public static void Label(Frame f, string text, int x, int y, int height, uint fg, uint bg, TextAlign align = TextAlign.Left, int pad = 6)
    {
        var w = TextWidth(text, height);
        var left = align switch { TextAlign.Center => x - w / 2, TextAlign.Right => x - w, _ => x };
        FillRect(f, left - pad, y - pad / 2, w + 2 * pad, height + pad, bg);
        Text(f, text, left, y, height, fg);
    }
}
