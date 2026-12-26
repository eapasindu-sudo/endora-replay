using System.Globalization;
using EndoraReplay.Tester.Vmix;

namespace EndoraReplay.Tester.Video;

/// <summary>Something that makes a picture for an ATEM input.</summary>
public interface IFrameSource
{
    /// <summary>Short description shown in the tester ("Mock camera 1", "Display 2 capture"...).</summary>
    string Description { get; }

    /// <summary>Draws the picture at time <paramref name="ms"/> (tester clock) into <paramref name="target"/>.</summary>
    void Render(Frame target, long ms);
}

/// <summary>Timecode text HH:MM:SS:FF at 50 fps.</summary>
public static class Timecode
{
    public static string At(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}:{t.Milliseconds / 20:00}";
    }
}

/// <summary>Black, or a flat colour with a label.</summary>
public sealed class SolidSource(uint color, string description, string? label = null) : IFrameSource
{
    public string Description { get; } = description;

    public void Render(Frame target, long ms)
    {
        Painter.Fill(target, color);
        if (label is not null) Painter.Text(target, label, target.Width / 2, target.Height / 2 - 20, 40, Frame.Rgb(220, 220, 220), TextAlign.Center);
    }
}

/// <summary>75 % colour bars with the source name.</summary>
public sealed class BarsSource(string label) : IFrameSource
{
    private static readonly uint[] Colors =
    [
        Frame.Rgb(191, 191, 191), Frame.Rgb(191, 191, 0), Frame.Rgb(0, 191, 191), Frame.Rgb(0, 191, 0),
        Frame.Rgb(191, 0, 191), Frame.Rgb(191, 0, 0), Frame.Rgb(0, 0, 191),
    ];

    public string Description => "Colour bars";

    public void Render(Frame target, long ms)
    {
        var w = target.Width;
        var h = target.Height;
        for (var i = 0; i < Colors.Length; i++)
            Painter.FillRect(target, i * w / Colors.Length, 0, (i + 1) * w / Colors.Length - i * w / Colors.Length, h * 3 / 4, Colors[i]);
        Painter.FillRect(target, 0, h * 3 / 4, w, h - h * 3 / 4, Frame.Rgb(16, 16, 16));
        Painter.Text(target, label, w / 2, h * 3 / 4 + 20, 36, Frame.Rgb(235, 235, 235), TextAlign.Center);
        Painter.Text(target, Timecode.At(ms), w / 2, h * 3 / 4 + 70, 28, Frame.Rgb(180, 180, 180), TextAlign.Center);
    }
}

/// <summary>
/// A simulated cricket camera: sky, a mown outfield, the pitch, stumps and a moving ball, with the camera name and a
/// running timecode. Each camera looks from a different angle so they are easy to tell apart.
/// </summary>
public sealed partial class CameraSource(int number, string? name = null) : IFrameSource
{
    public int Number { get; } = number;
    public string Name { get; set; } = name ?? (number == 5 ? "DRONE" : $"CAM {number}");

    /// <summary>When set, the camera shows this video link instead of the drawn scene.</summary>
    public VideoLinkPlayer? Video { get; set; }

    public string Description => Video is null ? $"Mock camera {Number}" : $"Camera {Number}: {Video.Link} ({Video.Status})";

    public void Render(Frame target, long ms) => Render(target, ms, Name, null);

    /// <summary>Draws the camera with another label (the vMix replay uses it).</summary>
    public void Render(Frame target, long ms, string label, string? overlay)
    {
        var video = Video;
        if (video is null) { Draw(target, ms, Number, label, overlay); return; }
        if (!video.CopyLatest(target))
        {
            Draw(target, ms, Number, label, null);
            Painter.Label(target, video.Status.Length > 60 ? video.Status[..60] : video.Status, target.Width / 2, target.Height / 2 - 14, 28,
                Frame.Rgb(255, 255, 255), Frame.Rgb(120, 0, 0), TextAlign.Center);
        }
        var labelH = Math.Max(14, target.Height / 18);
        Painter.Label(target, label, 18, 14, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0));
        Painter.Label(target, Timecode.At(ms), target.Width - 18, target.Height - labelH - 14, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0), TextAlign.Right);
        if (overlay is not null) Painter.Label(target, overlay, target.Width / 2, 14, labelH, Frame.Rgb(20, 20, 20), Frame.Rgb(255, 200, 40), TextAlign.Center);
    }

    /// <summary>Draws the scene of camera <paramref name="camera"/> at <paramref name="ms"/>; also used by the vMix replay picture.</summary>
    public static void Draw(Frame f, long ms, int camera, string label, string? overlay)
    {
        if (camera == 5)
        {
            DrawDrone(f, ms, label, overlay);
            return;
        }
        var w = f.Width;
        var h = f.Height;
        var t = ms / 1000.0;
        var hue = (camera - 1) % 8;
        var horizon = (int)(h * (0.28 + 0.04 * (hue % 3)));
        Painter.VerticalGradient(f, 0, horizon, Frame.Rgb(70 + hue * 6, 130 + hue * 4, 205), Frame.Rgb(175, 205, 235));
        // Outfield with mowing stripes that slide as the camera pans.
        var pan = Math.Sin(t * 0.35 + camera) * 40 + camera * 23;
        for (var y = horizon; y < h; y++)
        {
            var depth = (y - horizon + 8.0) / (h - horizon + 8.0);
            var row = f.Row(y);
            var stripeW = 30 + 90 * depth;
            var baseG = 105 + (int)(55 * depth);
            for (var x = 0; x < w; x++)
            {
                var stripe = ((int)Math.Floor((x - w / 2.0 + pan * depth * 3) / stripeW) & 1) == 0;
                row[x] = stripe ? Frame.Rgb(40, baseG, 45) : Frame.Rgb(52, baseG + 16, 55);
            }
        }
        // Boundary rope and advertising boards on the horizon.
        Painter.FillRect(f, 0, horizon, w, 10, Frame.Rgb(20, 40, 110));
        for (var i = -1; i < 8; i++)
        {
            var bx = (int)(i * 150 + (pan * 2 % 150));
            Painter.FillRect(f, bx, horizon, 140, 10, i % 2 == 0 ? Frame.Rgb(200, 30, 40) : Frame.Rgb(240, 190, 30));
        }
        // The pitch in perspective, centred differently per camera.
        var cx = w * (0.5 + 0.12 * Math.Sin(camera * 1.7)) + pan * 0.5;
        var topY = horizon + (h - horizon) * 0.18;
        var botY = h * (0.95 - 0.04 * (hue % 2));
        var topHalf = w * 0.03;
        var botHalf = w * (0.11 + 0.02 * (hue % 3));
        Painter.Quad(f, (cx - topHalf, topY), (cx + topHalf, topY), (cx + botHalf, botY), (cx - botHalf, botY), Frame.Rgb(196, 170, 120));
        Painter.FillRect(f, (int)(cx - botHalf * 0.8), (int)(botY - (botY - topY) * 0.12), (int)(botHalf * 1.6), 3, Frame.Rgb(250, 250, 250));
        Painter.FillRect(f, (int)(cx - topHalf * 0.9), (int)(topY + (botY - topY) * 0.06), (int)(topHalf * 1.8), 2, Frame.Rgb(250, 250, 250));
        // Stumps at both ends.
        for (var s = -1; s <= 1; s++)
        {
            Painter.FillRect(f, (int)(cx + s * botHalf * 0.12) - 2, (int)(botY - (botY - topY) * 0.12) - 38, 4, 38, Frame.Rgb(235, 225, 200));
            Painter.FillRect(f, (int)(cx + s * topHalf * 0.3) - 1, (int)(topY + (botY - topY) * 0.06) - 12, 2, 12, Frame.Rgb(235, 225, 200));
        }
        // The ball travels down the pitch every 2.4 s.
        var phase = t % 2.4 / 2.4;
        var by = topY + (botY - topY) * phase * 0.9;
        var bx2 = cx + Math.Sin(phase * Math.PI * 2 + camera) * botHalf * 0.4 * phase;
        var bounce = Math.Abs(Math.Sin(phase * Math.PI * 1.6)) * 40 * (1 - phase);
        Painter.Circle(f, bx2, by - bounce, 4 + 8 * phase, Frame.Rgb(250, 250, 245));
        // A fielder walking about.
        var fx = w * (0.15 + 0.7 * ((Math.Sin(t * 0.3 + camera * 2) + 1) / 2));
        var fy = horizon + (h - horizon) * 0.35;
        Painter.FillRect(f, (int)fx - 6, (int)fy - 34, 12, 34, Frame.Rgb(30, 60, 150));
        Painter.Circle(f, fx, fy - 40, 6, Frame.Rgb(150, 110, 80));

        var labelH = Math.Max(14, h / 18);
        Painter.Label(f, label, 18, 14, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0));
        Painter.Label(f, Timecode.At(ms), w - 18, h - labelH - 14, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0), TextAlign.Right);
        if (overlay is not null) Painter.Label(f, overlay, w / 2, 14, labelH, Frame.Rgb(20, 20, 20), Frame.Rgb(255, 200, 40), TextAlign.Center);
    }
}

public sealed partial class CameraSource
{
    /// <summary>Camera 5, the drone: the ground from above, slowly orbiting, with the oval, the square and the pitch.</summary>
    private static void DrawDrone(Frame f, long ms, string label, string? overlay)
    {
        var w = f.Width;
        var h = f.Height;
        var t = ms / 1000.0;
        var angle = t * 0.08;
        var (sin, cos) = Math.SinCos(angle);
        var zoom = 1.0 + 0.15 * Math.Sin(t * 0.21);
        var cx = w / 2.0;
        var cy = h / 2.0;
        var radius = h * 0.62 * zoom;
        Parallel.For(0, h, y =>
        {
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                // Ground coordinates, rotated with the drone's orbit.
                var dx = (x - cx) / radius;
                var dy = (y - cy) / radius;
                var gx = dx * cos - dy * sin;
                var gy = dx * sin + dy * cos;
                var r = Math.Sqrt(gx * gx * 0.8 + gy * gy);
                uint c;
                if (r > 1.08) c = ((int)((gx + gy) * 9) & 1) == 0 ? Frame.Rgb(120, 120, 128) : Frame.Rgb(150, 30, 40); // stands
                else if (r > 1.0) c = Frame.Rgb(235, 235, 235); // boundary rope
                else
                {
                    var stripe = ((int)Math.Floor((gx + 2) * 7) & 1) == 0;
                    c = stripe ? Frame.Rgb(44, 128, 50) : Frame.Rgb(56, 146, 60);
                    if (Math.Abs(gx) < 0.33 && Math.Abs(gy) < 0.3) c = Frame.Rgb(70, 150, 70); // square
                    if (Math.Abs(gx) < 0.035 && Math.Abs(gy) < 0.2) c = Frame.Rgb(200, 172, 122); // pitch
                    if (Math.Abs(Math.Sqrt(gx * gx * 0.8 + gy * gy) - 0.55) < 0.006) c = Frame.Rgb(230, 230, 230); // 30-yard circle
                }
                f.Pixels[row + x] = c;
            }
        });
        // Players as dots.
        for (var i = 0; i < 11; i++)
        {
            var a = i * 0.57 + Math.Sin(t * 0.2 + i) * 0.05;
            var pr = 0.25 + 0.6 * ((i * 37 % 11) / 11.0);
            var gx = Math.Cos(a) * pr / Math.Sqrt(0.8);
            var gy = Math.Sin(a) * pr;
            var sx = cx + (gx * cos + gy * sin) * radius;
            var sy = cy + (-gx * sin + gy * cos) * radius;
            Painter.Circle(f, sx, sy, 4, Frame.Rgb(30, 60, 160));
        }
        var labelH = Math.Max(14, h / 18);
        Painter.Label(f, label, 18, 14, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0));
        Painter.Label(f, $"ALT 85m  {Timecode.At(ms)}", w - 18, h - labelH - 14, labelH, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0), TextAlign.Right);
        if (overlay is not null) Painter.Label(f, overlay, w / 2, 14, labelH, Frame.Rgb(20, 20, 20), Frame.Rgb(255, 200, 40), TextAlign.Center);
    }
}

/// <summary>The mock playout PC: a branded programme loop with a clock and a ticker.</summary>
public sealed class PlayoutSource : IFrameSource
{
    public string Title { get; set; } = "PLAYOUT PC";
    public string Description => "Mock playout PC";

    public void Render(Frame f, long ms)
    {
        var w = f.Width;
        var h = f.Height;
        var t = ms / 1000.0;
        Painter.VerticalGradient(f, 0, h, Frame.Rgb(12, 18, 48), Frame.Rgb(40, 12, 60));
        for (var i = 0; i < 14; i++)
        {
            var x = (i * 110 + t * 60) % (w + 220) - 220;
            Painter.Quad(f, (x, 0), (x + 40, 0), (x + 40 + h * 0.5, h), (x + h * 0.5, h), Frame.Rgb(30 + i * 3, 30, 80));
        }
        var pulse = (int)(40 * (1 + Math.Sin(t * 2)));
        Painter.Text(f, Title, w / 2, h / 2 - 70, 64, Frame.Rgb(255, 210 + pulse / 3, 80), TextAlign.Center);
        Painter.Text(f, DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), w / 2, h / 2 + 10, 40, Frame.Rgb(230, 230, 255), TextAlign.Center);
        Painter.FillRect(f, 0, h - 54, w, 54, Frame.Rgb(200, 20, 40));
        const string ticker = "  ENDORA LIVE  *  MOCK PLAYOUT FEED FROM THE REPLAY TESTER  *  NOT ON AIR  *";
        var tw = Painter.TextWidth(ticker, 28);
        var tx = w - (int)(t * 120 % (tw + w));
        Painter.Text(f, ticker, tx, h - 44, 28, Frame.Rgb(255, 255, 255));
        Painter.Label(f, Timecode.At(ms), w - 18, 18, 26, Frame.Rgb(255, 255, 255), Frame.Rgb(0, 0, 0), TextAlign.Right);
    }
}

/// <summary>The scoreboard numbers. The tester's panel and the auto-score timer change them.</summary>
public sealed class ScoreState
{
    private readonly object _gate = new();
    public string Batting { get; set; } = "SL";
    public string Bowling { get; set; } = "IND";
    public int Runs { get; private set; } = 142;
    public int Wickets { get; private set; } = 3;
    public int Balls { get; private set; } = 18 * 6 + 2;
    public bool AutoScore { get; set; } = true;
    private long _lastAuto;
    private readonly Random _rng = new(7);

    public string Overs => $"{Balls / 6}.{Balls % 6}";

    public void Add(int runs, bool wicket = false, bool legalBall = true)
    {
        lock (_gate)
        {
            Runs += runs;
            if (wicket && Wickets < 10) Wickets++;
            if (legalBall) Balls++;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            Runs = 0;
            Wickets = 0;
            Balls = 0;
        }
    }

    /// <summary>Bowls a ball every 6 s when auto score is on.</summary>
    public void Advance(long ms)
    {
        if (!AutoScore || ms - _lastAuto < 6000) return;
        _lastAuto = ms;
        var r = _rng.Next(100);
        Add(r < 35 ? 0 : r < 70 ? 1 : r < 80 ? 2 : r < 90 ? 4 : r < 95 ? 6 : 0, wicket: r >= 97);
    }
}

/// <summary>
/// The mock scoreboard output (the replay PC's second display): a score bar on black, so the ATEM luma key keys out the
/// black. Same idea as Endora's scoreboard page.
/// </summary>
public sealed class ScoreboardSource(ScoreState score) : IFrameSource
{
    public string Description => "Mock scoreboard (score on black)";

    public void Render(Frame f, long ms)
    {
        score.Advance(ms);
        Painter.Fill(f, 0xFF000000);
        var w = f.Width;
        var h = f.Height;
        var barH = h / 11;
        var y = h - barH - h / 14;
        var x = w / 16;
        var bw = w * 9 / 16;
        Painter.FillRect(f, x, y, bw, barH, Frame.Rgb(16, 32, 92));
        Painter.FillRect(f, x, y, bw / 5, barH, Frame.Rgb(0, 120, 200));
        Painter.Text(f, score.Batting, x + bw / 10, y + barH / 6, barH * 2 / 3, Frame.Rgb(255, 255, 255), TextAlign.Center);
        Painter.Text(f, $"{score.Runs}-{score.Wickets}", x + bw / 5 + 16, y + barH / 6, barH * 2 / 3, Frame.Rgb(255, 255, 255));
        Painter.Text(f, $"OV {score.Overs}", x + bw * 3 / 5, y + barH / 4, barH / 2, Frame.Rgb(255, 214, 90));
        Painter.FillRect(f, x + bw - bw / 6, y, bw / 6, barH, Frame.Rgb(150, 20, 30));
        Painter.Text(f, $"v {score.Bowling}", x + bw - bw / 12, y + barH / 4, barH / 2, Frame.Rgb(255, 255, 255), TextAlign.Center);
    }
}

/// <summary>
/// The mock replay PC's vMix output (its first display, wired to the ATEM replay input): black when idle, the replay
/// picture when the Replay input is active, cameras for the camera inputs, and Stinger 1 drawn over whatever is on
/// Program while it runs. The stinger covers the whole picture at the transition point.
/// </summary>
public sealed class VmixOutputSource(VmixMock vmix, Func<int, CameraSource?>? cameras = null) : IFrameSource
{
    public string Description => "Mock replay PC (vMix output)";

    public void Render(Frame f, long ms)
    {
        var s = vmix.Snapshot;
        var input = s.Input(s.Active);
        switch (input?.Type)
        {
            case "Replay":
            {
                var replayMs = (long)(s.ReplayPositionSeconds * 1000);
                var speed = s.ReplayPlaying ? $"{s.ReplaySpeed * 100:0}%" : "PAUSED";
                if (cameras?.Invoke(s.ReplayCamera) is { } cam) cam.Render(f, replayMs, $"REPLAY  CAM {s.ReplayCamera}", $"REPLAY {speed}");
                else CameraSource.Draw(f, replayMs, s.ReplayCamera, $"REPLAY  CAM {s.ReplayCamera}", $"REPLAY {speed}");
                break;
            }
            case "Capture":
            {
                var n = s.Active - VmixMock.FirstCameraInput + 1;
                if (cameras?.Invoke(n) is { } cam) cam.Render(f, ms, input.Title.ToUpperInvariant(), null);
                else CameraSource.Draw(f, ms, n, input.Title.ToUpperInvariant(), null);
                break;
            }
            default:
                Painter.Fill(f, 0xFF000000);
                break;
        }
        if (s.StingerTo is not null) DrawStinger(f, s.StingerProgress * s.StingerLengthMs, s.StingerLengthMs, s.StingerCutPointMs);
    }

    /// <summary>A gold panel that wipes across, fully covering the picture at the transition point.</summary>
    public static void DrawStinger(Frame f, double t, int lengthMs, int cutMs)
    {
        var w = f.Width;
        var h = f.Height;
        var span = w * 1.35;
        var skew = h * 0.35;
        // Continuous path: off screen on the left at 0, covering everything at the transition point, gone at the end.
        var start = -span - skew;
        var atCut = -0.35 * w;
        var left = t < cutMs
            ? start + (atCut - start) * (t / Math.Max(1, cutMs))
            : atCut + (w + 20 - atCut) * Math.Min(1, (t - cutMs) / Math.Max(1, lengthMs - cutMs));
        var right = left + span;
        Painter.Quad(f, (left + skew, 0), (right + skew, 0), (right - skew * 0.0, h), (left - skew * 0.0, h), Frame.Rgb(235, 170, 30));
        Painter.Quad(f, (left + skew - 18, 0), (left + skew, 0), (left, h), (left - 18, h), Frame.Rgb(255, 255, 255));
        var textX = (int)((left + right) / 2);
        Painter.Text(f, "ENDORA", textX, h / 2 - 50, 70, Frame.Rgb(40, 20, 10), TextAlign.Center);
        Painter.Text(f, "REPLAY", textX, h / 2 + 30, 40, Frame.Rgb(40, 20, 10), TextAlign.Center);
    }
}
