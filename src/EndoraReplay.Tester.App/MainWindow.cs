using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EndoraReplay.App.Output;
using EndoraReplay.Tester.Atem;
using EndoraReplay.Tester.Rig;
using EndoraReplay.Tester.Video;
using Frame = EndoraReplay.Tester.Video.Frame;

namespace EndoraReplay.Tester.App;

/// <summary>
/// The tester's main screen: the mock ATEM's multiview and control panel on the left; the system check, the mock replay
/// PC (vMix), the input routing, the scoreboard and playout, output windows, Endora set-up help and the log on the right.
/// </summary>
public sealed class MainWindow : Window
{
    private static readonly string SettingsPath = Path.Combine(App.DataFolder, "settings.json");

    private readonly TesterSettings _settings;
    private readonly TestRig _rig;
    private readonly SystemCheck _check;
    private readonly TesterUpdateService _updates;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _checkCts;

    private readonly DispatcherTimer _videoTimer;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly WriteableBitmap _multiview = new(1920, 1080, 96, 96, PixelFormats.Bgr32, null);
    private readonly uint[] _multiviewBuffer = new uint[1920 * 1080];
    private readonly WriteableBitmap _vmixPicture = new(Frame.DefaultWidth, Frame.DefaultHeight, 96, 96, PixelFormats.Bgr32, null);
    private readonly uint[] _vmixBuffer = new uint[Frame.DefaultWidth * Frame.DefaultHeight];

    private readonly TextBlock _atemChip = Chip();
    private readonly TextBlock _vmixChip = Chip();
    private readonly TextBlock _ipChip = Chip();
    private readonly TextBlock _updateText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
    private readonly Button _installBtn = new() { Content = "Install update", Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 0, 0) };
    private readonly Dictionary<int, Button> _programButtons = [];
    private readonly Dictionary<int, Button> _previewButtons = [];
    private readonly Button _autoBtn = new() { Content = "AUTO" };
    private readonly Button _dsk1Btn = new() { Content = "DSK 1" };
    private readonly Button _dsk2Btn = new() { Content = "DSK 2" };
    private readonly Button _key1Btn = new() { Content = "KEY 1" };
    private readonly Button _ftbBtn = new() { Content = "FTB" };
    private readonly ComboBox _styleBox = new() { Width = 90, ItemsSource = new[] { "Mix", "Dip", "Wipe", "DVE" }, SelectedIndex = 0 };
    private readonly Slider _tbar = new() { Minimum = 0, Maximum = 1, Width = 160, VerticalAlignment = VerticalAlignment.Center };

    private readonly ContentControl _tabContent = new();
    private readonly List<(ToggleButton Button, FrameworkElement Content)> _tabs = [];

    private readonly StackPanel _stepsPanel = new();
    private readonly Button _runBtn = new() { Content = "RUN FULL SYSTEM CHECK", FontSize = 16, Padding = new Thickness(18, 10, 18, 10) };
    private readonly Button _stopBtn = new() { Content = "Stop", IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
    private readonly CheckBox _reconnectBox = new() { Content = "Include the ATEM and vMix drop-out test (adds about 10 s)", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _checkSummary = new() { FontSize = 15, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };

    private readonly TextBlock _vmixStatus = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly ListBox _vmixCalls = new() { Height = 150, FontFamily = new FontFamily("Consolas"), FontSize = 11 };
    private readonly TextBox _stingerLen = Box();
    private readonly TextBox _stingerCut = Box();
    private readonly TextBox _autoStop = Box();

    private readonly List<(TextBox Name, ComboBox Kind, ComboBox Detail)> _inputRows = [];
    private readonly ComboBox _replayInputBox = InputPicker();
    private readonly ComboBox _scoreInputBox = InputPicker();
    private readonly ComboBox _keyerBox = new() { Width = 150, ItemsSource = new[] { "DSK 2", "Upstream key 1" } };
    private readonly CheckBox _scoreAtStart = new() { Content = "Scoreboard key on air when the tester starts" };
    private readonly TextBox _fpsBox = Box();

    private readonly TextBox _team1 = Box(), _team2 = Box(), _playoutTitle = Box(160);
    private readonly CheckBox _autoScore = new() { Content = "Bowl a ball every 6 s by itself" };

    private readonly ComboBox _outputPicture = new() { Width = 220 };
    private readonly ComboBox _outputDisplay = new() { Width = 300 };
    private readonly TextBlock _setupText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
    private readonly TextBox _apiUrl = Box(260), _apiCode = Box(160);

    private readonly TextBox[] _camLinks = Enumerable.Range(0, TesterSettings.CameraCount).Select(_ => new TextBox()).ToArray();
    private readonly TextBlock[] _camStatus = Enumerable.Range(0, TesterSettings.CameraCount).Select(_ => new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap }).ToArray();
    private readonly TextBlock _toolsStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _toolsBtn = new() { Content = "Get video tools (FFmpeg + yt-dlp)", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ListBox _log = new() { FontFamily = new FontFamily("Consolas"), FontSize = 11 };
    private readonly string _startError = "";

    public MainWindow()
    {
        _settings = TesterSettings.Load(SettingsPath);
        _settings.ToolsFolder = Path.Combine(App.DataFolder, "tools");
        _rig = new TestRig(_settings, CreateCapture);
        _check = new SystemCheck(_rig);
        _updates = new TesterUpdateService(_settings.UpdateRepositoryUrl);
        try { _rig.Start(); }
        catch (SocketException e)
        {
            _startError = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? "A port is already in use: close the real vMix (TCP 8099) or another tester (UDP 9910) on this PC, then restart the tester."
                : e.Message;
        }

        Title = $"Endora Replay Tester {TesterUpdateService.CurrentVersion}";
        Width = 1560;
        Height = 940;
        MinWidth = 1100;
        MinHeight = 700;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Res("Bg");
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/endora.ico"));

        var root = new DockPanel { Margin = new Thickness(14) };
        var header = BuildHeader();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var body = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.55, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 460 });
        var left = BuildLeft();
        Grid.SetColumn(left, 0);
        body.Children.Add(left);
        var right = BuildRight();
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        root.Children.Add(body);
        Content = root;

        _videoTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(5, _settings.FramesPerSecond)) };
        _videoTimer.Tick += (_, _) => RefreshVideo();
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _rig.LogAdded += e => Dispatcher.BeginInvoke(() => AddLog(e));
        foreach (var e in _rig.LogEntries) AddLog(e);
        _check.Changed += () => Dispatcher.BeginInvoke(RefreshSteps);
        _updates.Changed += () => Dispatcher.BeginInvoke(RefreshUpdate);
        _rig.Vmix.FunctionCalled += c => Dispatcher.BeginInvoke(() =>
        {
            _vmixCalls.Items.Insert(0, $"{DateTime.Now:HH:mm:ss.fff}  {c}  ({c.From})");
            while (_vmixCalls.Items.Count > 200) _vmixCalls.Items.RemoveAt(_vmixCalls.Items.Count - 1);
        });
        Loaded += (_, _) =>
        {
            _videoTimer.Start();
            _statusTimer.Start();
            if (_settings.CameraLinks.Any(l => l.Length > 0) && (!_rig.Tools.HasFfmpeg || (!_rig.Tools.HasYtDlp && _settings.CameraLinks.Any(VideoLinkPlayer.IsPageLink))))
                _ = GetToolsAsync();
            if (_settings.CheckForUpdates) _ = _updates.RunBackgroundAsync(_life.Token);
            else _ = _updates.CheckAsync();
        };
        Closing += (_, _) => SaveSettings();
        Closed += async (_, _) =>
        {
            _life.Cancel();
            _checkCts?.Cancel();
            _updates.InstallOnExit();
            await _rig.DisposeAsync();
        };
        LoadSettingsIntoForm();
        RefreshSteps();
        RefreshStatus();
        RefreshUpdate();
    }

    private IFrameSource? CreateCapture(InputRoute r) => r.Kind switch
    {
        InputSourceKind.DisplayCapture when !string.IsNullOrWhiteSpace(r.Detail) => ScreenCaptureSource.ForDisplay(r.Detail),
        InputSourceKind.WindowCapture when !string.IsNullOrWhiteSpace(r.Detail) => ScreenCaptureSource.ForWindow(r.Detail),
        InputSourceKind.Ndi when !string.IsNullOrWhiteSpace(r.Detail) => new NdiFrameSource(r.Detail),
        _ => null,
    };

    // ------------------------------------------------------------------ header

    private FrameworkElement BuildHeader()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel { Orientation = Orientation.Vertical };
        title.Children.Add(new TextBlock { Text = "ENDORA REPLAY TESTER", FontSize = 22, FontWeight = FontWeights.Black, Foreground = Res("Accent") });
        title.Children.Add(new TextBlock { Text = "Mock ATEM Mini Extreme · mock replay PC (vMix + scoreboard) · mock playout PC · mock cameras", Style = (Style)FindResource("Sub") });
        grid.Children.Add(title);

        var chips = new WrapPanel { Margin = new Thickness(20, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        chips.Children.Add(Pill(_atemChip));
        chips.Children.Add(Pill(_vmixChip));
        chips.Children.Add(Pill(_ipChip));
        Grid.SetColumn(chips, 1);
        grid.Children.Add(chips);

        var upd = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        upd.Children.Add(_updateText);
        var check = new Button { Content = "Check for updates", Margin = new Thickness(8, 0, 0, 0) };
        check.Click += async (_, _) => await _updates.CheckAsync();
        upd.Children.Add(check);
        _installBtn.Style = (Style)FindResource("BtnGreen");
        _installBtn.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Install the update now? The tester restarts and Endora loses its mock ATEM and vMix for a moment.",
                    "Endora Replay Tester", MessageBoxButton.OKCancel) == MessageBoxResult.OK)
            {
                SaveSettings();
                _updates.ApplyAndRestart();
            }
        };
        upd.Children.Add(_installBtn);
        Grid.SetColumn(upd, 2);
        grid.Children.Add(upd);
        return grid;
    }

    // ------------------------------------------------------------------ left: multiview + ATEM panel

    private FrameworkElement BuildLeft()
    {
        var dock = new DockPanel();
        var panel = BuildAtemPanel();
        DockPanel.SetDock(panel, Dock.Bottom);
        dock.Children.Add(panel);

        var image = new Image { Source = _multiview, Stretch = Stretch.Uniform, Cursor = Cursors.Hand, ToolTip = "Click an input to put it on Preview, double-click to cut it to Program." };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);
        image.MouseLeftButtonDown += (_, e) =>
        {
            var p = e.GetPosition(image);
            var x = p.X / image.ActualWidth;
            var y = p.Y / image.ActualHeight;
            if (y < 0.5) return;
            var n = (int)(x * 4) + 1 + (y < 0.75 ? 0 : 4);
            if (n is < 1 or > 8) return;
            if (e.ClickCount == 2) _rig.Switcher.SetProgram(n);
            else _rig.Switcher.SetPreview(n);
        };
        var frame = new Border { Background = Brushes.Black, BorderBrush = Res("Line"), BorderThickness = new Thickness(1), Child = image };
        dock.Children.Add(frame);
        return dock;
    }

    private FrameworkElement BuildAtemPanel()
    {
        var sp = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        sp.Children.Add(BusRow("PROGRAM", _programButtons, n => _rig.Switcher.SetProgram(n)));
        sp.Children.Add(BusRow("PREVIEW", _previewButtons, n => _rig.Switcher.SetPreview(n)));

        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var cut = new Button { Content = "CUT", Width = 80, Style = (Style)FindResource("BtnRed") };
        cut.Click += (_, _) => _rig.Switcher.Cut();
        _autoBtn.Width = 80;
        _autoBtn.Click += (_, _) => _rig.Switcher.Auto();
        _styleBox.SelectionChanged += (_, _) => _rig.Switcher.SetNextStyle(_styleBox.SelectedIndex switch
        {
            1 => MockTransitionStyle.Dip,
            2 => MockTransitionStyle.Wipe,
            3 => MockTransitionStyle.Dve,
            _ => MockTransitionStyle.Mix,
        });
        _tbar.ValueChanged += (_, e) =>
        {
            if (!_tbar.IsMouseCaptureWithin && !_tbar.IsKeyboardFocusWithin) return;
            _rig.Switcher.SetTBar(e.NewValue);
            if (e.NewValue >= 1) _tbar.Value = 0;
        };
        _dsk1Btn.Click += (_, _) => _rig.Switcher.SetDskOnAir(1, !_rig.Switcher.Snapshot.IsDskOnAir(1));
        _dsk2Btn.Click += (_, _) => _rig.Switcher.SetDskOnAir(2, !_rig.Switcher.Snapshot.IsDskOnAir(2));
        _key1Btn.Click += (_, _) => _rig.Switcher.SetUskOnAir(1, !_rig.Switcher.Snapshot.IsUskOnAir(1));
        _ftbBtn.Click += (_, _) => _rig.Switcher.FadeToBlack();
        foreach (var b in new FrameworkElement[] { cut, _autoBtn, Labeled("Next", _styleBox), Labeled("T-bar", _tbar), _dsk1Btn, _dsk2Btn, _key1Btn, _ftbBtn })
        {
            b.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(b);
        }
        sp.Children.Add(row);
        return new Border { Style = (Style)FindResource("PanelBorder"), Padding = new Thickness(12), Child = sp };
    }

    private FrameworkElement BusRow(string label, Dictionary<int, Button> buttons, Action<int> press)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(new TextBlock { Text = label, Width = 80, VerticalAlignment = VerticalAlignment.Center, Style = (Style)FindResource("Label") });
        foreach (var n in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 0, 1000 })
        {
            var b = new Button { Content = n switch { 0 => "BLK", 1000 => "BARS", _ => n.ToString(CultureInfo.InvariantCulture) }, MinWidth = 50, Margin = new Thickness(0, 0, 6, 0) };
            var src = n;
            b.Click += (_, _) => press(src);
            buttons[n] = b;
            row.Children.Add(b);
        }
        return row;
    }

    // ------------------------------------------------------------------ right: tabs

    private FrameworkElement BuildRight()
    {
        var dock = new DockPanel();
        var strip = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(strip, Dock.Top);
        dock.Children.Add(strip);
        AddTab(strip, "System check", BuildCheckTab());
        AddTab(strip, "Replay PC (vMix)", BuildVmixTab());
        AddTab(strip, "Cameras (match videos)", BuildCamerasTab());
        AddTab(strip, "ATEM inputs", BuildInputsTab());
        AddTab(strip, "Score & playout", BuildScoreTab());
        AddTab(strip, "Outputs", BuildOutputsTab());
        AddTab(strip, "Connect Endora", BuildSetupTab());
        AddTab(strip, "Log", BuildLogTab());
        dock.Children.Add(new Border { Style = (Style)FindResource("PanelBorder"), Padding = new Thickness(14), Child = _tabContent });
        SelectTab(0);
        return dock;
    }

    private void AddTab(Panel strip, string title, FrameworkElement content)
    {
        var index = _tabs.Count;
        var b = new ToggleButton { Content = title, Style = (Style)FindResource("ToggleBtn"), Margin = new Thickness(0, 0, 6, 6) };
        b.Click += (_, _) => SelectTab(index);
        strip.Children.Add(b);
        _tabs.Add((b, content));
    }

    private void SelectTab(int index)
    {
        for (var i = 0; i < _tabs.Count; i++) _tabs[i].Button.IsChecked = i == index;
        _tabContent.Content = _tabs[index].Content;
        if (_tabs[index].Content == _outputsTab) FillOutputPickers();
        if (_tabs[index].Content == _setupTab) RefreshSetupText();
    }

    // --- System check

    private FrameworkElement BuildCheckTab()
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 10),
            Text = "Connect Endora Replay to this tester first (see Connect Endora). The check then plays a replay in the mock vMix the way " +
                   "the vMix operator would, and watches every step Endora takes on the ATEM and vMix, with timings.",
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        _runBtn.Style = (Style)FindResource("BtnGreen");
        _runBtn.Click += async (_, _) => await RunCheckAsync();
        _stopBtn.Click += (_, _) => _checkCts?.Cancel();
        buttons.Children.Add(_runBtn);
        buttons.Children.Add(_stopBtn);
        sp.Children.Add(buttons);
        sp.Children.Add(_reconnectBox);
        sp.Children.Add(_checkSummary);
        sp.Children.Add(new ScrollViewer { Content = _stepsPanel, MaxHeight = 520, Margin = new Thickness(0, 8, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var copy = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var copyBtn = new Button { Content = "Copy report" };
        copyBtn.Click += (_, _) => Clipboard.SetText(_check.Report());
        var saveBtn = new Button { Content = "Save report…", Margin = new Thickness(8, 0, 0, 0) };
        saveBtn.Click += (_, _) => SaveReport();
        copy.Children.Add(copyBtn);
        copy.Children.Add(saveBtn);
        sp.Children.Add(copy);
        return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private async Task RunCheckAsync()
    {
        if (_check.IsRunning) return;
        SaveSettings();
        _checkCts = new CancellationTokenSource();
        _runBtn.IsEnabled = false;
        _stopBtn.IsEnabled = true;
        _check.IncludeReconnect = _reconnectBox.IsChecked == true;
        try { await Task.Run(() => _check.RunAsync(_http, _checkCts.Token)); }
        finally
        {
            _runBtn.IsEnabled = true;
            _stopBtn.IsEnabled = false;
            _checkCts.Dispose();
            _checkCts = null;
            RefreshSteps();
        }
    }

    private void RefreshSteps()
    {
        _stepsPanel.Children.Clear();
        foreach (var s in _check.Steps)
        {
            var (text, brush) = s.Result switch
            {
                CheckResult.Pass => ("PASS", Res("Green")),
                CheckResult.Warn => ("WARN", Res("Amber")),
                CheckResult.Fail => ("FAIL", Res("Red")),
                CheckResult.Running => ("…", Res("Blue")),
                CheckResult.Skipped => ("SKIP", Res("Mute")),
                _ => ("", Res("Line")),
            };
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new Border
            {
                Background = brush, CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 2, 4, 2), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0),
                Child = new TextBlock { Text = text, Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center },
            });
            var words = new StackPanel();
            words.Children.Add(new TextBlock { Text = s.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (s.Detail.Length > 0) words.Children.Add(new TextBlock { Text = s.Detail, Foreground = Res("Dim"), FontSize = 12, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(words, 1);
            grid.Children.Add(words);
            _stepsPanel.Children.Add(grid);
        }
        if (_check.IsRunning) _checkSummary.Text = "Running…";
        else if (_check.Steps.All(s => s.Result == CheckResult.Pending)) _checkSummary.Text = "";
        else
        {
            _checkSummary.Text = _check.Passed
                ? "PASSED: the whole set-up works with the mock hardware."
                : "FAILED: see the red steps. Each one says what to change.";
            _checkSummary.Foreground = _check.Passed ? Res("Green") : Res("Red");
        }
    }

    private void SaveReport()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"Endora system check {DateTime.Now:yyyy-MM-dd HHmm}.txt");
        File.WriteAllText(path, _check.Report());
        MessageBox.Show(this, $"Saved to {path}", "Endora Replay Tester");
    }

    // --- Replay PC (vMix)

    private FrameworkElement BuildVmixTab()
    {
        var sp = new StackPanel();
        var img = new Image { Source = _vmixPicture, Height = 230, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        sp.Children.Add(new TextBlock { Text = "vMix output (replay PC display 1 → ATEM replay input)", Style = (Style)FindResource("Label") });
        sp.Children.Add(new Border { Background = Brushes.Black, Child = img, Margin = new Thickness(0, 4, 0, 8), HorizontalAlignment = HorizontalAlignment.Left });

        var buttons = new WrapPanel();
        var play = new Button { Content = "▶ PLAY replay", Style = (Style)FindResource("BtnGreen") };
        play.Click += (_, _) => _rig.Vmix.PressPlay();
        var pause = new Button { Content = "❚❚ PAUSE replay", Style = (Style)FindResource("BtnRed") };
        pause.Click += (_, _) => _rig.Vmix.PressPause();
        var black = new Button { Content = "vMix to black" };
        black.Click += (_, _) => _rig.Vmix.Function("CutDirect", "Input=1", "Panel");
        var sting = new Button { Content = "Stinger 1 → replay" };
        sting.Click += (_, _) => _rig.Vmix.Function("Stinger1", "Input=2", "Panel");
        var drop = new Button { Content = "Close vMix connections" };
        drop.Click += (_, _) => _rig.Vmix.DropAllClients();
        foreach (var b in new[] { play, pause, black, sting, drop })
        {
            b.Margin = new Thickness(0, 0, 8, 8);
            buttons.Children.Add(b);
        }
        sp.Children.Add(buttons);
        sp.Children.Add(_vmixStatus);

        var form = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        form.Children.Add(Labeled("Stinger length (ms)", _stingerLen));
        form.Children.Add(Labeled("Transition point (ms)", _stingerCut));
        form.Children.Add(Labeled("Replay stops after (s, 0 = never)", _autoStop));
        var apply = new Button { Content = "Apply", VerticalAlignment = VerticalAlignment.Bottom };
        apply.Click += (_, _) => ApplyForm();
        form.Children.Add(apply);
        sp.Children.Add(form);
        sp.Children.Add(new TextBlock
        {
            Text = "Set Endora's \"ATEM cut after\" to the transition point and \"Stinger length\" to the length, as with the real vMix stinger.",
            TextWrapping = TextWrapping.Wrap, Foreground = Res("Dim"), FontSize = 12, Margin = new Thickness(0, 4, 0, 8),
        });
        sp.Children.Add(new TextBlock { Text = "Functions vMix received", Style = (Style)FindResource("Label") });
        sp.Children.Add(_vmixCalls);
        return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    // --- Cameras

    private FrameworkElement BuildCamerasTab()
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 10),
            Text = "Each camera plays a cricket match video: a YouTube link, a video file on this PC, or a stream address (HLS, RTMP, RTSP, SRT). " +
                   "Camera 5 is the drone. The same cameras go into the mock ATEM (inputs 1-4 and the drone on 8) and into the mock vMix as its Camera 1-5 inputs, " +
                   "so the vMix replay shows the match too. Leave a link empty for the drawn mock camera.",
        });
        for (var i = 0; i < TesterSettings.CameraCount; i++)
        {
            sp.Children.Add(new TextBlock { Text = i == 4 ? "Camera 5: drone" : $"Camera {i + 1}", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 6, 0, 2) });
            sp.Children.Add(_camLinks[i]);
            sp.Children.Add(_camStatus[i]);
        }
        var apply = new Button { Content = "Apply", Style = (Style)FindResource("BtnBlue"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 10) };
        apply.Click += (_, _) => ApplyForm();
        sp.Children.Add(apply);
        sp.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Res("Dim"),
            Text = "Videos need two free tools: FFmpeg (plays the video) and yt-dlp (opens YouTube links). The button downloads them from their " +
                   "official GitHub pages into the tester's folder. YouTube needs internet; a video file or a local stream does not.",
        });
        _toolsBtn.Margin = new Thickness(0, 8, 0, 0);
        _toolsBtn.Click += async (_, _) => await GetToolsAsync();
        sp.Children.Add(_toolsBtn);
        sp.Children.Add(_toolsStatus);
        return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private async Task GetToolsAsync()
    {
        _toolsBtn.IsEnabled = false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            await _rig.Tools.DownloadAsync(http, t => Dispatcher.BeginInvoke(() => _toolsStatus.Text = t), _life.Token);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
        {
            _toolsStatus.Text = "Download failed: " + e.Message;
        }
        finally { _toolsBtn.IsEnabled = true; }
    }

    // --- Inputs

    private static readonly (InputSourceKind Kind, string Label)[] Kinds =
    [
        (InputSourceKind.Camera, "Mock camera"),
        (InputSourceKind.Playout, "Mock playout PC"),
        (InputSourceKind.ReplayPcVmix, "Mock replay PC: vMix output"),
        (InputSourceKind.ReplayPcScoreboard, "Mock replay PC: scoreboard"),
        (InputSourceKind.Bars, "Colour bars"),
        (InputSourceKind.Black, "Nothing (black)"),
        (InputSourceKind.DisplayCapture, "This PC: a display"),
        (InputSourceKind.WindowCapture, "This PC: a window"),
        (InputSourceKind.Ndi, "NDI (e.g. the real playout PC)"),
    ];

    private FrameworkElement BuildInputsTab()
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 10),
            Text = "What is plugged into each ATEM input. Use \"This PC\" to feed an input from Endora's real output: pick the display Endora's " +
                   "replay or scoreboard window is on, or a window by its title (for example \"vMix\" or \"Scoreboard\").",
        });
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < AtemMockSwitcher.InputCount; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var num = new TextBlock { Text = (i + 1).ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold };
            var name = new TextBox { Margin = new Thickness(0, 3, 6, 3) };
            var kind = new ComboBox { Margin = new Thickness(0, 3, 6, 3), ItemsSource = Kinds.Select(k => k.Label).ToArray() };
            var detail = new ComboBox { Margin = new Thickness(0, 3, 0, 3), IsEditable = true };
            var row = i;
            kind.SelectionChanged += (_, _) => FillDetail(kind, detail);
            detail.DropDownOpened += (_, _) => FillDetail(kind, detail);
            Grid.SetRow(num, i);
            Grid.SetRow(name, i);
            Grid.SetRow(kind, i);
            Grid.SetRow(detail, i);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(kind, 2);
            Grid.SetColumn(detail, 3);
            grid.Children.Add(num);
            grid.Children.Add(name);
            grid.Children.Add(kind);
            grid.Children.Add(detail);
            _inputRows.Add((name, kind, detail));
        }
        sp.Children.Add(grid);
        var form = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        form.Children.Add(Labeled("Replay (vMix) on ATEM input", _replayInputBox));
        form.Children.Add(Labeled("Scoreboard on ATEM input", _scoreInputBox));
        form.Children.Add(Labeled("Scoreboard key", _keyerBox));
        form.Children.Add(Labeled("Pictures per second", _fpsBox));
        sp.Children.Add(form);
        sp.Children.Add(_scoreAtStart);
        sp.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Res("Dim"), Margin = new Thickness(0, 10, 0, 4),
            Text = "Playout PC over NDI: set input 5 (or any input) to \"NDI\", open the list to find the playout PC's NDI output, and Apply. " +
                   "NDI needs the free NDI Runtime on this PC.",
        });
        var ndiBtn = new Button { Content = "Install NDI Runtime", HorizontalAlignment = HorizontalAlignment.Left };
        var ndiText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        ndiBtn.Click += async (_, _) =>
        {
            ndiBtn.IsEnabled = false;
            var err = await EndoraReplay.App.Services.NdiRuntimeInstaller.DownloadAndRunAsync(new Progress<string>(t => ndiText.Text = t), _life.Token);
            ndiText.Text = err ?? "NDI's installer is open: finish it, then pick the NDI source again.";
            NdiFrameSource.Retry();
            ndiBtn.IsEnabled = true;
        };
        sp.Children.Add(ndiBtn);
        sp.Children.Add(ndiText);
        var apply = new Button { Content = "Apply", Style = (Style)FindResource("BtnBlue"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        apply.Click += (_, _) => ApplyForm();
        sp.Children.Add(apply);
        return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static void FillDetail(ComboBox kind, ComboBox detail)
    {
        var text = detail.Text;
        var k = kind.SelectedIndex >= 0 ? Kinds[kind.SelectedIndex].Kind : InputSourceKind.Black;
        detail.ItemsSource = k switch
        {
            InputSourceKind.Camera => new[] { "1", "2", "3", "4", "5" },
            InputSourceKind.DisplayCapture => DisplayInfo.List().Select(d => d.DeviceName).ToArray(),
            InputSourceKind.WindowCapture => ScreenCaptureSource.WindowTitles().ToArray(),
            InputSourceKind.Ndi => NdiFrameSource.FindSources().ToArray(),
            _ => Array.Empty<string>(),
        };
        detail.IsEnabled = k is InputSourceKind.Camera or InputSourceKind.DisplayCapture or InputSourceKind.WindowCapture or InputSourceKind.Ndi;
        detail.Text = text;
    }

    // --- Score & playout

    private FrameworkElement BuildScoreTab()
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = "Mock scoreboard (replay PC display 2)", Style = (Style)FindResource("Label") });
        var runs = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        foreach (var (label, r, w) in new[] { ("Dot", 0, false), ("+1", 1, false), ("+2", 2, false), ("+4", 4, false), ("+6", 6, false), ("WICKET", 0, true) })
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6), Style = (Style)FindResource(w ? "BtnRed" : "BtnBase") };
            b.Click += (_, _) => _rig.Score.Add(r, w);
            runs.Children.Add(b);
        }
        var reset = new Button { Content = "Reset", Margin = new Thickness(0, 0, 6, 6) };
        reset.Click += (_, _) => _rig.Score.Reset();
        runs.Children.Add(reset);
        sp.Children.Add(runs);
        sp.Children.Add(_autoScore);
        var teams = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        teams.Children.Add(Labeled("Batting", _team1));
        teams.Children.Add(Labeled("Bowling", _team2));
        sp.Children.Add(teams);
        var key = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var on = new Button { Content = "Scoreboard key ON", Style = (Style)FindResource("BtnGreen"), Margin = new Thickness(0, 0, 6, 0) };
        on.Click += (_, _) => _rig.ScoreboardKey(true);
        var off = new Button { Content = "Scoreboard key OFF" };
        off.Click += (_, _) => _rig.ScoreboardKey(false);
        key.Children.Add(on);
        key.Children.Add(off);
        sp.Children.Add(key);

        sp.Children.Add(new TextBlock { Text = "Mock playout PC", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 18, 0, 0) });
        sp.Children.Add(Labeled("Title on the playout picture", _playoutTitle));
        var apply = new Button { Content = "Apply", Style = (Style)FindResource("BtnBlue"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        apply.Click += (_, _) => ApplyForm();
        sp.Children.Add(apply);
        return sp;
    }

    // --- Outputs

    private FrameworkElement? _outputsTab;

    private FrameworkElement BuildOutputsTab()
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 10),
            Text = "Show any picture of the mock set-up on its own window or full screen on a display: the ATEM Program (what viewers see), " +
                   "the multiview, or one input such as the replay feed and the scoreboard feed. Esc closes a full-screen output; double-click toggles it.",
        });
        var quick = new WrapPanel();
        foreach (var (label, pic) in new[]
                 {
                     ("Program", RigPicture.Program), ("Multiview", RigPicture.Multiview),
                     ("Replay feed", (RigPicture)(RigPicture.Input1 + _settings.ReplayAtemInput - 1)),
                     ("Scoreboard feed", (RigPicture)(RigPicture.Input1 + _settings.ScoreboardAtemInput - 1)),
                 })
        {
            var b = new Button { Content = $"{label} in a window", Margin = new Thickness(0, 0, 8, 8) };
            var p = pic;
            var l = label;
            b.Click += (_, _) => new OutputWindow(_rig, p == RigPicture.Input1 + _settings.ReplayAtemInput - 1 || p == RigPicture.Input1 + _settings.ScoreboardAtemInput - 1 ? Resolve(l) : p, l, null).Show();
            quick.Children.Add(b);
        }
        sp.Children.Add(quick);
        var form = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        form.Children.Add(Labeled("Picture", _outputPicture));
        form.Children.Add(Labeled("Display", _outputDisplay));
        var open = new Button { Content = "Open", Style = (Style)FindResource("BtnBlue"), VerticalAlignment = VerticalAlignment.Bottom };
        open.Click += (_, _) => OpenOutput();
        form.Children.Add(open);
        sp.Children.Add(form);
        _outputsTab = sp;
        return sp;
    }

    private RigPicture Resolve(string quickLabel) => quickLabel switch
    {
        "Replay feed" => RigPicture.Input1 + _settings.ReplayAtemInput - 1,
        "Scoreboard feed" => RigPicture.Input1 + _settings.ScoreboardAtemInput - 1,
        _ => RigPicture.Program,
    };

    private void FillOutputPickers()
    {
        var pictures = new List<string> { "Program", "Preview", "Multiview" };
        for (var i = 1; i <= AtemMockSwitcher.InputCount; i++) pictures.Add($"Input {i}: {_rig.Switcher.Name(i)}");
        var pi = Math.Max(0, _outputPicture.SelectedIndex);
        _outputPicture.ItemsSource = pictures;
        _outputPicture.SelectedIndex = pi;
        var displays = new List<string> { "A window on this screen" };
        displays.AddRange(DisplayInfo.List().Select(d => "Full screen on " + d));
        var di = Math.Max(0, _outputDisplay.SelectedIndex);
        _outputDisplay.ItemsSource = displays;
        _outputDisplay.SelectedIndex = Math.Min(di, displays.Count - 1);
    }

    private void OpenOutput()
    {
        var pic = (RigPicture)Math.Max(0, _outputPicture.SelectedIndex);
        var displays = DisplayInfo.List();
        var di = _outputDisplay.SelectedIndex - 1;
        var display = di >= 0 && di < displays.Count ? displays[di] : null;
        new OutputWindow(_rig, pic, _outputPicture.SelectedItem as string ?? pic.ToString(), display).Show();
    }

    // --- Connect Endora

    private FrameworkElement? _setupTab;

    private FrameworkElement BuildSetupTab()
    {
        var sp = new StackPanel();
        sp.Children.Add(_setupText);
        sp.Children.Add(new TextBlock { Text = "Phone remote / Companion step of the check (optional)", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 16, 0, 0) });
        var form = new WrapPanel();
        form.Children.Add(Labeled("Endora address", _apiUrl));
        form.Children.Add(Labeled("Access code", _apiCode));
        var apply = new Button { Content = "Apply", VerticalAlignment = VerticalAlignment.Bottom };
        apply.Click += (_, _) => ApplyForm();
        form.Children.Add(apply);
        sp.Children.Add(form);
        _setupTab = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return _setupTab;
    }

    private void RefreshSetupText()
    {
        var ips = LocalAddresses();
        var ip = ips.FirstOrDefault() ?? "this PC's IP";
        _setupText.Text =
            $"This PC: {string.Join(", ", ips.DefaultIfEmpty("no network"))}. If Endora runs on this same PC, use 127.0.0.1.\n\n" +
            "ENDORA REPLAY (Settings)\n" +
            $"  • ATEM: address {ip} (or 127.0.0.1), backend \"Network protocol (LibAtem)\".\n" +
            $"  • vMix: address {ip} (or 127.0.0.1), port {_settings.VmixPort}. Close the real vMix on this PC first: both use port 8099.\n" +
            $"  • ATEM input from vMix: {_settings.ReplayAtemInput}.\n" +
            $"  • Stinger: \"ATEM cut after\" {_settings.StingerCutPointMs} ms, \"Stinger length\" {_settings.StingerLengthMs} ms.\n" +
            $"  • Scoreboard: ATEM input {_settings.ScoreboardAtemInput}, key {(_settings.ScoreboardKeyer == ScoreboardKeyerChoice.Dsk2 ? "DSK 2" : "upstream key 1")}, \"Hide during replay\" on.\n\n" +
            "ENDORA SCORE (laptop app)\n" +
            $"  • ATEM IP {ip}, replay input {_settings.ReplayAtemInput}. Its score key goes on the same DSK 2 / key 1 as above.\n\n" +
            "To see Endora's real outputs inside the mock ATEM, set an input to \"This PC: a display\" or \"This PC: a window\" in ATEM inputs.\n" +
            "Windows Firewall: allow Endora Replay Tester on private networks (UDP 9910 and TCP 8099) when Endora runs on another PC.";
    }

    private static IReadOnlyList<string> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                .Select(a => a.Address.ToString()).Distinct().ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    // --- Log

    private FrameworkElement BuildLogTab()
    {
        var dock = new DockPanel();
        var copy = new Button { Content = "Copy log", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        copy.Click += (_, _) => Clipboard.SetText(string.Join(Environment.NewLine, _rig.LogEntries.Select(e => e.ToString())));
        DockPanel.SetDock(copy, Dock.Top);
        dock.Children.Add(copy);
        dock.Children.Add(_log);
        return dock;
    }

    private void AddLog(RigLogEntry e)
    {
        _log.Items.Add(e.ToString());
        while (_log.Items.Count > 1000) _log.Items.RemoveAt(0);
        if (_tabContent.Content is DockPanel d && d.Children.Contains(_log)) _log.ScrollIntoView(_log.Items[^1]);
    }

    // ------------------------------------------------------------------ settings form

    private void LoadSettingsIntoForm()
    {
        for (var i = 0; i < _inputRows.Count; i++)
        {
            var r = _settings.Inputs[i];
            _inputRows[i].Name.Text = r.Name;
            _inputRows[i].Kind.SelectedIndex = Array.FindIndex(Kinds, k => k.Kind == r.Kind);
            FillDetail(_inputRows[i].Kind, _inputRows[i].Detail);
            _inputRows[i].Detail.Text = r.Detail;
        }
        for (var i = 0; i < TesterSettings.CameraCount; i++) _camLinks[i].Text = _settings.CameraLinks[i];
        _replayInputBox.SelectedIndex = _settings.ReplayAtemInput - 1;
        _scoreInputBox.SelectedIndex = _settings.ScoreboardAtemInput - 1;
        _keyerBox.SelectedIndex = _settings.ScoreboardKeyer == ScoreboardKeyerChoice.Dsk2 ? 0 : 1;
        _scoreAtStart.IsChecked = _settings.ScoreboardOnAtStart;
        _fpsBox.Text = _settings.FramesPerSecond.ToString(CultureInfo.InvariantCulture);
        _stingerLen.Text = _settings.StingerLengthMs.ToString(CultureInfo.InvariantCulture);
        _stingerCut.Text = _settings.StingerCutPointMs.ToString(CultureInfo.InvariantCulture);
        _autoStop.Text = _settings.ReplayAutoStopSeconds.ToString(CultureInfo.InvariantCulture);
        _apiUrl.Text = _settings.EndoraApiUrl;
        _apiCode.Text = _settings.EndoraAccessCode;
        _team1.Text = _rig.Score.Batting;
        _team2.Text = _rig.Score.Bowling;
        _autoScore.IsChecked = _rig.Score.AutoScore;
        _playoutTitle.Text = _rig.Playout.Title;
    }

    private void ApplyForm()
    {
        for (var i = 0; i < _inputRows.Count; i++)
        {
            var (name, kind, detail) = _inputRows[i];
            _settings.Inputs[i] = new InputRoute
            {
                Name = name.Text.Trim(),
                Kind = kind.SelectedIndex >= 0 ? Kinds[kind.SelectedIndex].Kind : InputSourceKind.Black,
                Detail = detail.Text.Trim(),
            };
        }
        for (var i = 0; i < TesterSettings.CameraCount; i++) _settings.CameraLinks[i] = _camLinks[i].Text.Trim();
        _settings.ReplayAtemInput = _replayInputBox.SelectedIndex + 1;
        _settings.ScoreboardAtemInput = _scoreInputBox.SelectedIndex + 1;
        _settings.ScoreboardKeyer = _keyerBox.SelectedIndex == 1 ? ScoreboardKeyerChoice.UpstreamKey1 : ScoreboardKeyerChoice.Dsk2;
        _settings.ScoreboardOnAtStart = _scoreAtStart.IsChecked == true;
        if (int.TryParse(_fpsBox.Text, out var fps)) _settings.FramesPerSecond = fps;
        if (int.TryParse(_stingerLen.Text, out var len)) _settings.StingerLengthMs = len;
        if (int.TryParse(_stingerCut.Text, out var cut)) _settings.StingerCutPointMs = cut;
        if (double.TryParse(_autoStop.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var stop)) _settings.ReplayAutoStopSeconds = Math.Max(0, stop);
        _settings.EndoraApiUrl = _apiUrl.Text.Trim();
        _settings.EndoraAccessCode = _apiCode.Text.Trim();
        _rig.Score.Batting = _team1.Text.Trim();
        _rig.Score.Bowling = _team2.Text.Trim();
        _rig.Score.AutoScore = _autoScore.IsChecked == true;
        _rig.Playout.Title = string.IsNullOrWhiteSpace(_playoutTitle.Text) ? "PLAYOUT PC" : _playoutTitle.Text.Trim();
        _rig.ApplySettings();
        _videoTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(5, _settings.FramesPerSecond));
        LoadSettingsIntoForm();
        SaveSettings();
        RefreshSetupText();
    }

    private void SaveSettings()
    {
        try { _settings.Save(SettingsPath); }
        catch (IOException) { }
    }

    // ------------------------------------------------------------------ refresh

    private void RefreshVideo()
    {
        _rig.CopyLatest(RigPicture.Multiview, _multiviewBuffer);
        _multiview.WritePixels(new Int32Rect(0, 0, 1920, 1080), _multiviewBuffer, 1920 * 4, 0);
        if (_tabContent.Content is ScrollViewer { Content: StackPanel sp } && sp.Children.Contains(_vmixStatus))
        {
            _rig.CopyLatest(RigPicture.Input1 + _settings.ReplayAtemInput - 1, _vmixBuffer);
            _vmixPicture.WritePixels(new Int32Rect(0, 0, Frame.DefaultWidth, Frame.DefaultHeight), _vmixBuffer, Frame.DefaultWidth * 4, 0);
        }
    }

    private void RefreshStatus()
    {
        var s = _rig.Switcher.Snapshot;
        var clients = _rig.AtemServer.Clients;
        _atemChip.Text = _startError.Length > 0 ? _startError
            : $"ATEM mock · UDP {_rig.AtemServer.Port} · {(clients.Count == 0 ? "nobody connected" : string.Join(", ", clients.Select(c => c.EndPoint.Address.ToString())))}";
        _atemChip.Foreground = clients.Count > 0 ? Res("Green") : Res("Amber");
        var vc = _rig.Vmix.Clients;
        _vmixChip.Text = $"vMix mock · TCP {_rig.Vmix.Port} · {(vc.Count == 0 ? "nobody connected" : string.Join(", ", vc.Select(c => c.Name.Split(':')[0])))}";
        _vmixChip.Foreground = vc.Any(c => c.Tally) ? Res("Green") : Res("Amber");
        _ipChip.Text = "This PC: " + string.Join(", ", LocalAddresses().DefaultIfEmpty("127.0.0.1"));

        var tally = Compositor.ProgramTally(s);
        foreach (var (n, b) in _programButtons) b.Background = n == s.Program ? Res("Red") : tally.Contains(n) ? Res("RedSoft") : Res("Input");
        foreach (var (n, b) in _previewButtons) b.Background = n == s.Preview ? Res("Green") : Res("Input");
        _autoBtn.Background = s.InTransition ? Res("Red") : Res("Input");
        _dsk1Btn.Background = s.IsDskOnAir(1) ? Res("Red") : Res("Input");
        _dsk2Btn.Background = s.IsDskOnAir(2) ? Res("Red") : Res("Input");
        _key1Btn.Background = s.IsUskOnAir(1) ? Res("Red") : Res("Input");
        _ftbBtn.Background = s.FadeToBlack > 0 ? Res("Red") : Res("Input");
        if (!_tbar.IsMouseCaptureWithin) _tbar.Value = s.InTransition ? s.TransitionPosition : 0;

        for (var i = 0; i < TesterSettings.CameraCount; i++)
        {
            var video = _rig.Camera(i + 1).Video;
            _camStatus[i].Text = video is null ? "Drawn mock camera" : $"{video.Status}" + (video.FramesReceived > 0 ? $" · {video.FramesReceived} frames" : "");
            _camStatus[i].Foreground = video is null ? Res("Dim") : video.Status == "Playing" ? Res("Green") : Res("Amber");
        }
        _toolsStatus.Text = _toolsBtn.IsEnabled && !_toolsStatus.Text.StartsWith("Download", StringComparison.Ordinal)
            ? $"FFmpeg: {(_rig.Tools.HasFfmpeg ? "ready" : "missing")} · yt-dlp: {(_rig.Tools.HasYtDlp ? "ready" : "missing")}"
            : _toolsStatus.Text;
        var v = _rig.Vmix.Snapshot;
        _vmixStatus.Text =
            $"vMix Program: {v.Input(v.Active)?.Title ?? "?"}    Preview: {v.Input(v.Preview)?.Title ?? "?"}\n" +
            $"Replay: {(v.ReplayPlaying ? "PLAYING" : "paused")} · camera {v.ReplayCamera} · speed {v.ReplaySpeed * 100:0} %" +
            (v.StingerTo is not null ? $" · STINGER {v.StingerProgress * 100:0} %" : "") +
            $"\nConnected: {(v.Clients == 0 ? "nobody" : string.Join(", ", _rig.Vmix.Clients.Select(c => c.Name + (c.Tally && c.Acts ? " (subscribed)" : ""))))}";
    }

    private void RefreshUpdate()
    {
        _updateText.Text = _updates.Status;
        _installBtn.Visibility = _updates.ReadyVersion is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ helpers

    private Brush Res(string key) => (Brush)FindResource(key);

    private static TextBlock Chip() => new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

    private Border Pill(UIElement child) => new() { Style = (Style)FindResource("Pill"), Child = child, Margin = new Thickness(0, 0, 8, 4) };

    private static TextBox Box(double width = 90) => new() { Width = width };

    private static ComboBox InputPicker() => new() { Width = 70, ItemsSource = Enumerable.Range(1, AtemMockSwitcher.InputCount).ToArray() };

    private FrameworkElement Labeled(string label, FrameworkElement control)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 12, 6) };
        sp.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Label"), Margin = new Thickness(0, 0, 0, 3) });
        sp.Children.Add(control);
        return sp;
    }
}
