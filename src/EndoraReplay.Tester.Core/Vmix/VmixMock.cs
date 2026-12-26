using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using System.Xml.XPath;

namespace EndoraReplay.Tester.Vmix;

/// <summary>One input of the mock vMix.</summary>
public sealed record VmixMockInput(int Number, string Type, string Title, string ShortTitle);

/// <summary>A FUNCTION call received by the mock vMix, with the time it arrived (tester clock, ms).</summary>
public sealed record VmixFunctionCall(long AtMs, string Function, string? Query, string From)
{
    public string? Arg(string name)
    {
        if (string.IsNullOrEmpty(Query)) return null;
        foreach (var part in Query.Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals(name, StringComparison.OrdinalIgnoreCase)) return Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return null;
    }

    public int? Input => int.TryParse(Arg("Input"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    public override string ToString() => string.IsNullOrEmpty(Query) ? Function : $"{Function} {Query}";
}

/// <summary>What the vMix output shows right now, for the picture source.</summary>
public sealed record VmixMockSnapshot(
    int Active,
    int Preview,
    bool ReplayPlaying,
    double ReplaySpeed,
    int ReplayCamera,
    double ReplayPositionSeconds,
    int? StingerFrom,
    int? StingerTo,
    double StingerProgress,
    int StingerLengthMs,
    int StingerCutPointMs,
    IReadOnlyList<VmixMockInput> Inputs,
    int Clients)
{
    public VmixMockInput? Input(int number) => Inputs.FirstOrDefault(i => i.Number == number);
}

/// <summary>
/// A vMix stand-in for the replay PC, speaking the vMix TCP API on port 8099 the way Endora Replay uses it: XML,
/// XMLTEXT, TALLY, SUBSCRIBE TALLY/ACTS, FUNCTION. It has a black Colour input, a Replay input (play, pause, events,
/// cameras, speed) and five camera inputs, camera 5 being the drone (the same cameras the ATEM gets), and runs Stinger1-4 with a length and a transition point, swapping Program at
/// the transition point as vMix does.
/// </summary>
public sealed class VmixMock : IAsyncDisposable
{
    public const int DefaultPort = 8099;
    public const string Version = "27.0.0.49";
    public const int BlackInput = 1;
    public const int ReplayInput = 2;
    public const int FirstCameraInput = 3;
    public const int CameraCount = 5;

    private sealed class Client(TcpClient tcp, string name)
    {
        public TcpClient Tcp { get; } = tcp;
        public string Name { get; } = name;
        public NetworkStream Stream { get; } = tcp.GetStream();
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public bool Tally;
        public bool Acts;
    }

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<long> _now;
    private readonly List<Client> _clients = [];
    private readonly List<VmixFunctionCall> _calls = [];
    private readonly List<VmixMockInput> _inputs =
    [
        new(BlackInput, "Colour", "Black", "Black"),
        new(ReplayInput, "Replay", "Replay - A", "Replay"),
        new(3, "Capture", "Camera 1", "Cam 1"),
        new(4, "Capture", "Camera 2", "Cam 2"),
        new(5, "Capture", "Camera 3", "Cam 3"),
        new(6, "Capture", "Camera 4", "Cam 4"),
        new(7, "Capture", "Camera 5 (Drone)", "Drone"),
    ];
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _accept, _timer;

    private int _active = BlackInput;
    private int _preview = ReplayInput;
    private bool _playing;
    private double _speed = 1;
    private int _camera = 1;
    private double _position;
    private long _positionAt;
    private long _playStartedAt;
    private int? _stingerFrom, _stingerTo;
    private long _stingerStart = -1;
    private bool _stingerSwapped;
    private readonly List<(double In, double Out)> _events = [];
    private double? _markIn;

    public VmixMock(Func<long>? clockMs = null) => _now = clockMs ?? (() => _clock.ElapsedMilliseconds);

    /// <summary>Stinger length in ms (vMix: Stinger 1 duration).</summary>
    public int StingerLengthMs { get; set; } = 1000;

    /// <summary>Stinger transition point in ms: Program changes here, and the stinger covers the whole picture.</summary>
    public int StingerCutPointMs { get; set; } = 500;

    /// <summary>The replay stops by itself after this many seconds of playing (the end of the event). 0 = never.</summary>
    public double ReplayAutoStopSeconds { get; set; } = 8;

    public int Port { get; private set; }
    public bool IsRunning => _listener is not null;
    public long NowMs => _now();

    public event Action? Changed;
    public event Action<VmixFunctionCall>? FunctionCalled;
    public event Action<string>? Log;

    public IReadOnlyList<VmixFunctionCall> Calls { get { lock (_gate) return _calls.ToArray(); } }

    /// <summary>Clients connected and the names of what they subscribed to.</summary>
    public IReadOnlyList<(string Name, bool Tally, bool Acts)> Clients
    {
        get { lock (_gate) return _clients.Select(c => (c.Name, c.Tally, c.Acts)).ToArray(); }
    }

    public VmixMockSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                var now = _now();
                var progress = _stingerStart < 0 ? 0 : Math.Clamp((now - _stingerStart) / (double)Math.Max(1, StingerLengthMs), 0, 1);
                return new VmixMockSnapshot(_active, _preview, _playing, _speed, _camera, PositionAt(now), _stingerFrom, _stingerTo, progress,
                    StingerLengthMs, StingerCutPointMs, _inputs.ToArray(), _clients.Count);
            }
        }
    }

    // ------------------------------------------------------------------ server

    public void Start(int port = DefaultPort, IPAddress? bind = null)
    {
        if (_listener is not null) return;
        var l = new TcpListener(bind ?? IPAddress.Any, port);
        l.Start();
        _listener = l;
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        _accept = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _timer = Task.Run(() => TimerLoopAsync(_cts.Token));
        Log?.Invoke($"Mock vMix listening on TCP {Port}");
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        Client[] clients;
        lock (_gate)
        {
            clients = _clients.ToArray();
            _clients.Clear();
        }
        foreach (var c in clients) c.Tcp.Dispose();
        try { await Task.WhenAll(_accept ?? Task.CompletedTask, _timer ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (Exception) { }
        _listener = null;
        _cts.Dispose();
        _cts = null;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>Closes every connection, as if vMix was restarted.</summary>
    public void DropAllClients()
    {
        Client[] clients;
        lock (_gate)
        {
            clients = _clients.ToArray();
            _clients.Clear();
        }
        foreach (var c in clients) c.Tcp.Dispose();
        Log?.Invoke("vMix connections closed");
        Changed?.Invoke();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { continue; }
            tcp.NoDelay = true;
            var client = new Client(tcp, tcp.Client.RemoteEndPoint?.ToString() ?? "?");
            lock (_gate) _clients.Add(client);
            Log?.Invoke($"vMix client connected: {client.Name}");
            Changed?.Invoke();
            _ = Task.Run(() => ServeAsync(client, ct), ct);
        }
    }

    private async Task ServeAsync(Client c, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var pending = new StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await c.Stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) break;
                pending.Append(Encoding.UTF8.GetString(buffer, 0, n));
                while (true)
                {
                    var text = pending.ToString();
                    var nl = text.IndexOf('\n');
                    if (nl < 0) break;
                    var line = text[..nl].TrimEnd('\r');
                    pending.Remove(0, nl + 1);
                    if (line.Length > 0) await HandleLineAsync(c, line).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) { }
        finally
        {
            bool removed;
            lock (_gate) removed = _clients.Remove(c);
            c.Tcp.Dispose();
            if (removed)
            {
                Log?.Invoke($"vMix client disconnected: {c.Name}");
                Changed?.Invoke();
            }
        }
    }

    private async Task HandleLineAsync(Client c, string line)
    {
        var space = line.IndexOf(' ');
        var cmd = (space < 0 ? line : line[..space]).ToUpperInvariant();
        var rest = space < 0 ? "" : line[(space + 1)..].Trim();
        switch (cmd)
        {
            case "TALLY":
                await SendAsync(c, $"TALLY OK {TallyDigits()}\r\n").ConfigureAwait(false);
                break;
            case "SUBSCRIBE":
            case "UNSUBSCRIBE":
            {
                var on = cmd == "SUBSCRIBE";
                var what = rest.ToUpperInvariant();
                lock (_gate)
                {
                    if (what == "TALLY") c.Tally = on;
                    else if (what == "ACTS") c.Acts = on;
                }
                await SendAsync(c, what is "TALLY" or "ACTS" ? $"{cmd} OK {what}\r\n" : $"{cmd} ER Unknown subscription\r\n").ConfigureAwait(false);
                Changed?.Invoke();
                break;
            }
            case "XML":
            {
                var xml = BuildXml().ToString(SaveOptions.DisableFormatting) + "\r\n";
                var bytes = Encoding.UTF8.GetBytes(xml);
                await SendAsync(c, $"XML {bytes.Length}\r\n{xml}").ConfigureAwait(false);
                break;
            }
            case "XMLTEXT":
            {
                string reply;
                try
                {
                    var doc = new XDocument(BuildXml());
                    var result = doc.XPathEvaluate(rest);
                    var value = result switch
                    {
                        IEnumerable<object> items => items.Select(o => o switch { XAttribute a => a.Value, XElement e => e.Value, _ => o.ToString() }).FirstOrDefault(),
                        _ => Convert.ToString(result, CultureInfo.InvariantCulture),
                    };
                    reply = value is null ? "XMLTEXT ER Not found\r\n" : $"XMLTEXT OK {value}\r\n";
                }
                catch (Exception e) { reply = $"XMLTEXT ER {e.Message}\r\n"; }
                await SendAsync(c, reply).ConfigureAwait(false);
                break;
            }
            case "FUNCTION":
            {
                var sp = rest.IndexOf(' ');
                var fn = sp < 0 ? rest : rest[..sp];
                var query = sp < 0 ? null : rest[(sp + 1)..].Trim();
                var error = Function(fn, query, c.Name);
                await SendAsync(c, error is null ? $"FUNCTION OK {fn}\r\n" : $"FUNCTION ER {error}\r\n").ConfigureAwait(false);
                break;
            }
            case "VERSION":
                await SendAsync(c, $"VERSION OK {Version}\r\n").ConfigureAwait(false);
                break;
            case "QUIT":
                c.Tcp.Close();
                break;
            default:
                await SendAsync(c, $"{cmd} ER Unknown command\r\n").ConfigureAwait(false);
                break;
        }
    }

    private static async Task SendAsync(Client c, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await c.WriteLock.WaitAsync().ConfigureAwait(false);
        try { await c.Stream.WriteAsync(bytes).ConfigureAwait(false); }
        catch (Exception) { }
        finally { c.WriteLock.Release(); }
    }

    private void Push(Func<Client, bool> wants, string text)
    {
        Client[] clients;
        lock (_gate) clients = _clients.Where(wants).ToArray();
        foreach (var c in clients) _ = SendAsync(c, text);
    }

    // ------------------------------------------------------------------ functions

    /// <summary>
    /// Runs a vMix function (from a client or from the tester's panel). Returns null on success, or the error text
    /// vMix would reply with.
    /// </summary>
    public string? Function(string function, string? query, string from = "Panel")
    {
        var call = new VmixFunctionCall(_now(), function, string.IsNullOrWhiteSpace(query) ? null : query, from);
        lock (_gate) _calls.Add(call);
        FunctionCalled?.Invoke(call);
        var input = call.Input;
        if (call.Arg("Input") is { } spec && input is null) input = Resolve(spec);
        var value = call.Arg("Value");
        string? error = null;
        var f = function.ToLowerInvariant();
        switch (f)
        {
            case "cutdirect":
            case "activeinput":
                if (input is null || !Exists(input.Value)) { error = "Input not found"; break; }
                SetActive(input.Value, swapPreview: false);
                break;
            case "cut":
            case "fade":
            case "merge":
            case "wipe":
            case "zoom":
                if (input is { } i && !Exists(i)) { error = "Input not found"; break; }
                SetActive(input ?? _preview, swapPreview: true);
                break;
            case "previewinput":
                if (input is null || !Exists(input.Value)) { error = "Input not found"; break; }
                lock (_gate) _preview = input.Value;
                OnTally();
                break;
            case "stinger1":
            case "stinger2":
            case "stinger3":
            case "stinger4":
                if (input is { } t && !Exists(t)) { error = "Input not found"; break; }
                StartStinger(input ?? _preview);
                break;
            case "replayplay":
            case "replayplaylastevent":
            case "replayplayevent":
            case "replayplayselectedeventtooutput":
            case "replayplayalleventstooutput":
                SetPlaying(true, from);
                break;
            case "replaypause":
            case "replaystopevents":
                SetPlaying(false, from);
                break;
            case "replayplaypause":
                SetPlaying(!Snapshot.ReplayPlaying, from);
                break;
            case "play":
            case "pause":
            case "playpause":
                if ((input ?? ReplayInput) == ReplayInput) SetPlaying(f == "play" || (f == "playpause" && !Snapshot.ReplayPlaying), from);
                break;
            case "replaymarkin":
                lock (_gate) _markIn = PositionAt(_now());
                break;
            case "replaymarkout":
                lock (_gate)
                {
                    var p = PositionAt(_now());
                    _events.Add((_markIn ?? Math.Max(0, p - 8), p));
                    _markIn = null;
                }
                break;
            case "replaymarkcancel":
                lock (_gate) _markIn = null;
                break;
            case "replaymarkinoutlive":
            case "replaymarkinout":
            {
                var secs = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 8;
                lock (_gate)
                {
                    var p = PositionAt(_now());
                    _events.Add((Math.Max(0, p - secs), p));
                    _position = Math.Max(0, p - secs);
                    _positionAt = _now();
                }
                break;
            }
            case "replayjumptonow":
                lock (_gate)
                {
                    _position = _now() / 1000.0;
                    _positionAt = _now();
                }
                break;
            case "replayjumpframes":
            {
                var frames = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fr) ? fr : 0;
                lock (_gate)
                {
                    _position = Math.Max(0, PositionAt(_now()) + frames / 50.0);
                    _positionAt = _now();
                }
                break;
            }
            case "replaysetspeed":
            {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sp) || sp is <= 0 or > 4) { error = "Value must be a speed"; break; }
                lock (_gate)
                {
                    _position = PositionAt(_now());
                    _positionAt = _now();
                    _speed = sp;
                }
                break;
            }
            case "replayselectnextevent":
            case "replayselectpreviousevent":
                break;
            default:
                if (f.StartsWith("replaycamera", StringComparison.Ordinal) || f.StartsWith("replayacamera", StringComparison.Ordinal))
                {
                    if (int.TryParse(f[^1..], out var cam) && cam is >= 1 and <= 8) lock (_gate) _camera = cam;
                    else error = "Camera not found";
                    break;
                }
                Log?.Invoke($"vMix {call} from {from} (accepted, not simulated)");
                break;
        }
        Log?.Invoke(error is null ? $"vMix ← {call} ({from})" : $"vMix ← {call} ({from}) → ER {error}");
        Changed?.Invoke();
        return error;
    }

    private bool Exists(int n)
    {
        lock (_gate) return _inputs.Any(i => i.Number == n);
    }

    private int? Resolve(string spec)
    {
        lock (_gate)
        {
            return _inputs.FirstOrDefault(i => i.Title.Equals(spec, StringComparison.OrdinalIgnoreCase)
                || i.ShortTitle.Equals(spec, StringComparison.OrdinalIgnoreCase))?.Number;
        }
    }

    private void SetActive(int input, bool swapPreview)
    {
        int old;
        lock (_gate)
        {
            old = _active;
            if (old == input) return;
            _active = input;
            if (swapPreview) _preview = old;
            _stingerStart = -1;
            _stingerFrom = _stingerTo = null;
        }
        Push(c => c.Acts, $"ACTS OK Input {old} 0\r\nACTS OK Input {input} 1\r\n");
        OnTally();
    }

    private void StartStinger(int target)
    {
        lock (_gate)
        {
            _stingerFrom = _active;
            _stingerTo = target;
            _stingerStart = _now();
            _stingerSwapped = false;
        }
    }

    private void SetPlaying(bool playing, string from)
    {
        lock (_gate)
        {
            if (_playing == playing) return;
            _position = PositionAt(_now());
            _positionAt = _now();
            _playing = playing;
            if (playing) _playStartedAt = _now();
        }
        Log?.Invoke($"vMix replay {(playing ? "PLAYING" : "paused")} ({from})");
        Push(c => c.Acts, $"ACTS OK InputPlaying {ReplayInput} {(playing ? 1 : 0)}\r\n");
        Changed?.Invoke();
    }

    /// <summary>The vMix operator presses play or pause on the replay (the tester's panel and the system check).</summary>
    public void PressPlay() => Function("ReplayPlay", null, "vMix operator");
    public void PressPause() => Function("ReplayPause", null, "vMix operator");

    private double PositionAt(long now) => _playing ? _position + (now - _positionAt) / 1000.0 * _speed : _position;

    private async Task TimerLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) Tick();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Advances the stinger and the replay end. Called by the server timer (or a test).</summary>
    public void Tick()
    {
        var now = _now();
        int? swapTo = null;
        var stingerDone = false;
        var autoStop = false;
        lock (_gate)
        {
            if (_stingerStart >= 0)
            {
                var t = now - _stingerStart;
                if (!_stingerSwapped && t >= StingerCutPointMs)
                {
                    _stingerSwapped = true;
                    swapTo = _stingerTo;
                }
                if (t >= StingerLengthMs) stingerDone = true;
            }
            if (_playing && ReplayAutoStopSeconds > 0 && now - _playStartedAt >= ReplayAutoStopSeconds * 1000) autoStop = true;
        }
        if (swapTo is { } to)
        {
            int old;
            lock (_gate)
            {
                old = _active;
                _active = to;
                if (old != to) _preview = old;
            }
            if (old != to)
            {
                Push(c => c.Acts, $"ACTS OK Input {old} 0\r\nACTS OK Input {to} 1\r\n");
                OnTally();
            }
            Changed?.Invoke();
        }
        if (stingerDone)
        {
            lock (_gate)
            {
                _stingerStart = -1;
                _stingerFrom = _stingerTo = null;
            }
            Changed?.Invoke();
        }
        if (autoStop) SetPlaying(false, $"end of event after {ReplayAutoStopSeconds:0.#} s");
    }

    private void OnTally()
    {
        Push(c => c.Tally, $"TALLY OK {TallyDigits()}\r\n");
        Changed?.Invoke();
    }

    private string TallyDigits()
    {
        lock (_gate)
        {
            var max = _inputs.Max(i => i.Number);
            var sb = new StringBuilder();
            for (var n = 1; n <= max; n++) sb.Append(n == _active ? '1' : n == _preview ? '2' : '0');
            return sb.ToString();
        }
    }

    private XElement BuildXml()
    {
        lock (_gate)
        {
            var now = _now();
            var inputs = new XElement("inputs");
            foreach (var i in _inputs)
            {
                var running = i.Number == ReplayInput && _playing;
                inputs.Add(new XElement("input",
                    new XAttribute("key", $"00000000-0000-0000-0000-00000000000{i.Number}"),
                    new XAttribute("number", i.Number),
                    new XAttribute("type", i.Type),
                    new XAttribute("title", i.Title),
                    new XAttribute("shortTitle", i.ShortTitle),
                    new XAttribute("state", running ? "Running" : "Paused"),
                    new XAttribute("position", i.Number == ReplayInput ? (long)(PositionAt(now) * 1000) : 0),
                    new XAttribute("duration", 0),
                    new XAttribute("loop", "False"),
                    i.Title));
            }
            return new XElement("vmix",
                new XElement("version", Version),
                new XElement("edition", "4K (Endora Tester mock)"),
                inputs,
                new XElement("overlays"),
                new XElement("preview", _preview),
                new XElement("active", _active),
                new XElement("fadeToBlack", "False"),
                new XElement("transitions",
                    new XElement("transition", new XAttribute("number", 1), new XAttribute("effect", "Fade"), new XAttribute("duration", 500)),
                    new XElement("transition", new XAttribute("number", 2), new XAttribute("effect", "Stinger1"), new XAttribute("duration", StingerLengthMs))),
                new XElement("recording", "False"),
                new XElement("external", "False"),
                new XElement("streaming", "False"),
                new XElement("playList", "False"),
                new XElement("multiCorder", "False"),
                new XElement("fullscreen", "True"),
                new XElement("replay", new XAttribute("live", _playing ? "False" : "True"), new XAttribute("speed", _speed.ToString(CultureInfo.InvariantCulture)),
                    new XAttribute("camera", _camera), new XAttribute("events", _events.Count)));
        }
    }
}
