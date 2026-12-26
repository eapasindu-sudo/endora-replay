using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EndoraReplay.App.Output;
using EndoraReplay.Tester.Rig;

namespace EndoraReplay.Tester.App;

/// <summary>
/// A picture of the mock set-up (Program, the multiview, or one ATEM input such as the replay or scoreboard feed) in its
/// own window, full screen on a chosen display or as a normal window. Esc closes, double-click toggles full screen.
/// </summary>
public sealed class OutputWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private readonly TestRig _rig;
    private readonly RigPicture _picture;
    private readonly WriteableBitmap _bitmap;
    private readonly uint[] _buffer;
    private readonly DispatcherTimer _timer;
    private readonly DisplayInfo? _display;

    public OutputWindow(TestRig rig, RigPicture picture, string title, DisplayInfo? display)
    {
        _rig = rig;
        _picture = picture;
        _display = display;
        var (w, h) = rig.Size(picture);
        _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        _buffer = new uint[w * h];
        Title = $"Endora Replay Tester · {title}";
        Background = Brushes.Black;
        Width = 960;
        Height = 560;
        Content = new Image { Source = _bitmap, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode((Image)Content, BitmapScalingMode.Linear);
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(5, rig.Settings.FramesPerSecond)) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        MouseDoubleClick += (_, _) => { if (WindowStyle == WindowStyle.None) Windowed(); else FullScreen(); };
        SourceInitialized += (_, _) => { if (_display is not null) FullScreen(); };
    }

    private void Refresh()
    {
        _rig.CopyLatest(_picture, _buffer);
        _bitmap.WritePixels(new Int32Rect(0, 0, _bitmap.PixelWidth, _bitmap.PixelHeight), _buffer, _bitmap.PixelWidth * 4, 0);
    }

    private void FullScreen()
    {
        var d = _display ?? DisplayInfo.List().FirstOrDefault(x => !x.IsPrimary) ?? DisplayInfo.List().FirstOrDefault();
        if (d is null) return;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        // Physical pixels: the app is per-monitor DPI aware, like Endora's own output windows.
        SetWindowPos(hwnd, IntPtr.Zero, d.X, d.Y, d.Width, d.Height, 0x0040);
    }

    private void Windowed()
    {
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        Width = 960;
        Height = 560;
    }
}
