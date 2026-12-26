using System.Runtime.InteropServices;
using System.Text;
using EndoraReplay.App.Output;
using EndoraReplay.Tester.Video;

namespace EndoraReplay.Tester.App;

/// <summary>
/// Feeds an ATEM input of the mock from this PC: a whole display (for example the HDMI output Endora's replay window or
/// scoreboard window is on) or one window found by its title. Captures on its own thread at about 25 fps with GDI,
/// scaled to the tester's picture size.
/// </summary>
public sealed class ScreenCaptureSource : IFrameSource, IDisposable
{
    private readonly string? _display;
    private readonly string? _windowTitle;
    private readonly object _gate = new();
    private readonly uint[] _latest = new uint[Frame.DefaultWidth * Frame.DefaultHeight];
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private string _status = "Starting…";
    private bool _ok;

    private ScreenCaptureSource(string? display, string? windowTitle)
    {
        _display = display;
        _windowTitle = windowTitle;
        _thread = new Thread(Run) { IsBackground = true, Name = "Tester capture" };
        _thread.Start();
    }

    public static ScreenCaptureSource ForDisplay(string deviceName) => new(deviceName, null);
    public static ScreenCaptureSource ForWindow(string titleContains) => new(null, titleContains);

    public string Description => _display is not null
        ? $"This PC: display {_display.Replace(@"\\.\", "")} ({_status})"
        : $"This PC: window \"{_windowTitle}\" ({_status})";

    public void Render(Frame target, long ms)
    {
        lock (_gate)
        {
            if (_ok)
            {
                _latest.CopyTo(target.Pixels, 0);
                return;
            }
        }
        Painter.Fill(target, Frame.Rgb(30, 0, 0));
        Painter.Text(target, _display is not null ? "NO SIGNAL: DISPLAY NOT FOUND" : "NO SIGNAL: WINDOW NOT FOUND", target.Width / 2, target.Height / 2 - 40, 32, Frame.Rgb(255, 200, 200), TextAlign.Center);
        Painter.Text(target, _display?.Replace(@"\\.\", "") ?? _windowTitle ?? "", target.Width / 2, target.Height / 2 + 10, 26, Frame.Rgb(220, 220, 220), TextAlign.Center);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread.Join(1000);
        _cts.Dispose();
    }

    private void Run()
    {
        const int w = Frame.DefaultWidth, h = Frame.DefaultHeight;
        var screen = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFO { biSize = Marshal.SizeOf<BITMAPINFO>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var dib = CreateDIBSection(screen, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        var old = SelectObject(memDc, dib);
        SetStretchBltMode(memDc, HALFTONE);
        var buffer = new int[w * h];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var ok = _display is not null ? CaptureDisplay(screen, memDc, w, h) : CaptureWindow(screen, memDc, w, h);
                if (ok)
                {
                    GdiFlush();
                    Marshal.Copy(bits, buffer, 0, buffer.Length);
                    lock (_gate)
                    {
                        Buffer.BlockCopy(buffer, 0, _latest, 0, buffer.Length * 4);
                        for (var i = 0; i < _latest.Length; i++) _latest[i] |= 0xFF000000;
                        _ok = true;
                    }
                }
                else lock (_gate) _ok = false;
                _cts.Token.WaitHandle.WaitOne(ok ? 40 : 1000);
            }
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private bool CaptureDisplay(IntPtr screen, IntPtr memDc, int w, int h)
    {
        var d = DisplayInfo.List().FirstOrDefault(x => x.DeviceName == _display);
        if (d is null)
        {
            _status = "not connected";
            return false;
        }
        _status = $"{d.Width}×{d.Height}";
        return StretchBlt(memDc, 0, 0, w, h, screen, d.X, d.Y, d.Width, d.Height, SRCCOPY | CAPTUREBLT);
    }

    private bool CaptureWindow(IntPtr screen, IntPtr memDc, int w, int h)
    {
        var hwnd = FindWindowByTitle(_windowTitle ?? "");
        if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var rc) || rc.Right <= 0 || rc.Bottom <= 0)
        {
            _status = "not found";
            return false;
        }
        var cw = rc.Right;
        var ch = rc.Bottom;
        var winDc = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, cw, ch);
        var old = SelectObject(winDc, bmp);
        try
        {
            // PW_CLIENTONLY | PW_RENDERFULLCONTENT: works for WebView2 and DirectX windows, even when covered.
            if (!PrintWindow(hwnd, winDc, 0x1 | 0x2)) return false;
            _status = $"{cw}×{ch}";
            return StretchBlt(memDc, 0, 0, w, h, winDc, 0, 0, cw, ch, SRCCOPY);
        }
        finally
        {
            SelectObject(winDc, old);
            DeleteObject(bmp);
            DeleteDC(winDc);
        }
    }

    /// <summary>Visible top-level windows whose title contains the text (case-insensitive), first match.</summary>
    public static IntPtr FindWindowByTitle(string contains)
    {
        var found = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(contains)) return found;
        var self = Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == self) return true;
            var title = Title(hwnd);
            if (title.Contains(contains, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Titles of visible top-level windows of other programs, for the picker.</summary>
    public static IReadOnlyList<string> WindowTitles()
    {
        var list = new List<string>();
        var self = Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            var t = Title(hwnd);
            if (pid != self && t.Length > 0) list.Add(t);
            return true;
        }, IntPtr.Zero);
        return list.Distinct().OrderBy(t => t).ToList();
    }

    private static string Title(IntPtr hwnd)
    {
        var len = GetWindowTextLength(hwnd);
        if (len == 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Win32

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const int HALFTONE = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        public int bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
}
