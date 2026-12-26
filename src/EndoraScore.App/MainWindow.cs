using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using EndoraReplay.App.Output;
using EndoraReplay.App.Services;
using EndoraReplay.Core.Config;
using EndoraReplay.Core.Services;
using EndoraReplay.Hardware.Ndi;

namespace EndoraScore.App;

/// <summary>
/// Operator screen on the laptop's own display: a live mirror of what goes to the ATEM, the three output modes,
/// the score link, the playout NDI source, the HDMI output and the optional ATEM key.
/// </summary>
public sealed class MainWindow : Window
{
    private readonly ScoreLinkSettings _s;
    private readonly DiagnosticsService _diag;
    private readonly ScoreOutputWindow _output;
    private readonly NdiLiveReceiver _ndi = new("Endora Score");
    private readonly AtemScoreKey _atem;
    private readonly UpdateService _updates;
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly ScoreSiteReplayClient _site = new(new System.Net.Http.HttpClient());
    private bool _loading;
    private bool _switching;
    private bool _manualReplay;
    private bool _replayOnAir;

    // Header chips
    private readonly (Ellipse Dot, TextBlock Text) _outChip = ChipParts(), _scoreChip = ChipParts(), _ndiChip = ChipParts(), _atemChip = ChipParts();
    private readonly Border _onAir = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(10, 0, 0, 0) };
    private readonly TextBlock _onAirText = new() { FontWeight = FontWeights.Black, FontSize = 13, Foreground = Brushes.White };
    private readonly Button _updateBtn = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(10, 0, 0, 0) };

    // Monitor + modes
    private readonly TextBlock _monitorLabel = new() { FontSize = 12, FontWeight = FontWeights.Bold };
    private readonly Dictionary<ScoreOutputMode, ToggleButton> _modeButtons = [];
    private readonly ToggleButton _keyBtn = new() { MinHeight = 64 };
    private readonly ToggleButton _replayBtn = new() { MinHeight = 64 };
    private readonly Border _alert = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock _alertText = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White };
    private readonly TextBlock _lastLog = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };

    // Settings
    private readonly TextBox _url = new() { MinHeight = 34 };
    private readonly Slider _zoom = new() { Minimum = 25, Maximum = 200, TickFrequency = 5, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _zoomText = new() { Width = 48, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _scoreStatus = Status();
    private readonly ComboBox _ndiSource = new() { IsEditable = true, MinHeight = 34 };
    private readonly Button _ndiConnect = new();
    private readonly CheckBox _ndiAuto = new();
    private readonly TextBlock _ndiStatus = Status();
    private readonly Button _ndiInstall = new() { Content = "Install NDI Runtime", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _display = new() { MinHeight = 34 };
    private readonly TextBlock _displayStatus = Status();
    private readonly CheckBox _atemOn = new();
    private readonly TextBox _atemIp = new() { MinHeight = 34 };
    private readonly TextBox _atemInput = new() { MinHeight = 34, Width = 70, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _keyer = new() { MinHeight = 34 };
    private readonly CheckBox _autoKey = new();
    private readonly TextBlock _atemStatus = Status();
    private readonly StackPanel _atemFields = new();
    private readonly ComboBox _fit = new() { MinHeight = 34 };
    private readonly ComboBox _look = new() { MinHeight = 34 };
    private readonly PasswordBox _siteKey = new() { MinHeight = 34 };
    private readonly CheckBox _followAtem = new();
    private readonly TextBox _replayInput = new() { MinHeight = 34, Width = 70, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _replayStatus = Status();
    private readonly StackPanel _siteFields = new();

    public MainWindow(ScoreLinkSettings settings, DiagnosticsService diagnostics)
    {
        _s = settings;
        _diag = diagnostics;
        _atem = new AtemScoreKey(diagnostics);
        _updates = new UpdateService(settings.Updates, diagnostics, "score");
        Title = "Endora Score";
        Width = 1280;
        Height = 800;
        MinWidth = 1000;
        MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Res("Bg");
        Foreground = Res("Text");
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/endora.ico"));

        _output = new ScoreOutputWindow(diagnostics, ScoreLinkSettings.DefaultFolder);
        _output.StatusChanged += () => Dispatcher.BeginInvoke(Refresh);
        _ndi.FrameArrived += f => _output.SubmitFrame(f.Width, f.Height, f.Stride, f.Data);
        _ndi.StateChanged += (st, text) =>
        {
            _diag.Log(st is NdiLiveState.Error or NdiLiveState.NoVideo ? LogSeverity.Warning : LogSeverity.Info, LogCategory.Capture, "NDI: " + text);
            Dispatcher.BeginInvoke(Refresh);
        };
        _atem.StateChanged += _ => Dispatcher.BeginInvoke(Refresh);
        _diag.EventLogged += e => Dispatcher.BeginInvoke(() =>
        {
            _lastLog.Text = $"{e.Utc.ToLocalTime():HH:mm:ss}  {e.Category}  {e.Message}";
            _lastLog.Foreground = e.Severity >= LogSeverity.Warning ? Res("Amber") : Res("Dim");
        });
        _updates.Changed += () => Dispatcher.BeginInvoke(RefreshUpdate);

        var root = new DockPanel { Margin = new Thickness(18) };
        var header = BuildHeader();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var footer = BuildFooter();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var body = new Grid { Margin = new Thickness(0, 14, 0, 10) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(400) });
        var left = BuildLeft();
        body.Children.Add(left);
        var right = BuildSettings();
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        root.Children.Add(body);
        Content = root;

        LoadForm();
        PreviewKeyDown += OnKey;
        Loaded += async (_, _) => await StartAsync();
        Closing += async (_, _) => await ShutdownAsync();
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    // ------------------------------------------------------------------ start / stop

    private async Task StartAsync()
    {
        _diag.Info(LogCategory.App, $"Endora Score {UpdateService.CurrentVersionText} started");
        _output.Apply(_s);
        if (_s.NdiAutoConnect && !string.IsNullOrWhiteSpace(_s.NdiSource)) _ndi.Start(_s.NdiSource);
        await _atem.ApplyAsync(_s.Atem);
        _ = _updates.RunBackgroundAsync(_cts.Token);
        _ = FindNdiSourcesAsync();
        _ = SiteSyncLoopAsync(_cts.Token);
        Refresh();
    }

    /// <summary>Keeps the score site told whether a replay is on air (score-site look only).</summary>
    private async Task SiteSyncLoopAsync(CancellationToken ct)
    {
        var lastStatus = "";
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_s.Replay.Look == ScoreReplayLook.ScoreSite)
                {
                    await _site.SyncAsync(_s.ScoreUrl, _s.Replay.SiteKey, _replayOnAir, ct);
                    if (_site.Status != lastStatus)
                    {
                        lastStatus = _site.Status;
                        _diag.Log(_site.LastCallOk ? LogSeverity.Info : LogSeverity.Warning, LogCategory.Output, "Replay: " + _site.Status);
                    }
                }
                await Task.Delay(500, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ShutdownAsync()
    {
        _timer.Stop();
        if (_replayOnAir && _s.Replay.Look == ScoreReplayLook.ScoreSite)
            await _site.SyncAsync(_s.ScoreUrl, _s.Replay.SiteKey, false, CancellationToken.None);
        await _cts.CancelAsync();
        _ndi.Dispose();
        _output.Close();
        await _atem.DisposeAsync();
        Save();
    }

    private void Save()
    {
        try { _s.Save(ScoreLinkSettings.DefaultSettingsPath); }
        catch (Exception e) { _diag.Error(LogCategory.App, "Could not save settings: " + e.Message); }
    }

    // ------------------------------------------------------------------ layout

    private UIElement BuildHeader()
    {
        var row = new DockPanel { LastChildFill = false };
        var logo = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Assets/endora-mark.png")), Height = 40, Margin = new Thickness(0, 0, 12, 0) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        row.Children.Add(logo);
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "ENDORA SCORE", FontSize = 18, FontWeight = FontWeights.Black });
        title.Children.Add(new TextBlock { Text = "Score link + playout NDI → laptop HDMI → ATEM", Foreground = Res("Dim"), FontSize = 12 });
        row.Children.Add(title);
        _onAir.Child = _onAirText;
        row.Children.Add(_onAir);

        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(chips, Dock.Right);
        chips.Children.Add(Pill("HDMI", _outChip));
        chips.Children.Add(Pill("SCORE", _scoreChip));
        chips.Children.Add(Pill("NDI", _ndiChip));
        chips.Children.Add(Pill("ATEM", _atemChip));
        _updateBtn.Style = (Style)FindResource("BtnBlue");
        _updateBtn.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Restart Endora Score now to install the update? The HDMI output goes black for a few seconds.",
                    "Install update", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                _updates.ApplyAndRestart();
        };
        chips.Children.Add(_updateBtn);
        row.Children.Add(chips);
        return row;
    }

    private UIElement BuildLeft()
    {
        var col = new DockPanel();

        var modes = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        for (var i = 0; i < 5; i++) modes.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(i >= 3 ? 0.9 : 1, GridUnitType.Star) });
        AddMode(modes, 0, ScoreOutputMode.ScoreOnBlack, "SCORE ONLY", "on black · for the ATEM key", "F1");
        AddMode(modes, 1, ScoreOutputMode.NdiWithScore, "NDI + SCORE", "playout picture, score on top", "F2");
        AddMode(modes, 2, ScoreOutputMode.NdiOnly, "NDI ONLY", "playout picture, no score", "F3");
        _replayBtn.Style = (Style)FindResource("ToggleBtn");
        _replayBtn.Margin = new Thickness(10, 0, 0, 0);
        _replayBtn.Click += (_, _) => ToggleManualReplay();
        Grid.SetColumn(_replayBtn, 3);
        modes.Children.Add(_replayBtn);
        _keyBtn.Style = (Style)FindResource("ToggleBtn");
        _keyBtn.Margin = new Thickness(10, 0, 0, 0);
        _keyBtn.Click += async (_, _) => await ToggleKeyAsync();
        Grid.SetColumn(_keyBtn, 4);
        modes.Children.Add(_keyBtn);
        DockPanel.SetDock(modes, Dock.Bottom);

        var alertRow = new DockPanel();
        alertRow.Children.Add(_alertText);
        _alert.Child = alertRow;
        DockPanel.SetDock(_alert, Dock.Bottom);
        col.Children.Add(modes);
        col.Children.Add(_alert);

        // Confidence monitor: a live mirror of the output window itself, score page included.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        head.Children.Add(new TextBlock { Text = "OUTPUT TO ATEM", Style = (Style)FindResource("H2"), VerticalAlignment = VerticalAlignment.Center });
        _monitorLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _monitorLabel.VerticalAlignment = VerticalAlignment.Center;
        _monitorLabel.Foreground = Res("Dim");
        head.Children.Add(_monitorLabel);
        DockPanel.SetDock(head, Dock.Top);
        var mirror = new Rectangle { Fill = new VisualBrush(_output.Root) { Stretch = Stretch.Uniform } };
        var screen = new Border
        {
            Background = Brushes.Black, BorderBrush = Res("Line2"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Child = new Viewbox { Stretch = Stretch.Uniform, Child = new Grid { Width = 1920, Height = 1080, Children = { mirror } } },
        };
        var card = new DockPanel();
        card.Children.Add(head);
        card.Children.Add(screen);
        col.Children.Add(new Border { Style = (Style)FindResource("Card"), Padding = new Thickness(14), Child = card });
        return col;
    }

    private void AddMode(Grid g, int column, ScoreOutputMode mode, string title, string sub, string key)
    {
        var b = new ToggleButton { Style = (Style)FindResource("ToggleBtn"), MinHeight = 64, Margin = new Thickness(column == 0 ? 0 : 10, 0, 0, 0) };
        b.Content = ButtonContent(title, sub, key);
        b.Click += async (_, _) => await SetModeAsync(mode);
        Grid.SetColumn(b, column);
        g.Children.Add(b);
        _modeButtons[mode] = b;
    }

    private UIElement BuildSettings()
    {
        var form = new StackPanel();

        form.Children.Add(Section("SCORE LINK", "The scoring service's overlay link (the one you would open in a browser or OBS)."));
        _url.LostFocus += (_, _) => ApplyUrl();
        _url.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyUrl(); };
        form.Children.Add(_url);
        var urlButtons = new UniformGrid { Rows = 1, Margin = new Thickness(0, 8, 0, 0) };
        urlButtons.Children.Add(Btn("Load link", (_, _) => ApplyUrl()));
        urlButtons.Children.Add(Btn("Reload  (F5)", (_, _) => _output.Reload(), new Thickness(8, 0, 0, 0)));
        urlButtons.Children.Add(Btn("Paste", (_, _) => { if (Clipboard.ContainsText()) { _url.Text = Clipboard.GetText().Trim(); ApplyUrl(); } }, new Thickness(8, 0, 0, 0)));
        form.Children.Add(urlButtons);
        var zoomRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        zoomRow.Children.Add(new TextBlock { Text = "Zoom", Width = 60, Foreground = Res("Dim"), VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(_zoomText, Dock.Right);
        zoomRow.Children.Add(_zoomText);
        zoomRow.Children.Add(_zoom);
        _zoom.ValueChanged += (_, _) =>
        {
            _zoomText.Text = $"{_zoom.Value:0} %";
            if (_loading) return;
            _s.ZoomPercent = (int)_zoom.Value;
            _output.Apply(_s);
            Save();
        };
        form.Children.Add(zoomRow);
        form.Children.Add(_scoreStatus);

        form.Children.Add(Section("PLAYOUT NDI", "The playout PC's NDI output (Endora Replay, vMix…). Same network as this laptop."));
        var ndiRow = new DockPanel();
        var find = Btn("Find", async (_, _) => await FindNdiSourcesAsync(), new Thickness(8, 0, 0, 0));
        DockPanel.SetDock(find, Dock.Right);
        ndiRow.Children.Add(find);
        ndiRow.Children.Add(_ndiSource);
        form.Children.Add(ndiRow);
        _ndiConnect.Style = (Style)FindResource("BtnBase");
        _ndiConnect.Margin = new Thickness(0, 8, 0, 0);
        _ndiConnect.Click += (_, _) => ToggleNdi();
        form.Children.Add(_ndiConnect);
        form.Children.Add(SwitchRow(_ndiAuto, "Connect when the app starts"));
        _ndiAuto.Click += (_, _) => { _s.NdiAutoConnect = _ndiAuto.IsChecked == true; Save(); };
        _ndiInstall.Style = (Style)FindResource("BtnBlue");
        _ndiInstall.Click += async (_, _) => await InstallNdiAsync();
        form.Children.Add(_ndiInstall);
        form.Children.Add(_ndiStatus);

        form.Children.Add(Section("HDMI OUTPUT", "The laptop's HDMI port that is plugged into the ATEM. Windows must be set to Extend (Win+P)."));
        var dispRow = new DockPanel();
        var refresh = Btn("Refresh", (_, _) => FillDisplays(), new Thickness(8, 0, 0, 0));
        DockPanel.SetDock(refresh, Dock.Right);
        dispRow.Children.Add(refresh);
        dispRow.Children.Add(_display);
        form.Children.Add(dispRow);
        _display.SelectionChanged += (_, _) =>
        {
            if (_loading || _display.SelectedItem is not ComboBoxItem { Tag: DisplayInfo d }) return;
            _s.OutputDisplay = d.DeviceName;
            _output.Apply(_s);
            Save();
        };
        _fit.Items.Add(new ComboBoxItem { Content = "Fill the screen (no black bars)", Tag = ScoreVideoFit.Fill });
        _fit.Items.Add(new ComboBoxItem { Content = "Fit the whole picture (black bars)", Tag = ScoreVideoFit.Fit });
        _fit.Items.Add(new ComboBoxItem { Content = "Stretch to the screen", Tag = ScoreVideoFit.Stretch });
        _fit.SelectionChanged += (_, _) =>
        {
            if (_loading || _fit.SelectedItem is not ComboBoxItem { Tag: ScoreVideoFit f }) return;
            _s.VideoFit = f;
            _output.Apply(_s);
            Save();
        };
        form.Children.Add(Field("NDI picture size", _fit));
        form.Children.Add(_displayStatus);

        form.Children.Add(Section("ATEM (OPTIONAL)", "Lets this app put the score key on and off air. It never changes Program or Preview."));
        form.Children.Add(SwitchRow(_atemOn, "Control the ATEM score key"));
        _atemOn.Click += async (_, _) => await ApplyAtemAsync();
        _atemFields.Children.Add(Field("ATEM IP address", _atemIp));
        _atemFields.Children.Add(Field("ATEM input of this laptop", _atemInput));
        _keyer.Items.Add(new ComboBoxItem { Content = "DSK 2 (downstream key)", Tag = ScoreboardKeyer.Dsk2 });
        _keyer.Items.Add(new ComboBoxItem { Content = "Upstream key 1 (keeps the DSKs free)", Tag = ScoreboardKeyer.UpstreamKey1 });
        _atemFields.Children.Add(Field("Key", _keyer));
        _atemFields.Children.Add(SwitchRow(_autoKey, "Key on with SCORE ONLY, off with the NDI modes"));
        _atemIp.LostFocus += async (_, _) => await ApplyAtemAsync();
        _atemInput.LostFocus += async (_, _) => await ApplyAtemAsync();
        _keyer.SelectionChanged += async (_, _) => await ApplyAtemAsync();
        _autoKey.Click += async (_, _) => await ApplyAtemAsync();
        form.Children.Add(_atemFields);
        form.Children.Add(_atemStatus);

        form.Children.Add(Section("REPLAY", "While a replay is on air the score hides and a turning REPLAY badge shows at the bottom right. F4 = replay on/off by hand."));
        _look.Items.Add(new ComboBoxItem { Content = "Score site does it (overlay link + replay key)", Tag = ScoreReplayLook.ScoreSite });
        _look.Items.Add(new ComboBoxItem { Content = "This app does it (any score link)", Tag = ScoreReplayLook.App });
        form.Children.Add(Field("Who hides the score and shows REPLAY", _look));
        _siteFields.Children.Add(Field("Replay key (scorer panel → Web version: vMix script)", _siteKey));
        form.Children.Add(_siteFields);
        form.Children.Add(SwitchRow(_followAtem, "Replay is on air when the ATEM Program is the replay input"));
        form.Children.Add(Field("ATEM replay input", _replayInput));
        _look.SelectionChanged += (_, _) => ApplyReplaySettings();
        _siteKey.LostFocus += (_, _) => ApplyReplaySettings();
        _followAtem.Click += (_, _) => ApplyReplaySettings();
        _replayInput.LostFocus += (_, _) => ApplyReplaySettings();
        form.Children.Add(_replayStatus);

        return new Border
        {
            Style = (Style)FindResource("Card"), Padding = new Thickness(16, 4, 16, 16),
            Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = form },
        };
    }

    private UIElement BuildFooter()
    {
        var row = new DockPanel();
        var hint = new TextBlock
        {
            Text = $"F1 Score only · F2 NDI + score · F3 NDI only · F4 replay · F5 reload score · F8 score key      v{UpdateService.CurrentVersionText}",
            Foreground = Res("Mute"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(hint, Dock.Right);
        row.Children.Add(hint);
        row.Children.Add(_lastLog);
        return row;
    }

    // ------------------------------------------------------------------ form

    private void LoadForm()
    {
        _loading = true;
        _url.Text = _s.ScoreUrl ?? "";
        _zoom.Value = Math.Clamp(_s.ZoomPercent, 25, 200);
        _zoomText.Text = $"{_zoom.Value:0} %";
        _ndiSource.Text = _s.NdiSource ?? "";
        _ndiAuto.IsChecked = _s.NdiAutoConnect;
        _atemOn.IsChecked = _s.Atem.Enabled;
        _atemIp.Text = _s.Atem.Address;
        _atemInput.Text = _s.Atem.LaptopInput.ToString();
        _keyer.SelectedIndex = _s.Atem.Keyer == ScoreboardKeyer.UpstreamKey1 ? 1 : 0;
        _autoKey.IsChecked = _s.Atem.AutoKey;
        _fit.SelectedIndex = (int)_s.VideoFit;
        _look.SelectedIndex = _s.Replay.Look == ScoreReplayLook.App ? 1 : 0;
        _siteKey.Password = _s.Replay.SiteKey ?? "";
        _followAtem.IsChecked = _s.Replay.FollowAtem;
        _replayInput.Text = _s.Replay.AtemInput.ToString();
        FillDisplays();
        _loading = false;
    }

    private void FillDisplays()
    {
        var was = _loading;
        _loading = true;
        _display.Items.Clear();
        foreach (var d in DisplayInfo.List())
        {
            var item = new ComboBoxItem { Content = d.IsPrimary ? $"{d} — laptop screen" : d.ToString(), Tag = d, IsEnabled = !d.IsPrimary };
            _display.Items.Add(item);
            if (string.Equals(d.DeviceName, _s.OutputDisplay, StringComparison.OrdinalIgnoreCase)) _display.SelectedItem = item;
        }
        // First run: pick the only non-primary display, which is the HDMI port on a laptop.
        if (_display.SelectedItem is null && string.IsNullOrWhiteSpace(_s.OutputDisplay))
        {
            var external = _display.Items.OfType<ComboBoxItem>().Where(i => i.Tag is DisplayInfo { IsPrimary: false }).ToList();
            if (external.Count == 1)
            {
                _display.SelectedItem = external[0];
                _s.OutputDisplay = ((DisplayInfo)external[0].Tag).DeviceName;
                Save();
            }
        }
        _loading = was;
        _output.Apply(_s);
    }

    private void ApplyUrl()
    {
        var url = _url.Text.Trim();
        if (url.Length > 0 && !url.Contains("://")) url = "https://" + url;
        _url.Text = url;
        if (url == (_s.ScoreUrl ?? "")) return;
        _s.ScoreUrl = url.Length == 0 ? null : url;
        _output.Apply(_s);
        Save();
    }

    private async Task FindNdiSourcesAsync()
    {
        if (NdiRuntime.UnavailableReason is not null)
        {
            Refresh();
            return;
        }
        _ndiStatus.Text = "Looking for NDI sources on the network…";
        var list = await Task.Run(() => NdiLiveReceiver.FindSources(3000));
        var typed = _ndiSource.Text;
        _ndiSource.Items.Clear();
        foreach (var n in list.OrderBy(n => n)) _ndiSource.Items.Add(n);
        _ndiSource.Text = typed;
        // First run: one source on the network is almost certainly the playout.
        if (string.IsNullOrWhiteSpace(typed) && list.Count == 1) _ndiSource.Text = list[0];
        _diag.Info(LogCategory.Capture, list.Count == 0 ? "No NDI sources found on the network." : $"NDI sources: {string.Join(", ", list)}");
        Refresh();
    }

    private void ToggleNdi()
    {
        if (_ndi.State is not NdiLiveState.Stopped)
        {
            _ndi.Stop();
            _output.ClearVideo();
            Refresh();
            return;
        }
        var name = _ndiSource.Text.Trim();
        if (name.Length == 0)
        {
            ShowAlert("Choose the playout NDI source first (press Find).", "Amber");
            return;
        }
        _s.NdiSource = name;
        Save();
        _ndi.Start(name);
        Refresh();
    }

    private async Task InstallNdiAsync()
    {
        _ndiInstall.IsEnabled = false;
        var progress = new Progress<string>(t => _ndiStatus.Text = t);
        var error = await Task.Run(() => NdiRuntimeInstaller.DownloadAndRunAsync(progress, _cts.Token));
        _ndiInstall.IsEnabled = true;
        if (error is not null) ShowAlert(error, "Red");
        await FindNdiSourcesAsync();
    }

    private async Task ApplyAtemAsync()
    {
        if (_loading) return;
        _s.Atem.Enabled = _atemOn.IsChecked == true;
        _s.Atem.Address = _atemIp.Text.Trim();
        if (int.TryParse(_atemInput.Text.Trim(), out var input) && input is >= 1 and <= 40) _s.Atem.LaptopInput = input;
        else _atemInput.Text = _s.Atem.LaptopInput.ToString();
        if (_keyer.SelectedItem is ComboBoxItem { Tag: ScoreboardKeyer k }) _s.Atem.Keyer = k;
        _s.Atem.AutoKey = _autoKey.IsChecked == true;
        Save();
        await _atem.ApplyAsync(_s.Atem);
        Refresh();
    }

    private void ApplyReplaySettings()
    {
        if (_loading) return;
        var oldLook = _s.Replay.Look;
        if (_look.SelectedItem is ComboBoxItem { Tag: ScoreReplayLook l }) _s.Replay.Look = l;
        var key = _siteKey.Password.Trim();
        _s.Replay.SiteKey = key.Length == 0 ? null : key;
        _s.Replay.FollowAtem = _followAtem.IsChecked == true;
        if (int.TryParse(_replayInput.Text.Trim(), out var input) && input is >= 1 and <= 40) _s.Replay.AtemInput = input;
        else _replayInput.Text = _s.Replay.AtemInput.ToString();
        // Changing who draws the replay look while a replay is on air: end it at the old place so nothing stays hidden.
        if (oldLook == ScoreReplayLook.ScoreSite && _s.Replay.Look != oldLook && _replayOnAir)
            _ = _site.SyncAsync(_s.ScoreUrl, _s.Replay.SiteKey, false, CancellationToken.None);
        _output.Apply(_s);
        Save();
        Refresh();
    }

    private void ToggleManualReplay()
    {
        _manualReplay = !_manualReplay;
        _diag.Info(LogCategory.Output, _manualReplay ? "REPLAY pressed (by hand)." : "REPLAY released (by hand).");
        Refresh();
    }

    /// <summary>Works out whether a replay is on air and applies it to the output (app look) or the score site.</summary>
    private void UpdateReplay()
    {
        var on = ScoreReplayPolicy.ReplayOnAir(_s, _atem.Connected, _atem.ProgramInput, _manualReplay);
        _replayOnAir = on;
        _output.SetReplay(on);
    }

    // ------------------------------------------------------------------ actions

    private async Task SetModeAsync(ScoreOutputMode mode)
    {
        if (_switching) return;
        _switching = true;
        try
        {
            var change = ScoreKeyPolicy.KeyAfterModeChange(mode, _atem.KeyOnAir, _s.Atem.AutoKey);
            // The key must be off BEFORE the NDI picture appears, or the ATEM keys the playout picture over Program.
            if (change == false)
            {
                if (await _atem.SetKeyAsync(false) is { } why)
                {
                    ShowAlert($"Could not take the score key off ({why}). Output not changed. Take the key off on the ATEM, then try again.", "Red");
                    return;
                }
                await Task.Delay(120);
            }
            _s.Mode = mode;
            if (mode != ScoreOutputMode.ScoreOnBlack && _ndi.State == NdiLiveState.Stopped && !string.IsNullOrWhiteSpace(_s.NdiSource))
                _ndi.Start(_s.NdiSource);
            _output.Apply(_s);
            Save();
            _diag.Info(LogCategory.Output, "Output mode: " + ModeName(mode));
            if (change == true)
            {
                // Give the output a frame or two to show black under the score before the key goes on.
                await Task.Delay(120);
                if (await _atem.SetKeyAsync(true) is { } why) ShowAlert($"Score key not put on air: {why}", "Amber");
            }
            if (mode != ScoreOutputMode.ScoreOnBlack && !_s.Atem.Enabled)
                ShowAlert("Check that the luma key of the laptop input is OFF on the ATEM, or the playout picture is keyed over Program.", "Amber");
        }
        finally
        {
            _switching = false;
            Refresh();
        }
    }

    private async Task ToggleKeyAsync()
    {
        if (!_s.Atem.Enabled)
        {
            ShowAlert("Turn on \"Control the ATEM score key\" (right) to use this button.", "Amber");
            Refresh();
            return;
        }
        var on = !_atem.KeyOnAir;
        if (on && !ScoreKeyPolicy.KeyAllowed(_s.Mode))
        {
            ShowAlert("The score key can only go on air with SCORE ONLY (F1): with the NDI picture underneath, the key would lay the playout picture over Program.", "Amber");
            Refresh();
            return;
        }
        if (await _atem.SetKeyAsync(on) is { } why) ShowAlert(why, "Red");
        Refresh();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.F1: _ = SetModeAsync(ScoreOutputMode.ScoreOnBlack); break;
            case Key.F2: _ = SetModeAsync(ScoreOutputMode.NdiWithScore); break;
            case Key.F3: _ = SetModeAsync(ScoreOutputMode.NdiOnly); break;
            case Key.F4: ToggleManualReplay(); break;
            case Key.F5: _output.Reload(); break;
            case Key.F8: _ = ToggleKeyAsync(); break;
            default: return;
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------ status

    private string? _alertMessage;
    private DateTime _alertUntil;

    private void ShowAlert(string text, string color)
    {
        _alertMessage = text;
        _alertUntil = DateTime.UtcNow.AddSeconds(12);
        _alert.Background = Res(color + "Soft");
        _alert.BorderBrush = Res(color);
        _alert.BorderThickness = new Thickness(1);
        _alertText.Text = text;
        _alert.Visibility = Visibility.Visible;
    }

    private void Refresh()
    {
        UpdateReplay();
        foreach (var (mode, b) in _modeButtons) b.IsChecked = _s.Mode == mode;

        // Replay
        var siteLook = _s.Replay.Look == ScoreReplayLook.ScoreSite;
        _siteFields.Visibility = siteLook ? Visibility.Visible : Visibility.Collapsed;
        _replayBtn.IsChecked = _replayOnAir;
        _replayBtn.Background = _replayOnAir ? Res("Red") : Res("Panel2");
        _replayBtn.Content = ButtonContent(_replayOnAir ? "REPLAY ON" : "REPLAY", _manualReplay ? "pressed by hand" : _replayOnAir ? $"ATEM Program = input {_s.Replay.AtemInput}" : "score hides, badge shows", "F4");
        string replayText;
        var replayWarn = false;
        if (siteLook)
        {
            var (_, problem) = ScoreSiteReplayClient.BuildUrl(_s.ScoreUrl, _s.Replay.SiteKey, true);
            replayWarn = problem is not null || !_site.LastCallOk;
            replayText = problem ?? (_site.Status == "Idle" ? "Ready: the score site's overlay hides itself and shows its REPLAY roundel." : _site.Status);
        }
        else replayText = _replayOnAir ? "Replay on air: score hidden, REPLAY badge showing." : "Ready: this app hides the score and shows its REPLAY badge.";
        if (_s.Replay.FollowAtem && !_s.Atem.Enabled)
        {
            replayText += "\nFollowing the ATEM needs \"Control the ATEM score key\" on (above); until then use F4.";
            replayWarn = true;
        }
        _replayStatus.Text = replayText;
        _replayStatus.Foreground = replayWarn ? Res("Amber") : Res("Dim");

        // HDMI output
        SetChip(_outChip, _output.OutputReady ? "Green" : "Red", _output.Display is { } d && _output.OutputReady ? d.DeviceName.Replace(@"\\.\", "") : "not set");
        _displayStatus.Text = _output.OutputStatus;
        _displayStatus.Foreground = _output.OutputReady ? Res("Dim") : Res("Amber");

        // Score page
        var scoreNeeded = _s.Mode != ScoreOutputMode.NdiOnly;
        SetChip(_scoreChip, _output.ScoreReady ? "Green" : scoreNeeded ? "Red" : "Mute", _output.ScoreReady ? "showing" : string.IsNullOrWhiteSpace(_s.ScoreUrl) ? "no link" : "not loaded");
        _scoreStatus.Text = _output.ScoreStatus;
        _scoreStatus.Foreground = _output.ScoreReady ? Res("Dim") : Res("Amber");

        // NDI
        var ndiMissing = NdiRuntime.UnavailableReason;
        _ndiInstall.Visibility = ndiMissing is null ? Visibility.Collapsed : Visibility.Visible;
        var ndiOk = _ndi.State == NdiLiveState.Receiving;
        var ndiNeeded = _s.Mode != ScoreOutputMode.ScoreOnBlack;
        SetChip(_ndiChip, ndiOk ? "Green" : _ndi.State is NdiLiveState.Connecting ? "Amber" : ndiNeeded ? "Red" : "Mute",
            ndiOk ? _ndi.StatusText.Split(' ')[0] : _ndi.State.ToString().ToLowerInvariant());
        _ndiStatus.Text = ndiMissing ?? (_ndi.State == NdiLiveState.Stopped ? "Not connected." : $"{_ndi.SourceName}: {_ndi.StatusText}");
        _ndiStatus.Foreground = ndiOk || (!ndiNeeded && ndiMissing is null) ? Res("Dim") : Res("Amber");
        _ndiConnect.Content = _ndi.State == NdiLiveState.Stopped ? "Connect" : "Disconnect";
        if (ndiOk && _output.Display is { RefreshHz: > 0 } disp)
        {
            var fps = ParseFps(_ndi.StatusText);
            if (fps > 0 && Math.Abs(disp.RefreshHz - fps) > 1 && Math.Abs(disp.RefreshHz - Math.Round(fps)) > 1)
            {
                _ndiStatus.Text += $"\nThe HDMI output runs at {disp.RefreshHz} Hz but NDI is {fps:0.##} fps: set the HDMI display to {Math.Round(fps)} Hz so motion stays smooth.";
                _ndiStatus.Foreground = Res("Amber");
            }
        }

        // ATEM
        _atemFields.Visibility = _s.Atem.Enabled ? Visibility.Visible : Visibility.Collapsed;
        SetChip(_atemChip, !_s.Atem.Enabled ? "Mute" : _atem.Connected ? "Green" : "Amber", !_s.Atem.Enabled ? "manual" : _atem.Connected ? "connected" : "connecting");
        _atemStatus.Text = _atem.Status;
        _atemStatus.Foreground = !_s.Atem.Enabled || _atem.Connected ? Res("Dim") : Res("Amber");
        var keyOn = _atem.KeyOnAir;
        _keyBtn.IsChecked = keyOn;
        _keyBtn.IsEnabled = _s.Atem.Enabled;
        _keyBtn.Content = ButtonContent(keyOn ? "KEY ON AIR" : "KEY OFF", _s.Atem.Enabled ? $"{_atem.KeyerName} · input {_s.Atem.LaptopInput}" : "ATEM control off", "F8");
        _keyBtn.Background = keyOn ? Res("Red") : Res("Panel2");

        // Header badge: what the ATEM gets.
        _onAirText.Text = ModeName(_s.Mode).ToUpperInvariant() + (keyOn ? " · KEYED" : "") + (_replayOnAir ? " · REPLAY" : "");
        _onAir.Background = keyOn ? Res("Red") : _s.Mode == ScoreOutputMode.ScoreOnBlack ? Res("Panel2") : Res("Blue");
        _monitorLabel.Text = _output.OutputReady ? $"{ModeName(_s.Mode)} · {_output.OutputStatus}" : "Not going out: no HDMI output chosen";

        // Alert: a recent message, otherwise the first set-up problem.
        if (_alertMessage is not null && DateTime.UtcNow > _alertUntil) _alertMessage = null;
        if (_alertMessage is null)
        {
            var problem = _s.Validate().FirstOrDefault();
            if (problem is null) _alert.Visibility = Visibility.Collapsed;
            else
            {
                _alert.Background = Res("AmberSoft");
                _alert.BorderBrush = Res("Amber");
                _alert.BorderThickness = new Thickness(1);
                _alertText.Text = "Set-up: " + problem;
                _alert.Visibility = Visibility.Visible;
            }
        }
    }

    private void RefreshUpdate()
    {
        var ready = _updates.Status == UpdateStatus.ReadyToInstall;
        _updateBtn.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        _updateBtn.Content = $"Restart & install v{_updates.AvailableVersion}";
    }

    private static double ParseFps(string status)
    {
        var at = status.IndexOf('@');
        if (at < 0) return 0;
        var part = status[(at + 1)..].Trim().Split(' ')[0];
        return double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var v) ? v : 0;
    }

    private static string ModeName(ScoreOutputMode m) => m switch
    {
        ScoreOutputMode.ScoreOnBlack => "Score only",
        ScoreOutputMode.NdiWithScore => "NDI + score",
        _ => "NDI only",
    };

    // ------------------------------------------------------------------ small helpers

    private Brush Res(string key) => (Brush)FindResource(key);

    private static (Ellipse, TextBlock) ChipParts() =>
        (new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center },
         new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center });

    private void SetChip((Ellipse Dot, TextBlock Text) chip, string color, string text)
    {
        chip.Dot.Fill = Res(color);
        chip.Text.Text = text;
    }

    private Border Pill(string label, (Ellipse Dot, TextBlock Text) chip)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(chip.Dot);
        row.Children.Add(new TextBlock { Text = label + "  ", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Res("Dim"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(chip.Text);
        return new Border { Style = (Style)FindResource("Pill"), Child = row };
    }

    private UIElement ButtonContent(string title, string sub, string key)
    {
        var p = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var t = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        t.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Black, VerticalAlignment = VerticalAlignment.Center });
        t.Children.Add(new Border
        {
            Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(5, 0, 5, 0), CornerRadius = new CornerRadius(4),
            BorderBrush = Res("Line2"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = key, FontSize = 10, Foreground = Res("Dim") },
        });
        p.Children.Add(t);
        p.Children.Add(new TextBlock { Text = sub, FontSize = 11, FontWeight = FontWeights.Normal, Foreground = Res("Dim"), HorizontalAlignment = HorizontalAlignment.Center });
        return p;
    }

    private UIElement Section(string title, string help)
    {
        var p = new StackPanel { Margin = new Thickness(0, 14, 0, 8) };
        p.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2") });
        p.Children.Add(new TextBlock { Text = help, Foreground = Res("Mute"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        return p;
    }

    private UIElement Field(string label, FrameworkElement input)
    {
        var p = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(new TextBlock { Text = label, Foreground = Res("Dim"), FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        p.Children.Add(input);
        return p;
    }

    private UIElement SwitchRow(CheckBox box, string label)
    {
        box.Style = (Style)FindResource("Switch");
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(box, Dock.Right);
        row.Children.Add(box);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    private Button Btn(string text, RoutedEventHandler click, Thickness? margin = null)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("BtnBase"), Margin = margin ?? new Thickness(0) };
        b.Click += click;
        return b;
    }

    private static TextBlock Status() => new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
}
