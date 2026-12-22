using System.Net.Sockets;
using System.Text;

namespace EndoraReplay.Core.Vmix;

/// <summary>Connection to vMix. Separated from the flow so it can be faked in tests.</summary>
public interface IVmixClient : IAsyncDisposable
{
    bool Connected { get; }
    VmixState State { get; }

    /// <summary>Raised on a background thread when the connection opens or drops.</summary>
    event Action<bool>? ConnectionChanged;

    /// <summary>Raised on a background thread with each new XML state (and after activator updates).</summary>
    event Action<VmixState>? StateChanged;

    event Action<VmixActivator>? Activator;

    /// <summary>vMix answered a FUNCTION with an error.</summary>
    event Action<string>? FunctionError;

    /// <summary>Connects and keeps reconnecting until stopped.</summary>
    void Start(string host, int port, int pollMs);

    Task StopAsync();

    /// <summary>Sends a vMix shortcut function. Throws when not connected.</summary>
    Task SendFunctionAsync(string function, IReadOnlyDictionary<string, string>? args = null);
}

/// <summary>
/// vMix TCP API client (port 8099). Subscribes to activator events (ACTS) for fast replay start/stop, and polls the
/// XML state as a back-up and for the list of inputs.
/// </summary>
public sealed class VmixClient : IVmixClient
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private NetworkStream? _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private VmixState _state = VmixState.Empty;
    private bool _connected;
    private int _pollMs = 500;

    /// <summary>Input number → (running, time) of the last InputPlaying event. An XML reply that was already on its way
    /// may be older than the event, so the event wins for a short while.</summary>
    private readonly Dictionary<int, (bool Running, long At)> _recentPlaying = [];

    public bool Connected { get { lock (_gate) return _connected; } }
    public VmixState State { get { lock (_gate) return _state; } }

    public event Action<bool>? ConnectionChanged;
    public event Action<VmixState>? StateChanged;
    public event Action<VmixActivator>? Activator;
    public event Action<string>? FunctionError;

    /// <summary>Seconds between reconnect attempts.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

    public void Start(string host, int port, int pollMs)
    {
        if (_loop is not null) throw new InvalidOperationException("Already started.");
        _cts = new CancellationTokenSource();
        _pollMs = Math.Max(100, pollMs);
        var ct = _cts.Token;
        _loop = Task.Run(() => RunAsync(host, port, Math.Max(100, pollMs), ct));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { if (_loop is not null) await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    public async Task SendFunctionAsync(string function, IReadOnlyDictionary<string, string>? args = null)
    {
        var s = _stream;
        if (s is null || !Connected) throw new InvalidOperationException($"vMix {function} not sent: vMix not connected.");
        await WriteAsync(s, VmixProtocol.Function(function, args), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RunAsync(string host, int port, int pollMs, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true };
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                    await tcp.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
                }
                var stream = tcp.GetStream();
                _stream = stream;
                await WriteAsync(stream, "SUBSCRIBE ACTS\r\nXML\r\n", ct).ConfigureAwait(false);
                SetConnected(true);
                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var poll = PollAsync(stream, pollMs, sessionCts.Token);
                try { await ReadLoopAsync(stream, ct).ConfigureAwait(false); }
                finally
                {
                    await sessionCts.CancelAsync().ConfigureAwait(false);
                    try { await poll.ConfigureAwait(false); } catch (Exception) { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) { }
            finally
            {
                _stream = null;
                SetConnected(false);
            }
            try { await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollAsync(NetworkStream stream, int pollMs, CancellationToken ct)
    {
        using var t = new PeriodicTimer(TimeSpan.FromMilliseconds(pollMs));
        while (await t.WaitForNextTickAsync(ct).ConfigureAwait(false))
            await WriteAsync(stream, "XML\r\n", ct).ConfigureAwait(false);
    }

    private async Task WriteAsync(NetworkStream s, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await s.WriteAsync(bytes, ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var reader = new LineReader(stream);
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) return; // closed by vMix
            if (line.StartsWith("XML ", StringComparison.Ordinal))
            {
                var tail = line[4..].Trim();
                if (int.TryParse(tail, out var len) && len > 0)
                {
                    var xml = Encoding.UTF8.GetString(await reader.ReadExactAsync(len, ct).ConfigureAwait(false));
                    try { SetState(VmixProtocol.ParseXml(xml)); } catch (Exception) { }
                }
            }
            else if (line.StartsWith("ACTS ", StringComparison.Ordinal))
            {
                if (VmixProtocol.ParseActs(line) is { } a) OnActivator(a);
            }
            else if (line.StartsWith("FUNCTION ER", StringComparison.Ordinal))
            {
                FunctionError?.Invoke(line.Length > 12 ? line[12..] : line);
            }
        }
    }

    private void OnActivator(VmixActivator a)
    {
        Activator?.Invoke(a);
        if (a is { Name: "InputPlaying", Input: { } n, Value: { } v })
        {
            VmixState s;
            lock (_gate)
            {
                _recentPlaying[n] = (v >= 0.5, Environment.TickCount64);
                s = _state = _state.WithRunning(n, v >= 0.5);
            }
            StateChanged?.Invoke(s);
        }
        else if (a is { Name: "Input", Input: { } active, Value: >= 0.5 })
        {
            VmixState s;
            lock (_gate) s = _state = _state with { Active = active };
            StateChanged?.Invoke(s);
        }
    }

    private void SetState(VmixState s)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            foreach (var (n, e) in _recentPlaying.ToList())
            {
                if (now - e.At > 2L * _pollMs + 200) _recentPlaying.Remove(n);
                else if (s.Inputs.FirstOrDefault(i => i.Number == n) is { } inp && inp.IsRunning != e.Running) s = s.WithRunning(n, e.Running);
            }
            _state = s;
        }
        StateChanged?.Invoke(s);
    }

    private void SetConnected(bool c)
    {
        lock (_gate)
        {
            if (_connected == c) return;
            _connected = c;
        }
        ConnectionChanged?.Invoke(c);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <summary>Reads CRLF lines and raw byte blocks from the same stream.</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buf = new byte[64 * 1024];
        private int _start, _end;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            while (true)
            {
                for (var i = _start; i < _end; i++)
                {
                    if (_buf[i] != (byte)'\n') continue;
                    var len = i - _start;
                    if (len > 0 && _buf[i - 1] == (byte)'\r') len--;
                    var line = Encoding.UTF8.GetString(_buf, _start, len);
                    _start = i + 1;
                    return line;
                }
                if (!await FillAsync(ct).ConfigureAwait(false)) return null;
            }
        }

        public async Task<byte[]> ReadExactAsync(int count, CancellationToken ct)
        {
            var result = new byte[count];
            var got = 0;
            while (got < count)
            {
                if (_start == _end && !await FillAsync(ct).ConfigureAwait(false)) throw new EndOfStreamException();
                var n = Math.Min(count - got, _end - _start);
                Buffer.BlockCopy(_buf, _start, result, got, n);
                _start += n;
                got += n;
            }
            return result;
        }

        private async Task<bool> FillAsync(CancellationToken ct)
        {
            if (_start > 0)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buf.Length) throw new InvalidDataException("vMix line too long.");
            var n = await stream.ReadAsync(_buf.AsMemory(_end), ct).ConfigureAwait(false);
            if (n == 0) return false;
            _end += n;
            return true;
        }
    }
}
