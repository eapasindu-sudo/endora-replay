using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LibAtem.Commands;
using LibAtem.Net;
using LibAtem;

namespace EndoraReplay.Tester.Atem;

/// <summary>A program connected to the mock ATEM (Endora Replay, Endora Score, Companion...).</summary>
public sealed record AtemClientInfo(IPEndPoint EndPoint, DateTime ConnectedAt, int CommandsReceived, string? LastCommand);

/// <summary>
/// The ATEM network protocol (UDP 9910) on the server side, so programs that control a real ATEM connect to the tester
/// instead. It does what the switcher does: answers the handshake, sends the full state dump ending in
/// InitializationComplete, acknowledges and applies commands in order, resends unacknowledged packets, sends
/// keep-alive packets and drops clients that go quiet. Command bodies are encoded with LibAtem, the same library
/// Endora uses, so both ends agree on every field.
/// </summary>
public sealed class AtemMockServer : IAsyncDisposable
{
    public const int DefaultPort = 9910;
    private const int MaxPayload = 1400 - Header;
    private const int Header = 12;
    private const uint PacketIdWrap = 1 << 15;
    private const int ResendAfterMs = 100;
    private const int KeepAliveMs = 300;
    private const int ClientTimeoutMs = 3000;

    [Flags]
    private enum Flags : byte { AckRequest = 1, Handshake = 2, Retransmit = 4, RetransmitRequest = 8, AckReply = 16 }

    private sealed class Session(IPEndPoint ep, ushort clientSession, ushort serverSession)
    {
        public readonly object Gate = new();
        public IPEndPoint EndPoint { get; } = ep;
        public ushort ClientSession { get; } = clientSession;
        public ushort ServerSession { get; } = serverSession;
        public bool Established;
        public uint LastSentId;
        public uint LastReceivedId;
        public readonly List<(uint Id, byte[] Payload, long SentAt)> InFlight = [];
        public long LastReceived;
        public long LastSent;
        public DateTime ConnectedAt = DateTime.Now;
        public int CommandsReceived;
        public string? LastCommand;
    }

    private readonly AtemMockSwitcher _switcher;
    private readonly ConcurrentDictionary<IPEndPoint, Session> _sessions = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _receive, _timer;
    private int _sessionCounter;

    public AtemMockServer(AtemMockSwitcher switcher)
    {
        _switcher = switcher;
        _switcher.Broadcast += OnBroadcast;
    }

    public int Port { get; private set; }
    public bool IsRunning => _udp is not null;

    /// <summary>Connected clients changed (connected, disconnected, or sent a command).</summary>
    public event Action? ClientsChanged;
    public event Action<string>? Log;

    public IReadOnlyList<AtemClientInfo> Clients =>
        _sessions.Values.Where(s => s.Established)
            .Select(s => new AtemClientInfo(s.EndPoint, s.ConnectedAt, s.CommandsReceived, s.LastCommand))
            .OrderBy(c => c.ConnectedAt).ToArray();

    /// <summary>Starts listening. Port 0 picks a free port (tests).</summary>
    public void Start(int port = DefaultPort, IPAddress? bind = null)
    {
        if (_udp is not null) return;
        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
        if (OperatingSystem.IsWindows())
        {
            // Stop Windows reporting "port unreachable" from an old client as an error on the shared socket.
            const int SIO_UDP_CONNRESET = -1744830452;
            udp.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
        }
        udp.Client.Bind(new IPEndPoint(bind ?? IPAddress.Any, port));
        _udp = udp;
        Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        _cts = new CancellationTokenSource();
        _receive = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        _timer = Task.Run(() => TimerLoopAsync(_cts.Token));
        Log?.Invoke($"Mock ATEM listening on UDP {Port}");
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        _udp?.Dispose();
        try { await Task.WhenAll(_receive ?? Task.CompletedTask, _timer ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (Exception) { }
        _udp = null;
        _cts.Dispose();
        _cts = null;
        var had = !_sessions.IsEmpty;
        _sessions.Clear();
        if (had) ClientsChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _switcher.Broadcast -= OnBroadcast;
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>Drops every client, as if the ATEM was switched off (Endora should notice and reconnect).</summary>
    public void DropAllClients()
    {
        foreach (var s in _sessions.Values) Log?.Invoke($"Dropped {s.EndPoint}");
        _sessions.Clear();
        ClientsChanged?.Invoke();
    }

    /// <summary>While true the server ignores everything, as if the network cable was pulled.</summary>
    public bool Unplugged { get; set; }

    // ------------------------------------------------------------------ receive

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (Unplugged) continue;
            try { OnPacket(r.Buffer, r.RemoteEndPoint); }
            catch (Exception e) { Log?.Invoke($"Bad packet from {r.RemoteEndPoint}: {e.Message}"); }
        }
    }

    private void OnPacket(byte[] data, IPEndPoint from)
    {
        if (data.Length < Header) return;
        var flags = (Flags)(data[0] >> 3);
        var sessionId = (ushort)((data[2] << 8) | data[3]);
        var ackedId = (uint)((data[4] << 8) | data[5]);
        var packetId = (uint)((data[10] << 8) | data[11]);

        if (flags.HasFlag(Flags.Handshake))
        {
            // A new connection (or a client starting over): accept it and wait for its ACK before the state dump.
            var serverSession = (ushort)(0x8000 | (Interlocked.Increment(ref _sessionCounter) & 0x7FFF));
            var session = new Session(from, sessionId, serverSession) { LastReceived = Now };
            var had = _sessions.TryRemove(from, out _);
            _sessions[from] = session;
            byte[] reply =
            [
                (byte)((byte)Flags.Handshake << 3), 20, (byte)(sessionId >> 8), (byte)sessionId,
                0, 0, 0, 0, 0, 0, 0, 0,
                0x02, 0, 0, 0, 0, 0, 0, 0,
            ];
            SendRaw(reply, from);
            if (had) ClientsChanged?.Invoke();
            return;
        }

        if (!_sessions.TryGetValue(from, out var s)) return; // unknown client: it will time out and start a handshake
        bool established;
        List<ParsedCommandSpec>? commands = null;
        lock (s.Gate)
        {
            s.LastReceived = Now;
            if (flags.HasFlag(Flags.AckReply))
            {
                if (!s.Established)
                {
                    s.Established = true;
                    s.ConnectedAt = DateTime.Now;
                    SendState(s);
                }
                else s.InFlight.RemoveAll(p => Covered(ackedId, p.Id));
            }
            if (flags.HasFlag(Flags.AckRequest))
            {
                var expected = (s.LastReceivedId + 1) % PacketIdWrap;
                if (packetId == expected)
                {
                    s.LastReceivedId = packetId;
                    var pkt = new ReceivedPacket(data);
                    commands = pkt.Commands;
                }
                // Already seen (a resend) or out of order: acknowledge the last one in order; the client resends the rest.
                SendAck(s, s.LastReceivedId);
            }
            established = s.Established;
        }
        if (commands is null || commands.Count == 0 || !established) return;
        var name = from.ToString();
        foreach (var spec in commands)
        {
            ICommand? cmd = null;
            try { cmd = CommandParser.Parse(AtemMockSwitcher.Protocol, spec); }
            catch (Exception) { }
            lock (s.Gate)
            {
                s.CommandsReceived++;
                s.LastCommand = spec.Name;
            }
            if (cmd is null)
            {
                Log?.Invoke($"{name}: unknown command {spec.Name}");
                continue;
            }
            _switcher.Handle(cmd, name);
        }
        ClientsChanged?.Invoke();
    }

    private static bool Covered(uint ack, uint id)
    {
        // Packet ids wrap at 2^15; an ACK covers ids at or shortly before it.
        var distance = (ack - id + PacketIdWrap) % PacketIdWrap;
        return distance < 1 << 14;
    }

    // ------------------------------------------------------------------ send

    private void SendState(Session s)
    {
        Log?.Invoke($"Client connected: {s.EndPoint}");
        QueueCommands(s, _switcher.InitialState());
        ThreadPool.QueueUserWorkItem(_ => ClientsChanged?.Invoke());
    }

    /// <summary>Extra delay before state changes reach the clients, to simulate a slow network or a busy switcher.</summary>
    public int LatencyMs { get; set; }

    private readonly System.Threading.Channels.Channel<(long Due, IReadOnlyList<ICommand> Commands)> _delayed =
        System.Threading.Channels.Channel.CreateUnbounded<(long, IReadOnlyList<ICommand>)>();
    private Task? _delayLoop;

    private void OnBroadcast(IReadOnlyList<ICommand> commands)
    {
        var delay = LatencyMs;
        if (delay <= 0)
        {
            Send(commands);
            return;
        }
        // One queue keeps the order: a later change never overtakes an earlier one.
        _delayLoop ??= Task.Run(DelayLoopAsync);
        _delayed.Writer.TryWrite((Now + delay, commands));
    }

    private async Task DelayLoopAsync()
    {
        await foreach (var (due, commands) in _delayed.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var wait = due - Now;
            if (wait > 0) await Task.Delay((int)wait).ConfigureAwait(false);
            Send(commands);
        }
    }

    private void Send(IReadOnlyList<ICommand> commands)
    {
        foreach (var s in _sessions.Values)
        {
            lock (s.Gate)
            {
                if (s.Established) QueueCommands(s, commands);
            }
        }
    }

    /// <summary>Packs commands into as few packets as fit (1400 bytes each) and sends them reliably. Call under s.Gate.</summary>
    private void QueueCommands(Session s, IReadOnlyList<ICommand> commands)
    {
        var current = new List<byte>(MaxPayload);
        foreach (var cmd in commands)
        {
            byte[] bytes;
            try { bytes = cmd.ToByteArray(); }
            catch (Exception e)
            {
                Log?.Invoke($"Could not encode {cmd.GetType().Name}: {e.Message}");
                continue;
            }
            if (current.Count > 0 && current.Count + bytes.Length > MaxPayload)
            {
                SendReliable(s, current.ToArray());
                current.Clear();
            }
            current.AddRange(bytes);
        }
        if (current.Count > 0) SendReliable(s, current.ToArray());
    }

    private void SendReliable(Session s, byte[] payload)
    {
        s.LastSentId = (s.LastSentId + 1) % PacketIdWrap;
        if (s.LastSentId == 0) s.LastSentId = 1;
        var id = s.LastSentId;
        s.InFlight.Add((id, payload, Now));
        SendRaw(Build(Flags.AckRequest, s.ServerSession, 0, id, payload), s.EndPoint);
        s.LastSent = Now;
    }

    private void SendAck(Session s, uint ackId) =>
        SendRaw(Build(Flags.AckReply, s.Established ? s.ServerSession : s.ClientSession, ackId, 0, []), s.EndPoint);

    private static byte[] Build(Flags flags, ushort session, uint ackId, uint packetId, byte[] payload)
    {
        var length = Header + payload.Length;
        var b = new byte[length];
        b[0] = (byte)(((byte)flags << 3) | ((length >> 8) & 0x07));
        b[1] = (byte)length;
        b[2] = (byte)(session >> 8);
        b[3] = (byte)session;
        b[4] = (byte)(ackId >> 8);
        b[5] = (byte)ackId;
        b[10] = (byte)(packetId >> 8);
        b[11] = (byte)packetId;
        payload.CopyTo(b, Header);
        return b;
    }

    private void SendRaw(byte[] bytes, IPEndPoint to)
    {
        if (Unplugged) return;
        try { _udp?.Send(bytes, bytes.Length, to); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ timers: transitions, resend, keep-alive, timeout

    private long Now => _clock.ElapsedMilliseconds;

    private async Task TimerLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { _switcher.Tick(); }
                catch (Exception e) { Log?.Invoke($"Switcher error: {e.Message}"); }
                if (Unplugged) continue;
                var now = Now;
                var dropped = false;
                foreach (var s in _sessions.Values)
                {
                    lock (s.Gate)
                    {
                        if (now - s.LastReceived > ClientTimeoutMs)
                        {
                            _sessions.TryRemove(s.EndPoint, out _);
                            if (s.Established) Log?.Invoke($"Client gone (no reply for {ClientTimeoutMs / 1000} s): {s.EndPoint}");
                            dropped = true;
                            continue;
                        }
                        if (!s.Established) continue;
                        for (var i = 0; i < s.InFlight.Count; i++)
                        {
                            var p = s.InFlight[i];
                            if (now - p.SentAt < ResendAfterMs) continue;
                            SendRaw(Build(Flags.AckRequest | Flags.Retransmit, s.ServerSession, 0, p.Id, p.Payload), s.EndPoint);
                            s.InFlight[i] = (p.Id, p.Payload, now);
                        }
                        if (now - s.LastSent >= KeepAliveMs) SendReliable(s, []);
                    }
                }
                if (dropped) ClientsChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }
}
