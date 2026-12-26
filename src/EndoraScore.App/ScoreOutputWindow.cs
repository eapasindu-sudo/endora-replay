using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EndoraReplay.App.Output;
using EndoraReplay.Core.Config;
using EndoraReplay.Core.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace EndoraScore.App;

/// <summary>
/// The picture that goes to the ATEM: a borderless full-screen window on the laptop's HDMI output with the live NDI feed
/// (or black) underneath and the score web page on top. The page is drawn with the WebView2 composition control so it
/// can sit over the video with a transparent background (a normal WebView2 is its own window and would hide the video).
/// Runs on the main UI thread so the operator screen can mirror it.
/// HARDWARE PATH: not yet tested on the target laptop and ATEM.
/// </summary>
public sealed class ScoreOutputWindow
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private readonly DiagnosticsService _diag;
    private readonly string _dataFolder;
    private readonly Window _window;
    private readonly Image _video = new() { Stretch = Stretch.Uniform };
    private readonly WebView2CompositionControl _web;
    private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromSeconds(10) };
    private WriteableBitmap? _bitmap;
    private ScoreLinkSettings _s = new();
    private string? _url;
    private bool _webReady;
    private bool _loaded;
    private bool _replay;
    private FrameworkElement? _badge;
    private string? _badgeText;

    // Latest NDI frame handed over by the receive thread, drawn by the UI thread. Older frames are dropped, never queued.
    private readonly object _frameLock = new();
    private byte[] _back = [];
    private int _backW, _backH;
    private bool _frameWaiting;
    private int _drawQueued;

    public ScoreOutputWindow(DiagnosticsService diagnostics, string dataFolder)
    {
        _diag = diagnostics;
        _dataFolder = dataFolder;
        RenderOptions.SetBitmapScalingMode(_video, BitmapScalingMode.HighQuality);
        _web = new WebView2CompositionControl
        {
            DefaultBackgroundColor = System.Drawing.Color.Transparent,
            CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = Path.Combine(dataFolder, "webview2") },
        };
        _web.NavigationCompleted += OnNavigated;
        _retry.Tick += (_, _) => { if (!_loaded) Navigate(); };
        Root = new Grid { Background = Brushes.Black, ClipToBounds = true };
        Root.Children.Add(_video);
        Root.Children.Add(_web);
        _window = new Window
        {
            Title = "Endora Score Output",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Background = Brushes.Black,
            Content = Root,
            Left = -32000, Top = -32000, Width = 1920, Height = 1080,
        };
        _window.SourceInitialized += (_, _) => Place();
        _window.Show();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        _ = InitWebAsync();
    }

    /// <summary>The composed output picture, for the confidence monitor on the operator screen.</summary>
    public Grid Root { get; }

    public string ScoreStatus { get; private set; } = "No score link set.";
    public bool ScoreReady => _loaded;
    public string OutputStatus { get; private set; } = "Choose the HDMI output.";
    public bool OutputReady { get; private set; }
    public DisplayInfo? Display { get; private set; }

    public event Action? StatusChanged;

    /// <summary>Applies output display, mode, link and zoom. Call on the UI thread.</summary>
    public void Apply(ScoreLinkSettings settings)
    {
        _s = settings;
        var showVideo = settings.Mode != ScoreOutputMode.ScoreOnBlack;
        _video.Visibility = showVideo ? Visibility.Visible : Visibility.Hidden;
        _video.Stretch = settings.VideoFit switch
        {
            ScoreVideoFit.Fit => Stretch.Uniform,
            ScoreVideoFit.Stretch => Stretch.Fill,
            _ => Stretch.UniformToFill,
        };
        ApplyReplayLook();
        if (_webReady) _web.ZoomFactor = Math.Clamp(settings.ZoomPercent, 25, 400) / 100.0;
        var url = settings.ScoreUrl?.Trim();
        if (url != _url)
        {
            _url = url;
            Navigate();
        }
        Place();
    }

    /// <summary>True while the output is in replay look: score hidden and the REPLAY badge turning (per settings).</summary>
    public bool ReplayLook => _replay;

    /// <summary>Puts the output in or out of replay look. Call on the UI thread.</summary>
    public void SetReplay(bool onAir)
    {
        if (_replay == onAir) return;
        _replay = onAir;
        _diag.Info(LogCategory.Output, onAir ? "Replay on air." : "Replay over.");
        ApplyReplayLook();
        StatusChanged?.Invoke();
    }

    private void ApplyReplayLook()
    {
        // With the score-site look the site's overlay hides itself and shows its own roundel; the app must not add a second one.
        var appLook = _replay && _s.Replay.Look == ScoreReplayLook.App;
        var showScore = _s.Mode != ScoreOutputMode.NdiOnly && !(appLook && _s.Replay.HideScore);
        _web.Visibility = showScore ? Visibility.Visible : Visibility.Hidden;
        var text = string.IsNullOrWhiteSpace(_s.Replay.BadgeText) ? "REPLAY" : _s.Replay.BadgeText.Trim();
        if (_badge is null || text != _badgeText)
        {
            if (_badge is not null) Root.Children.Remove(_badge);
            // Sized for a 1080-line output; the Viewbox keeps it in the same place on any HDMI resolution.
            _badge = ReplayBadgeVisual.Create(text, 1080);
            _badgeText = text;
            Root.Children.Add(new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = new Grid { Width = 1920, Height = 1080, Children = { _badge } },
            });
            _badge = (FrameworkElement)((Grid)((Viewbox)Root.Children[^1]).Child).Children[0];
        }
        _badge.Visibility = appLook && _s.Replay.ShowBadge ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task InitWebAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async();
            // A broadcast overlay must never show browser chrome, menus or prompts.
            var cw = _web.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            cw.Settings.AreDevToolsEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.NewWindowRequested += (_, e) => e.Handled = true;
            cw.ScriptDialogOpening += (_, e) => e.GetDeferral().Complete();
            // Score pages often play sounds for boundaries and wickets; the laptop output must stay silent.
            cw.IsMuted = true;
            _webReady = true;
            _web.ZoomFactor = Math.Clamp(_s.ZoomPercent, 25, 400) / 100.0;
            Navigate();
        }
        catch (Exception e)
        {
            SetScore($"The page viewer (Microsoft Edge WebView2 Runtime) could not start: {e.Message}", false);
        }
    }

    private void Navigate()
    {
        _loaded = false;
        if (string.IsNullOrWhiteSpace(_url))
        {
            SetScore("No score link set.", false);
            if (_webReady) _web.CoreWebView2.Navigate("about:blank");
            return;
        }
        if (!ScoreLinkSettings.IsWebLink(_url))
        {
            SetScore("The score link must start with http:// or https://.", false);
            return;
        }
        if (!_webReady) return;
        SetScore("Loading the score page…", false);
        try { _web.CoreWebView2.Navigate(_url); }
        catch (ArgumentException) { SetScore("The score link is not a valid address.", false); }
    }

    private void OnNavigated(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_url)) return;
        _loaded = e.IsSuccess;
        if (e.IsSuccess)
        {
            _retry.Stop();
            SetScore("Score page showing.", true);
        }
        else
        {
            _retry.Start();
            SetScore($"Score page did not load ({e.WebErrorStatus}); trying again every 10 s.", false);
        }
    }

    /// <summary>Reloads the score page, e.g. after the scorer changed the overlay or the internet dropped.</summary>
    public void Reload()
    {
        if (!_webReady || string.IsNullOrWhiteSpace(_url)) return;
        SetScore("Reloading the score page…", false);
        _web.CoreWebView2.Reload();
    }

    private void SetScore(string text, bool ready)
    {
        if (text == ScoreStatus) return;
        ScoreStatus = text;
        _diag.Log(ready || text.StartsWith("Loading") || text.StartsWith("Reloading") ? LogSeverity.Info : LogSeverity.Warning, LogCategory.Output, "Score: " + text);
        StatusChanged?.Invoke();
    }

    private void OnDisplaysChanged(object? sender, EventArgs e) => _window.Dispatcher.BeginInvoke(Place);

    private void Place()
    {
        var d = DisplayInfo.List().FirstOrDefault(x => string.Equals(x.DeviceName, _s.OutputDisplay, StringComparison.OrdinalIgnoreCase));
        Display = d;
        string status;
        if (d is null || d.IsPrimary)
        {
            // Never cover the operator's own screen: park the window off screen instead (it keeps rendering for the monitor).
            _window.Left = -32000;
            _window.Top = -32000;
            OutputReady = false;
            status = string.IsNullOrWhiteSpace(_s.OutputDisplay) ? "Choose the HDMI output that goes to the ATEM."
                : d is null ? $"{_s.OutputDisplay.Replace(@"\\.\", "")} is not connected. Plug in the HDMI cable and set Windows to Extend (Win+P)."
                : "That is the laptop's own screen. Set Windows to Extend (Win+P) and choose the HDMI display.";
        }
        else
        {
            var hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, new IntPtr(-1), d.X, d.Y, d.Width, d.Height, 0x0010 /*NOACTIVATE*/ | 0x0040 /*SHOWWINDOW*/);
            OutputReady = true;
            status = $"{d.Width}×{d.Height} @ {d.RefreshHz} Hz";
            if (d.Width != 1920 || d.Height != 1080) status += " — set 1920×1080 in Windows display settings to match the ATEM.";
        }
        if (status != OutputStatus)
        {
            OutputStatus = status;
            _diag.Log(OutputReady ? LogSeverity.Info : LogSeverity.Warning, LogCategory.Output, "HDMI output: " + status);
        }
        StatusChanged?.Invoke();
    }

    /// <summary>Takes one NDI frame. Called on the NDI receive thread: copies the pixels and asks the UI thread to draw.</summary>
    public void SubmitFrame(int width, int height, int stride, IntPtr data)
    {
        lock (_frameLock)
        {
            var size = width * height * 4;
            if (_back.Length != size) _back = new byte[size];
            if (stride == width * 4) Marshal.Copy(data, _back, 0, size);
            else
                for (var y = 0; y < height; y++)
                    Marshal.Copy(data + y * stride, _back, y * width * 4, width * 4);
            _backW = width;
            _backH = height;
            _frameWaiting = true;
        }
        if (Interlocked.Exchange(ref _drawQueued, 1) == 0)
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Render, DrawLatest);
    }

    private void DrawLatest()
    {
        Interlocked.Exchange(ref _drawQueued, 0);
        lock (_frameLock)
        {
            if (!_frameWaiting) return;
            _frameWaiting = false;
            if (_bitmap is null || _bitmap.PixelWidth != _backW || _bitmap.PixelHeight != _backH)
            {
                _bitmap = new WriteableBitmap(_backW, _backH, 96, 96, PixelFormats.Bgr32, null);
                _video.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, _backW, _backH), _back, _backW * 4, 0);
        }
    }

    /// <summary>Blanks the video layer (NDI disconnected on purpose).</summary>
    public void ClearVideo()
    {
        _video.Source = null;
        _bitmap = null;
    }

    public void Close()
    {
        _retry.Stop();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _web.Dispose();
        _window.Close();
    }
}
