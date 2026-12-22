using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EndoraReplay.App.Services;
using EndoraReplay.Core.Input;
using EndoraReplay.Core.Model;
using EndoraReplay.Core.Services;
using EndoraReplay.Core.Vmix;
using EndoraReplay.Hardware.Video;

namespace EndoraReplay.App.Views;

/// <summary>
/// Operator screen for vMix replay mode: vMix makes the replays, Endora cuts the ATEM onto the vMix input (with the
/// vMix stinger keyed over live), hides the scoreboard and brings everything back when the replay ends.
/// </summary>
public partial class VmixWindow : Window
{
    private static readonly (string Title, string Sub)[] FlowSteps =
    [
        ("vMix replay plays", "replay input starts"),
        ("ATEM cuts", "to the vMix input"),
        ("Scoreboard off", "hidden for the replay"),
        ("Replay ends", "replay input stops"),
        ("ATEM back", "to the live camera"),
        ("Scoreboard on", "back on air"),
    ];

    private readonly AppHost _host;
    private readonly KeyBindingService _keys;
    private readonly ObservableCollection<LogRow> _log = [];
    private readonly DispatcherTimer _uiTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Border> _nodes = [];
    private readonly Dictionary<VmixTransition, ToggleButton> _inBtns = [], _outBtns = [];
    private WriteableBitmap? _vmixBmp, _programBmp;
    private int _historyShown = -1;
    private bool _closing;
    private string? _transientError;
    private DateTime _transientUntil;

    public VmixWindow(AppHost host)
    {
        _host = host;
        _keys = new KeyBindingService(host.Settings.KeyBindings);
        InitializeComponent();
        LogList.ItemsSource = _log;
        VersionText.Text = $"vMIX REPLAY MODE · v{UpdateService.CurrentVersionText}";
        Loaded += OnLoaded;
    }

    private Brush B(string key) => (Brush)FindResource(key);
    private VmixSettings V => _host.Settings.Vmix;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        BuildFlow();
        BuildSegments();
        foreach (var ev in _host.Diagnostics.Recent(150).Reverse()) AddLog(ev);
        _host.Diagnostics.EventLogged += ev => Dispatcher.BeginInvoke(() => AddLog(ev));
        _ = _host.Updates.RunBackgroundAsync(_cts.Token);
        _uiTimer.Tick += (_, _) => RefreshUi();
        _uiTimer.Start();
        _ = Task.Run(() => RenderLoopAsync(_cts.Token));
        RefreshUi();
    }

    // ================= building =================

    private void BuildFlow()
    {
        FlowNodes.Children.Clear();
        _nodes.Clear();
        for (var i = 0; i < FlowSteps.Length; i++)
        {
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, Foreground = B("Mute") });
            sp.Children.Add(new TextBlock { Text = FlowSteps[i].Title, FontSize = 14, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 6, 0, 0) });
            sp.Children.Add(new TextBlock { Text = FlowSteps[i].Sub, FontSize = 11.5, Foreground = B("Dim"), Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
            var node = new Border
            {
                Child = sp, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10),
                Background = B("Panel2"), BorderBrush = B("Line"), Margin = new Thickness(0, 0, i < FlowSteps.Length - 1 ? 22 : 0, 0),
            };
            var cell = new Grid();
            cell.Children.Add(node);
            if (i < FlowSteps.Length - 1)
                cell.Children.Add(new TextBlock { Text = "›", FontSize = 22, Foreground = B("Mute"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
            FlowNodes.Children.Add(cell);
            _nodes.Add(node);
        }
    }

    private void BuildSegments()
    {
        foreach (var (seg, map, isIn) in new[] { (InSeg, _inBtns, true), (OutSeg, _outBtns, false) })
        {
            seg.Children.Clear();
            map.Clear();
            foreach (var (label, mode) in new[] { ("Cut", VmixTransition.Cut), ("Mix", VmixTransition.Mix), ("Stinger", VmixTransition.VmixStinger) })
            {
                var b = new ToggleButton { Content = label, Style = (Style)FindResource("SegBtn") };
                b.Click += async (_, _) => await SetTransitionAsync(isIn, mode);
                seg.Children.Add(b);
                map[mode] = b;
            }
        }
    }

    private async Task SetTransitionAsync(bool isIn, VmixTransition mode)
    {
        var s = _host.CloneSettings();
        if (isIn) s.Vmix.TransitionIn = mode; else s.Vmix.TransitionOut = mode;
        await _host.ApplyAsync(s);
        RefreshUi();
    }

    // ================= actions =================

    private void OnCutToReplay(object sender, RoutedEventArgs e) => Run(OperatorActions.Replay);
    private void OnBackToLive(object sender, RoutedEventArgs e) => Run(OperatorActions.Live);

    private void OnScoreOn(object sender, RoutedEventArgs e) => ShowError(SetScoreboard(true));
    private void OnScoreOff(object sender, RoutedEventArgs e) => ShowError(SetScoreboard(false));

    private string? SetScoreboard(bool onAir)
    {
        _host.Vmix.ForgetScoreboardHidden();
        return _host.SetScoreboard(onAir);
    }

    private async void OnHideToggle(object sender, RoutedEventArgs e)
    {
        var s = _host.CloneSettings();
        s.Scoreboard.HideDuringReplay = HideToggle.IsChecked == true;
        await _host.ApplyAsync(s);
    }

    private async void OnAutoToggle(object sender, RoutedEventArgs e)
    {
        var s = _host.CloneSettings();
        s.Vmix.Auto = AutoToggle.IsChecked == true;
        await _host.ApplyAsync(s);
        _host.Vmix.SetAuto(s.Vmix.Auto);
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        var history = sender == HistoryTab;
        HistoryTab.IsChecked = history;
        LogTab.IsChecked = !history;
        HistoryScroll.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        LogList.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Run(string action) => ShowError(_host.Operator.Execute(action, origin: "operator"));

    private void ShowError(string? err)
    {
        if (err is null) return;
        _transientError = err;
        _transientUntil = DateTime.UtcNow.AddSeconds(4);
        RefreshUi();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OnOpenSettings(this, e);
            e.Handled = true;
            return;
        }
        var action = _keys.ActionFor(key, Keyboard.Modifiers);
        if (action is null) return;
        if (!e.IsRepeat) Run(action);
        e.Handled = true;
    }

    // ================= refresh =================

    private void RefreshUi()
    {
        var s = _host.Settings;
        var v = s.Vmix;
        var vm = _host.Vmix;
        var atem = _host.Atem.Snapshot;
        var state = vm.State;
        var overrideOn = _host.Automation.OverrideActive;

        // Header
        VmixDot.Fill = vm.VmixConnected ? B("Green") : B("Red");
        VmixText.Text = vm.VmixConnected ? v.Host : $"offline · {v.Host}";
        AtemDot.Fill = atem.Connected ? B("Green") : B("Red");
        AtemText.Text = atem.Connected ? (string.IsNullOrEmpty(atem.ModelName) ? s.Atem.Address : atem.ModelName) + (_host.Atem.IsSimulated ? " · SIMULATED" : "") : "offline";
        var sb = s.Scoreboard;
        ScoreDot.Fill = !sb.Enabled ? B("Mute") : _host.Scoreboard.Ready ? B("Green") : B("Amber");
        ScoreText.Text = sb.Enabled ? $"Display → IN {sb.AtemInput}" : "not set up";
        RemoteText.Text = _host.Remote.IsRunning ? $"{_host.Remote.Clients.Count}" : "off";
        ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
        PgmText.Text = atem.ProgramInput is { } p ? InputLabel(atem, p) : "—";
        PvwText.Text = atem.PreviewInput is { } pv ? InputLabel(atem, pv) : "—";

        var (stateText, fg, bg) = state switch
        {
            _ when overrideOn => ("MANUAL OVERRIDE", "Red", "RedSoft"),
            VmixFlowState.OnAir or VmixFlowState.GoingIn => ("REPLAY ON AIR", "Text", "Red"),
            VmixFlowState.GoingOut => ("BACK TO LIVE", "Amber", "AmberSoft"),
            VmixFlowState.Offline => ("vMIX OFFLINE", "Amber", "AmberSoft"),
            _ => (v.Auto ? "AUTO · STANDBY" : "MANUAL · STANDBY", "Dim", "Panel2"),
        };
        StateText.Text = stateText;
        StateText.Foreground = B(fg);
        StateDot.Fill = state is VmixFlowState.Idle ? (v.Auto ? B("Green") : B("Amber")) : B(fg);
        StateChip.Background = B(bg);
        StateChip.BorderBrush = state is VmixFlowState.OnAir or VmixFlowState.GoingIn ? B("Red") : B("Line2");

        // vMix monitor
        var replay = vm.ReplayInputInfo;
        VmixMonMeta.Text = replay is null ? $"replay input \"{v.ReplayInput}\" not found" : $"Input {replay.Number} · {replay.Title} → ATEM IN {v.AtemInput}";
        var playing = vm.ReplayActive;
        VmixPlayText.Text = playing ? "PLAYING" : vm.VmixConnected ? "STOPPED" : "OFFLINE";
        VmixPlayText.Foreground = playing ? B("Red") : B("Dim");
        VmixPlayChip.Background = playing ? B("RedSoft") : B("Panel2");
        VmixMonDot.Fill = playing ? B("Red") : B("Violet");
        var onAir = state is VmixFlowState.OnAir or VmixFlowState.GoingOut;
        VmixMon.BorderBrush = onAir ? B("Red") : B("Line");
        VmixMon.BorderThickness = new Thickness(onAir ? 2 : 1);
        OnAirTime.Text = onAir ? $"ON AIR {vm.OnAirSeconds:0.0} s" : "STANDBY";
        ProgramMeta.Text = atem.ProgramInput is { } pp ? InputLabel(atem, pp) : "—";

        // Scoreboard monitor + controls
        var scoreOn = _host.ScoreboardOnAir;
        ScoreMeta.Text = sb.Enabled ? $"→ ATEM IN {sb.AtemInput} · {(sb.Keyer == Core.Config.ScoreboardKeyer.Dsk2 ? "DSK 2" : "upstream key 1")}" : "not set up";
        var (scoreWord, scoreBrush, scoreBg) = !sb.Enabled ? ("NOT SET UP", "Mute", "Panel2")
            : scoreOn ? ("ON AIR", "Green", "GreenSoft")
            : vm.ScoreboardHiddenForReplay ? ("HIDDEN", "Amber", "AmberSoft") : ("OFF", "Dim", "Panel2");
        ScoreBig.Text = scoreWord;
        ScoreBig.Foreground = B(scoreBrush);
        ScoreChipText.Text = scoreWord;
        ScoreChipText.Foreground = B(scoreBrush);
        ScoreChip.Background = B(scoreBg);
        ScoreUrl.Text = sb.Enabled ? $"{sb.Url} · {_host.Scoreboard.Status}" : "Settings → Output → Scoreboard";
        ScoreOnBtn.Background = scoreOn ? B("GreenSoft") : B("Panel2");
        ScoreOnBtn.BorderBrush = scoreOn ? B("Green") : B("Line2");
        ScoreOnBtn.Foreground = scoreOn ? B("Green") : B("Dim");
        ScoreOffBtn.Background = !scoreOn && sb.Enabled ? B("AmberSoft") : B("Panel2");
        ScoreOffBtn.BorderBrush = !scoreOn && sb.Enabled ? B("Amber") : B("Line2");
        ScoreOffBtn.Foreground = !scoreOn && sb.Enabled ? B("Amber") : B("Dim");
        ScoreOnBtn.IsEnabled = ScoreOffBtn.IsEnabled = sb.Enabled;
        HideToggle.IsChecked = sb.HideDuringReplay;
        ScoreNote.Text = $"Back on after replay: {v.ScoreboardBackDelayMs / 1000.0:0.0} s";

        // Manual buttons
        CutHint.Text = $"ATEM → IN {v.AtemInput}{KeyHint(OperatorActions.Replay)}";
        LiveHint.Text = $"ATEM → {(onAir || state == VmixFlowState.GoingIn ? $"IN {vm.ReturnInput}" : "live")}{KeyHint(OperatorActions.Live)}";
        CutBtn.IsEnabled = state is VmixFlowState.Idle or VmixFlowState.Offline;
        LiveBtn.IsEnabled = state is VmixFlowState.OnAir or VmixFlowState.GoingIn;

        // Automation
        AutoToggle.IsChecked = v.Auto;
        foreach (var (mode, b) in _inBtns) b.IsChecked = v.TransitionIn == mode;
        foreach (var (mode, b) in _outBtns) b.IsChecked = v.TransitionOut == mode;

        // Flow
        var done = vm.StepsDone;
        for (var i = 0; i < _nodes.Count; i++)
        {
            var n = _nodes[i];
            var k = (TextBlock)((StackPanel)n.Child).Children[0];
            var isDone = i < done;
            var isCur = state is not (VmixFlowState.Idle or VmixFlowState.Offline) && i == done;
            k.Text = (isDone ? "✓  " : isCur ? "●  " : "") + $"STEP {i + 1}";
            k.Foreground = isDone ? B("Green") : isCur ? B("Red") : B("Mute");
            n.BorderBrush = isDone ? B("Green") : isCur ? B("Red") : B("Line");
            n.Background = isCur ? B("RedSoft") : B("Panel2");
        }
        var (chip, chipFg, chipBg, desc) = state switch
        {
            VmixFlowState.Offline => ("vMIX OFFLINE", "Amber", "AmberSoft", $"Trying to reach vMix at {v.Host}:{v.Port}. Manual buttons still work."),
            VmixFlowState.GoingIn => ("GOING TO REPLAY", "Red", "RedSoft", "Stinger and cut to the vMix replay in progress."),
            VmixFlowState.OnAir => ($"REPLAY ON AIR · {vm.OnAirSeconds:0.0} S", "Red", "RedSoft", $"When vMix stops the replay, Endora goes back to IN {vm.ReturnInput} and puts the scoreboard back."),
            VmixFlowState.GoingOut => ("BACK TO LIVE", "Amber", "AmberSoft", "Going back to the live camera."),
            _ when !v.Auto => ("AUTO OFF", "Amber", "AmberSoft", "Automatic cycle is off. Use CUT TO REPLAY and BACK TO LIVE."),
            _ => ("WATCHING vMIX", "Green", "GreenSoft", "Waiting for a replay to start in vMix. Everything below happens on its own."),
        };
        if (_transientError is not null && DateTime.UtcNow < _transientUntil) (chip, chipFg, chipBg, desc) = ("NOTE", "Amber", "AmberSoft", _transientError);
        FlowChipText.Text = chip;
        FlowChipText.Foreground = B(chipFg);
        FlowChip.Background = B(chipBg);
        FlowDesc.Text = desc;

        RefreshConnection(vm, v);
        RefreshHistory(vm);
    }

    private void RefreshConnection(VmixReplayService vm, VmixSettings v)
    {
        ConnChipText.Text = vm.VmixConnected ? "● CONNECTED" : "OFFLINE";
        ConnChipText.Foreground = vm.VmixConnected ? B("Green") : B("Amber");
        ConnChip.Background = vm.VmixConnected ? B("GreenSoft") : B("AmberSoft");
        var replay = vm.ReplayInputInfo;
        var cells = new (string K, string V)[]
        {
            ("REPLAY INPUT", replay is null ? $"{v.ReplayInput} ?" : $"{replay.Number} · {replay.Title}"),
            ("ATEM INPUT", $"IN {v.AtemInput}"),
            ("TRIGGER", v.Trigger == VmixTrigger.ReplayPlays ? "Replay plays" : "Replay on vMix out"),
            ("vMIX", string.IsNullOrEmpty(vm.VmixState.Version) ? "—" : vm.VmixState.Version),
        };
        if (ConnGrid.Children.Count != cells.Length)
        {
            ConnGrid.Children.Clear();
            foreach (var _ in cells)
            {
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Style = (Style)FindResource("Label"), Foreground = B("Mute"), FontSize = 10 });
                sp.Children.Add(new TextBlock { FontSize = 14, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
                ConnGrid.Children.Add(new Border { Child = sp, Background = B("Panel2"), BorderBrush = B("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 9, 11, 9), Margin = new Thickness(0, 0, 8, 8) });
            }
        }
        for (var i = 0; i < cells.Length; i++)
        {
            var sp = (StackPanel)((Border)ConnGrid.Children[i]).Child;
            ((TextBlock)sp.Children[0]).Text = cells[i].K;
            ((TextBlock)sp.Children[1]).Text = cells[i].V;
        }
        string? problem = null;
        if (vm.VmixConnected && replay is null) problem = $"vMix has no input called \"{v.ReplayInput}\". Check Settings → vMix replay.";
        else if (vm.VmixConnected && v.TransitionIn == VmixTransition.VmixStinger && vm.VmixState.Find(v.BlackInput) is null)
            problem = $"vMix has no black input \"{v.BlackInput}\" for the stinger. Add a black Colour input in vMix.";
        ConnProblem.Text = problem ?? "";
        ConnProblem.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshHistory(VmixReplayService vm)
    {
        var history = vm.History;
        var today = history.Where(h => h.StartLocal.Date == DateTime.Today).ToList();
        CountText.Text = today.Count.ToString();
        CountDetail.Text = today.Count == 0 ? "" : $"{today.Count(h => !h.Manual)} auto · {today.Count(h => h.Manual)} manual";
        CountAvg.Text = today.Count == 0 ? "" : $"Avg {today.Average(h => h.OnAirSeconds):0.0} s on air";
        var key = history.Count * 10 + (int)vm.State;
        if (key == _historyShown) return;
        _historyShown = key;
        HistoryList.Children.Clear();
        if (vm.State is VmixFlowState.OnAir or VmixFlowState.GoingIn or VmixFlowState.GoingOut)
            HistoryList.Children.Add(HistoryRow(DateTime.Now.ToString("HH:mm:ss"), "Now playing", "Scoreboard hidden", null, live: true));
        foreach (var h in history.Take(50))
            HistoryList.Children.Add(HistoryRow(h.StartLocal.ToString("HH:mm:ss"), $"Replay #{h.Number}", $"{h.OnAirSeconds:0.0} s · {(h.Manual ? "manual cut" : "✓ auto cut")}", h.Problem, live: false));
        if (HistoryList.Children.Count == 0)
            HistoryList.Children.Add(new TextBlock { Text = "No replays yet. They show up here as vMix plays them.", Foreground = B("Mute"), Margin = new Thickness(14), TextWrapping = TextWrapping.Wrap });
    }

    private Border HistoryRow(string time, string title, string detail, string? problem, bool live)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = time, Style = (Style)FindResource("Mono"), FontSize = 12, Foreground = B("Dim"), VerticalAlignment = VerticalAlignment.Center });
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Bold });
        sp.Children.Add(new TextBlock { Text = problem is null ? detail : $"{detail} · {problem}", FontSize = 11.5, Foreground = problem is null ? B("Dim") : B("Amber"), Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(sp, 1);
        g.Children.Add(sp);
        var chip = new Border
        {
            Style = (Style)FindResource("SmallChip"), Background = live ? B("RedSoft") : B("Panel2"),
            Child = new TextBlock { Text = live ? "ON AIR" : "DONE", FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = live ? B("Red") : B("Dim") },
        };
        Grid.SetColumn(chip, 2);
        g.Children.Add(chip);
        return new Border
        {
            Child = g, Padding = new Thickness(14, 10, 14, 10), BorderBrush = live ? B("Red") : B("Line"),
            BorderThickness = live ? new Thickness(2, 0, 0, 1) : new Thickness(0, 0, 0, 1),
            Background = live ? B("RedSoft") : Brushes.Transparent,
        };
    }

    private string KeyHint(string action) =>
        _host.Settings.KeyBindings.TryGetValue(action, out var g) && !string.IsNullOrWhiteSpace(g) ? $" · {KeyBindingService.Pretty(g)}" : "";

    private static string InputLabel(AtemSnapshot s, int input) => s.InputNames?.ContainsKey(input) == true ? $"{input} · {s.InputName(input)}" : $"IN {input}";

    private void AddLog(LogEvent e)
    {
        if (e.Severity == LogSeverity.Debug) return;
        var color = e.Severity switch
        {
            LogSeverity.Error or LogSeverity.Critical => B("Red"),
            LogSeverity.Warning => B("Amber"),
            _ => e.Category switch
            {
                LogCategory.Vmix => B("Violet"),
                LogCategory.Atem => B("Red"),
                LogCategory.Scoreboard => B("Amber"),
                _ => B("Dim"),
            },
        };
        _log.Insert(0, new LogRow(e.Utc.ToLocalTime().ToString("HH:mm:ss.fff"), e.Category, e.Message, color));
        while (_log.Count > 300) _log.RemoveAt(_log.Count - 1);
    }

    // ================= pictures =================

    private async Task RenderLoopAsync(CancellationToken ct)
    {
        long lastVmix = -1, lastProgram = -1;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var cap = _host.Capture;
                var vmixFrame = V.PreviewSourceId is { } vid ? cap.GetLatest(vid) : null;
                if (vmixFrame is not null && vmixFrame.FrameNumber != lastVmix)
                {
                    lastVmix = vmixFrame.FrameNumber;
                    var img = JpegCodec.Decode(vmixFrame, 2);
                    await Dispatcher.InvokeAsync(() => { Blit(ref _vmixBmp, VmixImage, img); VmixNoPicture.Visibility = Visibility.Collapsed; });
                }
                else if (vmixFrame is null && lastVmix != -2)
                {
                    lastVmix = -2;
                    await Dispatcher.InvokeAsync(() => VmixNoPicture.Visibility = Visibility.Visible);
                }

                if (cap.ProgramSourceId is { } pid && cap.GetLatest(pid) is { } prog && prog.FrameNumber != lastProgram)
                {
                    lastProgram = prog.FrameNumber;
                    var img = JpegCodec.Decode(prog, 2);
                    await Dispatcher.InvokeAsync(() => { Blit(ref _programBmp, ProgramImage, img); ProgramNoPicture.Visibility = Visibility.Collapsed; });
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                _host.Diagnostics.Warn(LogCategory.App, $"Preview render: {e.Message}");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private static void Blit(ref WriteableBitmap? bmp, Image target, BgraImage img)
    {
        if (bmp is null || bmp.PixelWidth != img.Width || bmp.PixelHeight != img.Height)
        {
            bmp = new WriteableBitmap(img.Width, img.Height, 96, 96, PixelFormats.Bgra32, null);
            target.Source = bmp;
        }
        bmp.WritePixels(new Int32Rect(0, 0, img.Width, img.Height), img.Pixels, img.Stride, 0);
    }

    // ================= windows =================

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow(_host, SettingsWindow.Page.Vmix) { Owner = this };
        w.ShowDialog();
        _keys.Load(_host.Settings.KeyBindings);
        RefreshUi();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        if (_host.Vmix.State is VmixFlowState.OnAir or VmixFlowState.GoingIn or VmixFlowState.GoingOut &&
            MessageBox.Show(this, "A replay is on air. Close Endora anyway?", "Endora Replay", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = true;
        _closing = true;
        _uiTimer.Stop();
        await _cts.CancelAsync();
        try { await _host.DisposeAsync(); }
        catch (Exception) { }
        Application.Current.Shutdown();
    }
}
