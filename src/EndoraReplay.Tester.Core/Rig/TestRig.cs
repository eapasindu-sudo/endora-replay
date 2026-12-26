using System.Diagnostics;
using EndoraReplay.Tester.Atem;
using EndoraReplay.Tester.Video;
using EndoraReplay.Tester.Vmix;

namespace EndoraReplay.Tester.Rig;

/// <summary>Which picture of the rig to show.</summary>
public enum RigPicture { Program, Preview, Multiview, Input1, Input2, Input3, Input4, Input5, Input6, Input7, Input8 }

/// <summary>A timestamped line of the tester's event log.</summary>
public sealed record RigLogEntry(DateTime Time, string Source, string Text)
{
    public override string ToString() => $"{Time:HH:mm:ss.fff}  {Source,-6} {Text}";
}

/// <summary>
/// The whole mock set-up in one place: the ATEM (switcher + network server), the replay PC (vMix + its output and the
/// scoreboard display), the playout PC, the cameras, and the render loop that draws every input, Program, Preview and
/// the multiview.
/// </summary>
public sealed class TestRig : IAsyncDisposable
{
    private readonly object _frameGate = new();
    private readonly object _logGate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<int, IFrameSource> _sources = [];
    private readonly Dictionary<int, Frame> _inputFrames = [];
    private readonly Dictionary<int, IFrameSource> _internal;
    private readonly List<RigLogEntry> _log = [];
    private readonly Dictionary<int, CameraSource> _cameras = [];
    private Frame _program = new(), _preview = new(), _multiview = new(1920, 1080);
    private Frame _programBack = new(), _previewBack = new(), _multiviewBack = new(1920, 1080);
    private readonly Dictionary<int, Frame> _inputFront = [];
    private CancellationTokenSource? _cts;
    private Task? _render;

    public TestRig(TesterSettings settings, Func<InputRoute, IFrameSource?>? captureFactory = null)
    {
        Settings = settings;
        CaptureFactory = captureFactory;
        Switcher = new AtemMockSwitcher(() => _clock.ElapsedMilliseconds);
        AtemServer = new AtemMockServer(Switcher);
        Vmix = new VmixMock(() => _clock.ElapsedMilliseconds);
        Score = new ScoreState();
        Tools = new VideoTools(settings.ToolsFolder);
        for (var i = 1; i <= VmixMock.CameraCount; i++) _cameras[i] = new CameraSource(i);
        VmixOutput = new VmixOutputSource(Vmix, n => _cameras.GetValueOrDefault(n));
        Scoreboard = new ScoreboardSource(Score);
        Playout = new PlayoutSource();
        _internal = new Dictionary<int, IFrameSource>
        {
            [0] = new SolidSource(0xFF000000, "Black"),
            [1000] = new BarsSource("ATEM COLOR BARS"),
            [2001] = new SolidSource(Frame.Rgb(200, 30, 30), "Color 1", "COLOR 1"),
            [2002] = new SolidSource(Frame.Rgb(30, 60, 200), "Color 2", "COLOR 2"),
            [3010] = new SolidSource(Frame.Rgb(30, 30, 34), "Media player 1", "MEDIA PLAYER 1"),
            [3011] = new SolidSource(0xFFFFFFFF, "Media player 1 key"),
            [3020] = new SolidSource(Frame.Rgb(30, 30, 34), "Media player 2", "MEDIA PLAYER 2"),
            [3021] = new SolidSource(0xFFFFFFFF, "Media player 2 key"),
        };
        foreach (var src in AtemMockSwitcher.ValidSources)
        {
            _inputFrames[src] = new Frame();
            _inputFront[src] = new Frame();
        }
        Switcher.Log += t => AddLog("ATEM", t);
        AtemServer.Log += t => AddLog("ATEM", t);
        Vmix.Log += t => AddLog("vMix", t);
        ApplySettings();
    }

    public TesterSettings Settings { get; }
    public Func<InputRoute, IFrameSource?>? CaptureFactory { get; }
    public AtemMockSwitcher Switcher { get; }
    public AtemMockServer AtemServer { get; }
    public VmixMock Vmix { get; }
    public ScoreState Score { get; }
    public VideoTools Tools { get; }

    /// <summary>The four shared cameras (they feed the ATEM inputs and the mock vMix camera inputs).</summary>
    public CameraSource Camera(int n) => _cameras[Math.Clamp(n, 1, VmixMock.CameraCount)];
    public VmixOutputSource VmixOutput { get; }
    public ScoreboardSource Scoreboard { get; }
    public PlayoutSource Playout { get; }
    public long NowMs => _clock.ElapsedMilliseconds;

    /// <summary>Mean luma (0-255) of the last Program frame and when it was drawn; the check uses it to spot black frames.</summary>
    public event Action<long, double>? ProgramFrame;

    public event Action<RigLogEntry>? LogAdded;

    public IReadOnlyList<RigLogEntry> LogEntries { get { lock (_logGate) return _log.ToArray(); } }

    public void AddLog(string source, string text)
    {
        var e = new RigLogEntry(DateTime.Now, source, text);
        lock (_logGate)
        {
            _log.Add(e);
            if (_log.Count > 5000) _log.RemoveRange(0, 1000);
        }
        LogAdded?.Invoke(e);
    }

    /// <summary>Applies input routing, names and vMix stinger settings. Call after changing <see cref="Settings"/>.</summary>
    public void ApplySettings()
    {
        Settings.Normalise();
        Vmix.StingerLengthMs = Settings.StingerLengthMs;
        Vmix.StingerCutPointMs = Settings.StingerCutPointMs;
        Vmix.ReplayAutoStopSeconds = Settings.ReplayAutoStopSeconds;
        for (var i = 1; i <= VmixMock.CameraCount; i++)
        {
            var cam = _cameras[i];
            var link = Settings.CameraLinks[i - 1].Trim();
            if (cam.Video?.Link == link || (cam.Video is null && link.Length == 0)) continue;
            var old = cam.Video;
            cam.Video = null;
            old?.Dispose();
            if (link.Length == 0) continue;
            var player = new VideoLinkPlayer(link, Tools);
            var n = i;
            player.Log += t => AddLog("Video", $"Camera {n}: {t}");
            cam.Video = player;
            AddLog("Video", $"Camera {i} plays {link}");
        }
        lock (_frameGate)
        {
            foreach (var old in _sources.Values) if (old is not CameraSource) (old as IDisposable)?.Dispose();
            _sources.Clear();
            for (var i = 0; i < Settings.Inputs.Count; i++) _sources[i + 1] = Create(Settings.Inputs[i], i + 1);
        }
        for (var i = 0; i < Settings.Inputs.Count; i++)
        {
            var name = Settings.Inputs[i].Name;
            if (!string.IsNullOrWhiteSpace(name) && Switcher.Name(i + 1) != name) Switcher.Rename(i + 1, name, "Tester");
        }
    }

    private IFrameSource Create(InputRoute r, int input) => r.Kind switch
    {
        InputSourceKind.Camera => CameraFor(r, input),
        InputSourceKind.Playout => Playout,
        InputSourceKind.ReplayPcVmix => VmixOutput,
        InputSourceKind.ReplayPcScoreboard => Scoreboard,
        InputSourceKind.Bars => new BarsSource($"HDMI {input}"),
        InputSourceKind.Black => new SolidSource(0xFF000000, "Black (nothing plugged in)"),
        InputSourceKind.DisplayCapture or InputSourceKind.WindowCapture or InputSourceKind.Ndi =>
            CaptureFactory?.Invoke(r) ?? new SolidSource(Frame.Rgb(40, 0, 0), "Capture not available", "CAPTURE NOT AVAILABLE"),
        _ => new SolidSource(0xFF000000, "Black"),
    };

    private IFrameSource CameraFor(InputRoute r, int input)
    {
        var n = int.TryParse(r.Detail, out var d) ? d : input;
        if (n is < 1 or > VmixMock.CameraCount) return new CameraSource(n, string.IsNullOrWhiteSpace(r.Name) ? null : r.Name.ToUpperInvariant());
        var cam = _cameras[n];
        if (!string.IsNullOrWhiteSpace(r.Name)) cam.Name = r.Name.ToUpperInvariant();
        return cam;
    }

    public string DescribeInput(int input)
    {
        lock (_frameGate) return _sources.TryGetValue(input, out var s) ? s.Description : "";
    }

    /// <summary>Starts the mock ATEM and vMix servers and the render loop.</summary>
    public void Start(bool render = true)
    {
        AtemServer.Start(Settings.AtemPort);
        Vmix.Start(Settings.VmixPort);
        if (Settings.ScoreboardOnAtStart) ScoreboardKey(true);
        if (!render) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _render = Task.Factory.StartNew(() => RenderLoop(ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Puts the scoreboard luma key on or off air, as the operator (or Endora's scoreboard button) would.</summary>
    public void ScoreboardKey(bool onAir)
    {
        if (Settings.ScoreboardKeyer == ScoreboardKeyerChoice.UpstreamKey1)
        {
            if (onAir) Switcher.ConfigureUsk(1, Settings.ScoreboardAtemInput, 3, 100, "Tester");
            Switcher.SetUskOnAir(1, onAir, "Tester");
        }
        else
        {
            if (onAir) Switcher.ConfigureDsk(2, Settings.ScoreboardAtemInput, 3, 100, "Tester");
            Switcher.SetDskOnAir(2, onAir, "Tester");
        }
    }

    public bool ScoreboardOnAir(AtemMockSnapshot s) =>
        Settings.ScoreboardKeyer == ScoreboardKeyerChoice.UpstreamKey1 ? s.IsUskOnAir(1) : s.IsDskOnAir(2);

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try { if (_render is not null) await _render.ConfigureAwait(false); } catch (Exception) { }
            _cts.Dispose();
        }
        await AtemServer.DisposeAsync().ConfigureAwait(false);
        await Vmix.DisposeAsync().ConfigureAwait(false);
        lock (_frameGate)
            foreach (var s in _sources.Values) (s as IDisposable)?.Dispose();
        foreach (var c in _cameras.Values) c.Video?.Dispose();
    }

    // ------------------------------------------------------------------ rendering

    private void RenderLoop(CancellationToken ct)
    {
        var next = _clock.ElapsedMilliseconds;
        while (!ct.IsCancellationRequested)
        {
            var interval = 1000 / Math.Max(1, Settings.FramesPerSecond);
            try { RenderOnce(); }
            catch (Exception e) { AddLog("Video", $"Render error: {e.Message}"); }
            next += interval;
            var wait = next - _clock.ElapsedMilliseconds;
            if (wait < -interval * 3) next = _clock.ElapsedMilliseconds; // fell behind: skip frames
            else if (wait > 0) Thread.Sleep((int)wait);
        }
    }

    /// <summary>Draws one frame of everything. Public for tests.</summary>
    public void RenderOnce()
    {
        var ms = _clock.ElapsedMilliseconds;
        Dictionary<int, IFrameSource> sources;
        lock (_frameGate) sources = new Dictionary<int, IFrameSource>(_sources);
        foreach (var (n, src) in sources) src.Render(_inputFrames[n], ms);
        foreach (var (n, src) in _internal) src.Render(_inputFrames[n], ms);

        var s = Switcher.Snapshot;
        Frame Input(int n) => _inputFrames.TryGetValue(n, out var f) ? f : _inputFrames[0];
        Compositor.Program(_programBack, s, Input);
        Compositor.Preview(_previewBack, s, Input);
        Compositor.Multiview(_multiviewBack, _programBack, _previewBack, s, Input, Compositor.ProgramTally(s));
        var luma = _programBack.MeanLuma();
        lock (_frameGate)
        {
            (_program, _programBack) = (_programBack, _program);
            (_preview, _previewBack) = (_previewBack, _preview);
            (_multiview, _multiviewBack) = (_multiviewBack, _multiview);
            for (var i = 1; i <= AtemMockSwitcher.InputCount; i++) _inputFrames[i].Pixels.CopyTo(_inputFront[i].Pixels, 0);
        }
        ProgramFrame?.Invoke(ms, luma);
    }

    public (int Width, int Height) Size(RigPicture picture) => picture == RigPicture.Multiview ? (1920, 1080) : (Frame.DefaultWidth, Frame.DefaultHeight);

    /// <summary>Copies the latest picture into <paramref name="destination"/> (Width*Height pixels).</summary>
    public void CopyLatest(RigPicture picture, uint[] destination)
    {
        lock (_frameGate)
        {
            var f = picture switch
            {
                RigPicture.Program => _program,
                RigPicture.Preview => _preview,
                RigPicture.Multiview => _multiview,
                _ => _inputFront[picture - RigPicture.Input1 + 1],
            };
            f.Pixels.AsSpan(0, Math.Min(f.Pixels.Length, destination.Length)).CopyTo(destination);
        }
    }
}
