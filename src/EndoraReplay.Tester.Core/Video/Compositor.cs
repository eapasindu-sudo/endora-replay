using EndoraReplay.Tester.Atem;

namespace EndoraReplay.Tester.Video;

/// <summary>
/// Builds the mock ATEM's Program, Preview and multiview pictures from its input pictures and switcher state: the
/// background transition (mix, dip, wipe, push), upstream luma keys, the two downstream luma keys and fade to black.
/// </summary>
public static class Compositor
{
    /// <summary>Luma key lookup: alpha 0-256 for each luma 0-255, from ATEM clip and gain (percent).</summary>
    public static int[] LumaKeyTable(double clipPercent, double gainPercent, bool invert)
    {
        var table = new int[256];
        var clip = Math.Clamp(clipPercent / 100.0, 0, 1);
        var gain = Math.Clamp(gainPercent / 100.0, 0, 1);
        // Gain 100 % is a hard key just above the clip level; lower gain widens the soft edge.
        var width = Math.Max(1.5 / 255, (1 - gain) * (1 - clip));
        for (var y = 0; y < 256; y++)
        {
            var v = y / 255.0;
            if (invert) v = 1 - v;
            table[y] = (int)Math.Round(Math.Clamp((v - clip) / width, 0, 1) * 256);
        }
        return table;
    }

    /// <summary>Keys <paramref name="fill"/> over <paramref name="target"/> using the luma of <paramref name="cut"/>, scaled by <paramref name="level"/> (0-1).</summary>
    public static void LumaKey(Frame target, Frame fill, Frame cut, int[] table, double level)
    {
        if (level <= 0) return;
        var lv = (int)Math.Round(Math.Clamp(level, 0, 1) * 256);
        var t = target.Pixels;
        var fp = fill.Pixels;
        var cp = cut.Pixels;
        var w = target.Width;
        Parallel.For(0, target.Height, y =>
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var i = row + x;
                var a = table[Frame.Luma(cp[i])] * lv >> 8;
                if (a <= 0) continue;
                t[i] = a >= 256 ? fp[i] : Frame.Lerp(t[i], fp[i], a);
            }
        });
    }

    /// <summary>Program output: what the viewers see.</summary>
    public static void Program(Frame target, AtemMockSnapshot s, Func<int, Frame> input)
    {
        Background(target, s, input);
        Keys(target, s, input, program: true);
        if (s.FadeToBlack > 0)
        {
            var a = (int)Math.Round(s.FadeToBlack * 256);
            var p = target.Pixels;
            for (var i = 0; i < p.Length; i++) p[i] = Frame.Lerp(p[i], 0xFF000000, a);
        }
    }

    /// <summary>Preview output: the next background with the keys that are on air.</summary>
    public static void Preview(Frame target, AtemMockSnapshot s, Func<int, Frame> input)
    {
        input(s.Preview).CopyTo(target);
        Keys(target, s, input, program: false);
    }

    private static void Background(Frame target, AtemMockSnapshot s, Func<int, Frame> input)
    {
        var from = input(s.Program);
        if (!s.InTransition || s.TransitionPosition <= 0)
        {
            from.CopyTo(target);
            return;
        }
        var to = input(s.Preview);
        var pos = Math.Clamp(s.TransitionPosition, 0, 1);
        var w = target.Width;
        var tp = target.Pixels;
        var fp = from.Pixels;
        var op = to.Pixels;
        switch (s.TransitionStyle)
        {
            case MockTransitionStyle.Dip:
            {
                var a = pos < 0.5 ? (int)(pos * 2 * 256) : (int)((1 - pos) * 2 * 256);
                var src = pos < 0.5 ? fp : op;
                for (var i = 0; i < tp.Length; i++) tp[i] = Frame.Lerp(src[i], 0xFF000000, a);
                break;
            }
            case MockTransitionStyle.Wipe:
            {
                var edge = (int)(pos * w);
                for (var y = 0; y < target.Height; y++)
                {
                    var row = y * w;
                    Array.Copy(op, row, tp, row, edge);
                    Array.Copy(fp, row + edge, tp, row + edge, w - edge);
                }
                break;
            }
            case MockTransitionStyle.Dve:
            {
                // Push: the next picture pushes the current one off to the left.
                var shift = (int)(pos * w);
                for (var y = 0; y < target.Height; y++)
                {
                    var row = y * w;
                    Array.Copy(fp, row + shift, tp, row, w - shift);
                    Array.Copy(op, row, tp, row + w - shift, shift);
                }
                break;
            }
            default:
            {
                var a = (int)(pos * 256);
                Parallel.For(0, target.Height, y =>
                {
                    var row = y * w;
                    for (var x = 0; x < w; x++) tp[row + x] = Frame.Lerp(fp[row + x], op[row + x], a);
                });
                break;
            }
        }
    }

    private static void Keys(Frame target, AtemMockSnapshot s, Func<int, Frame> input, bool program)
    {
        foreach (var u in s.Usks)
        {
            if (!u.OnAir) continue;
            // Only the luma key is drawn; other key types are drawn as a luma key of their fill.
            LumaKey(target, input(u.Fill), input(u.Cut), LumaKeyTable(u.Clip, u.Gain, u.Invert), 1);
        }
        foreach (var d in s.Dsks)
        {
            var level = program ? d.Level : d.OnAir ? 1 : 0;
            if (level <= 0) continue;
            LumaKey(target, input(d.Fill), input(d.Cut), LumaKeyTable(d.Clip, d.Gain, d.Invert), level);
        }
    }

    /// <summary>
    /// The ATEM multiview: Preview and Program on top, the eight inputs below, with red (Program) and green (Preview)
    /// tally borders and the input names.
    /// </summary>
    public static void Multiview(Frame target, Frame program, Frame preview, AtemMockSnapshot s, Func<int, Frame> input, IReadOnlySet<int> programTally)
    {
        Painter.Fill(target, Frame.Rgb(10, 10, 12));
        var w = target.Width;
        var h = target.Height;
        var bigW = w / 2;
        var bigH = h / 2;
        Scale.Into(preview, target, 0, 0, bigW, bigH);
        Scale.Into(program, target, bigW, 0, bigW, bigH);
        var labelH = Math.Max(12, h / 40);
        Painter.Border(target, 0, 0, bigW, bigH, 4, Frame.Rgb(30, 200, 60));
        Painter.Border(target, bigW, 0, bigW, bigH, 4, Frame.Rgb(230, 30, 30));
        Painter.Label(target, "PREVIEW", bigW / 2, bigH - labelH - 12, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0), TextAlign.Center);
        Painter.Label(target, "PROGRAM", bigW + bigW / 2, bigH - labelH - 12, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0), TextAlign.Center);
        if (s.InTransition)
            Painter.Label(target, $"{s.TransitionStyle.ToString().ToUpperInvariant()} {s.TransitionPosition * 100:0}%", bigW + 20, 16, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(150, 0, 0));
        var smallW = w / 4;
        var smallH = (h - bigH) / 2;
        for (var i = 0; i < AtemMockSwitcher.InputCount; i++)
        {
            var n = i + 1;
            var x = i % 4 * smallW;
            var y = bigH + i / 4 * smallH;
            Scale.Into(input(n), target, x, y, smallW, smallH);
            var onProgram = programTally.Contains(n);
            var onPreview = s.Preview == n;
            var color = onProgram ? Frame.Rgb(230, 30, 30) : onPreview ? Frame.Rgb(30, 200, 60) : Frame.Rgb(60, 60, 60);
            Painter.Border(target, x, y, smallW, smallH, onProgram || onPreview ? 4 : 1, color);
            Painter.Label(target, $"{n}  {s.Name(n)}", x + smallW / 2, y + smallH - labelH - 10, labelH, Frame.Rgb(255, 255, 255),
                onProgram ? Frame.Rgb(150, 0, 0) : Frame.Rgb(0, 0, 0), TextAlign.Center);
        }
    }

    /// <summary>The sources on Program: Program input, both during a transition, and the sources of keys on air.</summary>
    public static IReadOnlySet<int> ProgramTally(AtemMockSnapshot s)
    {
        var set = new HashSet<int> { s.Program };
        if (s.InTransition) set.Add(s.Preview);
        foreach (var u in s.Usks.Where(u => u.OnAir)) { set.Add(u.Fill); set.Add(u.Cut); }
        foreach (var d in s.Dsks.Where(d => d.OnAir)) { set.Add(d.Fill); set.Add(d.Cut); }
        return set;
    }
}
