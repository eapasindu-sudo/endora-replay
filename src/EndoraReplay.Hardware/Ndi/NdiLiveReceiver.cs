namespace EndoraReplay.Hardware.Ndi;

/// <summary>One received NDI video frame. <see cref="Data"/> is only valid during the callback that hands it over.</summary>
public readonly struct NdiLiveFrame(int width, int height, int stride, IntPtr data, double framesPerSecond, bool hasAlpha)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;

    /// <summary>BGRA (or BGRX) pixels, top row first.</summary>
    public IntPtr Data { get; } = data;

    public double FramesPerSecond { get; } = framesPerSecond;
    public bool HasAlpha { get; } = hasAlpha;
}

public enum NdiLiveState
{
    Stopped,
    Connecting,
    Receiving,
    NoVideo,
    Error,
}

/// <summary>
/// Receives one NDI® source on its own thread and hands every video frame, uncompressed, to <see cref="FrameArrived"/>,
/// for live display (no rolling buffer, no JPEG step). Reconnects by itself: the NDI library keeps trying the source
/// while the receiver exists, so a playout PC that restarts comes back without operator action.
/// UNTESTED ON HARDWARE.
/// </summary>
public sealed class NdiLiveReceiver(string receiverName) : IDisposable
{
    private Thread? _thread;
    private volatile bool _stop;

    public string? SourceName { get; private set; }
    public NdiLiveState State { get; private set; } = NdiLiveState.Stopped;
    public string StatusText { get; private set; } = "Not connected";
    public long FramesReceived => Interlocked.Read(ref _frames);
    private long _frames;

    /// <summary>Raised on the receive thread. The handler must copy the pixels before it returns and must not block.</summary>
    public event Action<NdiLiveFrame>? FrameArrived;

    /// <summary>Raised on the receive thread when <see cref="State"/> or <see cref="StatusText"/> changes.</summary>
    public event Action<NdiLiveState, string>? StateChanged;

    /// <summary>Sources visible on the network (waits up to <paramref name="waitMs"/>). Empty when NDI is not installed.</summary>
    public static IReadOnlyList<string> FindSources(int waitMs = 2500) => NdiInterop.FindSources(waitMs);

    public void Start(string sourceName)
    {
        Stop();
        SourceName = sourceName;
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "NDI live", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(TimeSpan.FromSeconds(3));
        _thread = null;
        Set(NdiLiveState.Stopped, "Not connected");
    }

    private void Set(NdiLiveState state, string text)
    {
        if (state == State && text == StatusText) return;
        State = state;
        StatusText = text;
        StateChanged?.Invoke(state, text);
    }

    private void Run()
    {
        var name = SourceName!;
        if (NdiInterop.UnavailableReason is { } why)
        {
            Set(NdiLiveState.Error, why);
            return;
        }
        Set(NdiLiveState.Connecting, $"Connecting to {name}…");
        NdiReceiver rx;
        try { rx = NdiReceiver.Connect(name, receiverName); }
        catch (Exception e)
        {
            Set(NdiLiveState.Error, e.Message);
            return;
        }
        using var _ = rx;
        var misses = 0;
        var lastText = "";
        while (!_stop)
        {
            if (!rx.TryCapture(100, out var f))
            {
                // 100 ms without a frame, 15 times over: the source is gone or stopped sending.
                if (++misses == 15) Set(NdiLiveState.NoVideo, $"No video from {name}. Waiting for it to come back…");
                continue;
            }
            misses = 0;
            try
            {
                if (f.FourCC != NdiInterop.FourCC_BGRX && f.FourCC != NdiInterop.FourCC_BGRA)
                {
                    Set(NdiLiveState.Error, $"Unexpected NDI pixel format 0x{f.FourCC:X8}.");
                    continue;
                }
                var fps = f.FrameRateD == 0 ? 0 : (double)f.FrameRateN / f.FrameRateD;
                var text = $"{f.Width}×{f.Height} @ {fps:0.##} fps";
                if (text != lastText || State != NdiLiveState.Receiving)
                {
                    lastText = text;
                    Set(NdiLiveState.Receiving, text);
                }
                Interlocked.Increment(ref _frames);
                try { FrameArrived?.Invoke(new NdiLiveFrame(f.Width, f.Height, f.Stride, f.Data, fps, f.FourCC == NdiInterop.FourCC_BGRA)); }
                catch (Exception e) { Set(NdiLiveState.Error, "Showing the NDI picture failed: " + e.Message); }
            }
            finally
            {
                rx.Free(ref f);
            }
        }
    }

    public void Dispose() => Stop();
}
