using System.Globalization;
using System.Text;
using EndoraReplay.Tester.Atem;
using EndoraReplay.Tester.Vmix;

namespace EndoraReplay.Tester.Rig;

public enum CheckResult { Pending, Running, Pass, Warn, Fail, Skipped }

public sealed class CheckStep(string title)
{
    public string Title { get; } = title;
    public CheckResult Result { get; internal set; } = CheckResult.Pending;
    public string Detail { get; internal set; } = "";
    public override string ToString() => $"[{Result.ToString().ToUpperInvariant()}] {Title}{(Detail.Length > 0 ? " - " + Detail : "")}";
}

/// <summary>
/// The full system check. With Endora Replay connected to the mock ATEM and the mock vMix, it plays a replay the way
/// the vMix operator would and watches everything Endora does: the stinger, the ATEM cut and its timing against the
/// stinger's transition point, the keyed stinger on DSK 1, hiding and restoring the scoreboard, black frames on Program,
/// the return to the camera, the phone-remote API, and reconnecting after the ATEM and vMix drop out.
/// </summary>
public sealed class SystemCheck
{
    private readonly TestRig _rig;
    private readonly List<(long Ms, string Text)> _timeline = [];
    private readonly List<(long Ms, AtemMockSnapshot State)> _atemHistory = [];
    private readonly List<(long Ms, int Active)> _vmixHistory = [];
    private readonly List<(long Ms, double Luma)> _frames = [];
    private readonly object _gate = new();
    private long _startMs;

    public SystemCheck(TestRig rig)
    {
        _rig = rig;
        Steps =
        [
            Connect = new("Endora Replay is connected to the mock ATEM"),
            VmixConnect = new("Endora Replay is connected to the mock vMix (replay PC)"),
            Ready = new("Ready: camera on Program, vMix on black, scoreboard on air"),
            CutIn = new("Replay plays in vMix: Endora cuts the ATEM to the replay input"),
            StingerIn = new("Stinger into the replay, and the ATEM cut at its transition point"),
            KeyIn = new("Keyed stinger: DSK 1 keys vMix over live, then goes off after the cut"),
            ScoreHide = new("Scoreboard hidden during the replay"),
            BlackIn = new("No black frames on Program going to the replay"),
            Hold = new("Replay stays on air while it plays"),
            CutOut = new("Replay stops in vMix: Endora goes back to the camera"),
            StingerOut = new("Stinger back to live, vMix back to black"),
            ScoreShow = new("Scoreboard back on air after the replay"),
            BlackOut = new("No black frames on Program going back to live"),
            Api = new("Phone remote / Companion API: REPLAY and LIVE"),
            AtemReconnect = new("Endora reconnects after the ATEM drops out"),
            VmixReconnect = new("Endora reconnects after vMix drops out"),
        ];
    }

    public IReadOnlyList<CheckStep> Steps { get; }
    private CheckStep Connect { get; }
    private CheckStep VmixConnect { get; }
    private CheckStep Ready { get; }
    private CheckStep CutIn { get; }
    private CheckStep StingerIn { get; }
    private CheckStep KeyIn { get; }
    private CheckStep ScoreHide { get; }
    private CheckStep BlackIn { get; }
    private CheckStep Hold { get; }
    private CheckStep CutOut { get; }
    private CheckStep StingerOut { get; }
    private CheckStep ScoreShow { get; }
    private CheckStep BlackOut { get; }
    private CheckStep Api { get; }
    private CheckStep AtemReconnect { get; }
    private CheckStep VmixReconnect { get; }

    /// <summary>How long to wait for Endora to connect.</summary>
    public int ConnectTimeoutMs { get; set; } = 15000;

    /// <summary>Include the drop-out and reconnect steps (they take up to 30 s).</summary>
    public bool IncludeReconnect { get; set; } = true;

    /// <summary>How long the replay plays before the check stops it.</summary>
    public int OnAirMs { get; set; } = 3000;

    public bool IsRunning { get; private set; }
    public event Action? Changed;

    public bool Passed => Steps.All(s => s.Result is CheckResult.Pass or CheckResult.Warn or CheckResult.Skipped);

    public IReadOnlyList<(long Ms, string Text)> Timeline { get { lock (_gate) return _timeline.ToArray(); } }

    private TesterSettings S => _rig.Settings;

    // ------------------------------------------------------------------ run

    public async Task<bool> RunAsync(HttpClient? http = null, CancellationToken ct = default)
    {
        if (IsRunning) return false;
        IsRunning = true;
        foreach (var s in Steps)
        {
            s.Result = CheckResult.Pending;
            s.Detail = "";
        }
        lock (_gate)
        {
            _timeline.Clear();
            _atemHistory.Clear();
            _vmixHistory.Clear();
            _frames.Clear();
        }
        _startMs = _rig.NowMs;
        _rig.AddLog("Check", "Full system check started");
        using var recorderCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var recorder = Task.Run(() => RecordAsync(recorderCts.Token), recorderCts.Token);
        _rig.Vmix.FunctionCalled += OnFunction;
        _rig.ProgramFrame += OnFrame;
        try
        {
            await RunStepsAsync(http, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var s in Steps.Where(s => s.Result is CheckResult.Pending or CheckResult.Running))
            {
                s.Result = CheckResult.Skipped;
                s.Detail = "Check stopped.";
            }
        }
        catch (Exception e)
        {
            var current = Steps.FirstOrDefault(s => s.Result == CheckResult.Running);
            if (current is not null) Set(current, CheckResult.Fail, $"Tester error: {e.Message}");
        }
        finally
        {
            _rig.Vmix.FunctionCalled -= OnFunction;
            _rig.ProgramFrame -= OnFrame;
            await recorderCts.CancelAsync().ConfigureAwait(false);
            try { await recorder.ConfigureAwait(false); } catch (OperationCanceledException) { }
            foreach (var s in Steps.Where(s => s.Result is CheckResult.Pending or CheckResult.Running))
            {
                s.Result = CheckResult.Skipped;
                if (s.Detail.Length == 0) s.Detail = "Not run because an earlier step failed.";
            }
            IsRunning = false;
            _rig.AddLog("Check", Passed ? "Full system check PASSED" : "Full system check FAILED");
            Changed?.Invoke();
        }
        return Passed;
    }

    private async Task RunStepsAsync(HttpClient? http, CancellationToken ct)
    {
        var replayIn = S.ReplayAtemInput;

        // 1-2. Connections.
        Begin(Connect);
        if (!await WaitFor(() => _rig.AtemServer.Clients.Count > 0, ConnectTimeoutMs, ct))
        {
            Set(Connect, CheckResult.Fail,
                "Nothing connected within " + ConnectTimeoutMs / 1000 + " s. In Endora: Settings → ATEM, address = this PC's IP address (127.0.0.1 when Endora runs on this PC), " +
                "backend = network protocol (LibAtem). Windows Firewall must allow the tester on UDP 9910.");
            return;
        }
        Set(Connect, CheckResult.Pass, string.Join(", ", _rig.AtemServer.Clients.Select(c => c.EndPoint.ToString())));

        Begin(VmixConnect);
        if (!await WaitFor(() => _rig.Vmix.Clients.Any(c => c.Tally && c.Acts), ConnectTimeoutMs, ct))
        {
            Set(VmixConnect, CheckResult.Fail,
                "Endora did not connect to vMix. In Endora's vMix settings set the address to this PC (port 8099). " +
                "If the real vMix is open on this PC, close it: both use port 8099.");
            return;
        }
        Set(VmixConnect, CheckResult.Pass, string.Join(", ", _rig.Vmix.Clients.Select(c => c.Name)));

        // 3. Ready state.
        Begin(Ready);
        var camera = FirstCameraInput();
        var sw = _rig.Switcher;
        if (_rig.Vmix.Snapshot.ReplayPlaying) _rig.Vmix.Function("ReplayPause", null, "Check");
        if (_rig.Vmix.Snapshot.Active != VmixMock.BlackInput) _rig.Vmix.Function("CutDirect", $"Input={VmixMock.BlackInput}", "Check");
        if (sw.Snapshot.IsDskOnAir(1)) sw.SetDskOnAir(1, false, "Check");
        if (sw.Snapshot.Program != camera) sw.SetProgram(camera, "Check");
        if (sw.Snapshot.Preview == replayIn || sw.Snapshot.Preview == camera) sw.SetPreview(camera == 1 ? 2 : 1, "Check");
        if (!_rig.ScoreboardOnAir(sw.Snapshot)) _rig.ScoreboardKey(true);
        await Task.Delay(2500, ct).ConfigureAwait(false); // let Endora see the stopped replay and settle
        var ready = sw.Snapshot;
        if (ready.Program != camera)
        {
            Set(Ready, CheckResult.Fail, $"Program moved to input {ready.Program} by itself. Is Endora on air (press LIVE in Endora) or in OVERRIDE?");
            return;
        }
        Set(Ready, CheckResult.Pass, $"Program = input {camera} ({ready.Name(camera)}), replay on input {replayIn}, scoreboard {(_rig.ScoreboardOnAir(ready) ? "on air" : "off")}");

        // 4-8. Replay in.
        var scoreWasOn = _rig.ScoreboardOnAir(sw.Snapshot);
        Begin(CutIn);
        var t0 = _rig.NowMs;
        _rig.Vmix.PressPlay();
        Mark(t0, "vMix operator presses PLAY on the replay");
        var reacted = await WaitFor(() => sw.Snapshot.Program != camera, 8000, ct);
        await Task.Delay(40, ct).ConfigureAwait(false); // let the recorder catch up
        var cutAt = FirstAtem(t0, s => s.Program != camera)?.Ms;
        var programNow = sw.Snapshot.Program;
        if (!reacted || cutAt is null)
        {
            Set(CutIn, CheckResult.Fail,
                "Endora did not change the ATEM within 8 s of the replay playing. In Endora: vMix replay mode, automation on, " +
                "\"Start when the vMix replay starts playing\" on, and not in OVERRIDE.");
            DescribeVmixCalls(t0, StingerIn);
            return;
        }
        if (programNow != replayIn)
        {
            Set(CutIn, CheckResult.Fail,
                $"Endora cut the ATEM to input {programNow}, but the replay PC (vMix) is on input {replayIn}. Set Endora's \"ATEM input from vMix\" to {replayIn}, or move the tester's vMix input.");
            return;
        }
        Set(CutIn, CheckResult.Pass, $"Program = input {replayIn} {cutAt.Value - t0} ms after PLAY");

        // Let the rest of the stinger and the key finish.
        await Task.Delay(S.StingerLengthMs + 800, ct).ConfigureAwait(false);
        var calls = CallsSince(t0);
        var stinger = calls.FirstOrDefault(c => IsTransition(c.Function));
        CheckStingerIn(stinger, calls, cutAt.Value);
        CheckKey(KeyIn, t0, cutAt.Value, stinger, goingIn: true);
        var scoreOffAt = FirstAtem(t0, s => !_rig.ScoreboardOnAir(s))?.Ms;
        if (!scoreWasOn) Set(ScoreHide, CheckResult.Skipped, "The scoreboard key was not on air.");
        else if (scoreOffAt is null)
            Set(ScoreHide, CheckResult.Warn,
                $"The scoreboard stayed on air over the replay. Turn on \"Hide during replay\" in Endora's scoreboard settings, with the same key ({KeyerName}) and input ({S.ScoreboardAtemInput}) as the tester.");
        else Set(ScoreHide, CheckResult.Pass, $"{KeyerName} off air {scoreOffAt.Value - t0} ms after PLAY ({scoreOffAt.Value - cutAt.Value:+0;-0} ms from the cut)");
        CheckBlack(BlackIn, t0, _rig.NowMs);

        // 9. Hold.
        Begin(Hold);
        var holdFrom = _rig.NowMs;
        await Task.Delay(OnAirMs, ct).ConfigureAwait(false);
        var leftEarly = FirstAtem(holdFrom, s => s.Program != replayIn);
        if (leftEarly is not null)
            Set(Hold, CheckResult.Fail, $"Program left the replay after {leftEarly.Value.Ms - holdFrom} ms while it was still playing.");
        else Set(Hold, CheckResult.Pass, $"On air for {OnAirMs / 1000.0:0.#} s");

        // 10-13. Back to live.
        Begin(CutOut);
        var t1 = _rig.NowMs;
        _rig.Vmix.PressPause();
        Mark(t1, "vMix operator pauses the replay");
        var back = await WaitFor(() => sw.Snapshot.Program != replayIn, 10000, ct);
        await Task.Delay(40, ct).ConfigureAwait(false);
        var backAt = FirstAtem(t1, s => s.Program != replayIn)?.Ms;
        if (!back || backAt is null)
        {
            Set(CutOut, CheckResult.Fail, "Endora did not go back to live within 10 s of the replay stopping. Check \"Back to live when the vMix replay stops\" in Endora.");
            return;
        }
        await Task.Delay(S.StingerLengthMs + 800, ct).ConfigureAwait(false);
        var endState = sw.Snapshot;
        if (endState.Program == camera) Set(CutOut, CheckResult.Pass, $"Program = input {camera} {backAt.Value - t1} ms after the replay stopped");
        else Set(CutOut, CheckResult.Warn, $"Program went to input {endState.Program}, not back to input {camera} that was on air before the replay.");

        var outCalls = CallsSince(t1);
        var stingerOut = outCalls.FirstOrDefault(c => IsTransition(c.Function));
        var vmixBlack = _rig.Vmix.Snapshot.Active == VmixMock.BlackInput;
        if (stingerOut is not null)
            Set(StingerOut, vmixBlack ? CheckResult.Pass : CheckResult.Warn,
                $"{stingerOut} {stingerOut.AtMs - t1} ms after the stop; ATEM cut {backAt.Value - stingerOut.AtMs} ms after it" + (vmixBlack ? "; vMix on black" : $"; vMix left on input {_rig.Vmix.Snapshot.Active}, not black"));
        else if (outCalls.Any(c => c.Function.Equals("CutDirect", StringComparison.OrdinalIgnoreCase)))
            Set(StingerOut, CheckResult.Pass, "No vMix stinger back (ATEM-only or cut mode); vMix cut to black");
        else Set(StingerOut, vmixBlack ? CheckResult.Pass : CheckResult.Warn, vmixBlack ? "No vMix stinger back; vMix on black" : "No vMix stinger and vMix not put back to black.");
        CheckKey(null, t1, backAt.Value, stingerOut, goingIn: false);
        if (!scoreWasOn) Set(ScoreShow, CheckResult.Skipped, "The scoreboard key was not on air.");
        else if (_rig.ScoreboardOnAir(endState))
        {
            var onAt = FirstAtem(t1, s => _rig.ScoreboardOnAir(s))?.Ms ?? t1;
            Set(ScoreShow, CheckResult.Pass, $"{KeyerName} on air {onAt - t1} ms after the stop");
        }
        else Set(ScoreShow, CheckResult.Fail, $"The scoreboard ({KeyerName}) is still off air after the replay.");
        CheckBlack(BlackOut, t1, _rig.NowMs);

        // 14. API.
        await CheckApiAsync(http, camera, replayIn, ct).ConfigureAwait(false);

        // 15-16. Reconnects.
        if (!IncludeReconnect)
        {
            Set(AtemReconnect, CheckResult.Skipped, "Not selected.");
            Set(VmixReconnect, CheckResult.Skipped, "Not selected.");
            return;
        }
        Begin(AtemReconnect);
        var t2 = _rig.NowMs;
        _rig.AtemServer.DropAllClients();
        Mark(t2, "Mock ATEM drops every connection");
        if (await WaitFor(() => _rig.AtemServer.Clients.Count > 0, 20000, ct))
            Set(AtemReconnect, CheckResult.Pass, $"Reconnected after {_rig.NowMs - t2} ms");
        else Set(AtemReconnect, CheckResult.Fail, "Endora did not reconnect to the ATEM within 20 s.");

        Begin(VmixReconnect);
        var t3 = _rig.NowMs;
        _rig.Vmix.DropAllClients();
        Mark(t3, "Mock vMix closes every connection");
        await Task.Delay(200, ct).ConfigureAwait(false);
        if (await WaitFor(() => _rig.Vmix.Clients.Any(c => c.Tally && c.Acts), 20000, ct))
            Set(VmixReconnect, CheckResult.Pass, $"Reconnected after {_rig.NowMs - t3} ms");
        else Set(VmixReconnect, CheckResult.Fail, "Endora did not reconnect to vMix within 20 s.");
    }

    private string KeyerName => S.ScoreboardKeyer == ScoreboardKeyerChoice.UpstreamKey1 ? "Upstream key 1" : "DSK 2";

    private int FirstCameraInput()
    {
        for (var i = 0; i < S.Inputs.Count; i++)
            if (S.Inputs[i].Kind == InputSourceKind.Camera && i + 1 != S.ReplayAtemInput && i + 1 != S.ScoreboardAtemInput) return i + 1;
        return S.ReplayAtemInput == 1 ? 2 : 1;
    }

    private static bool IsTransition(string fn) =>
        fn.StartsWith("Stinger", StringComparison.OrdinalIgnoreCase) || fn is "Fade" or "Merge" or "Wipe" or "Zoom" or "Cut";

    private void CheckStingerIn(VmixFunctionCall? stinger, IReadOnlyList<VmixFunctionCall> calls, long cutAt)
    {
        if (stinger is null)
        {
            var direct = calls.FirstOrDefault(c => c.Function.Equals("CutDirect", StringComparison.OrdinalIgnoreCase) && c.Input == VmixMock.ReplayInput);
            Set(StingerIn, CheckResult.Pass, direct is not null ? "No vMix stinger: vMix cut to the replay and the ATEM did its own transition (ATEM-only mode)." : "No vMix stinger was used.");
            return;
        }
        if (stinger.Input is { } target && target != VmixMock.ReplayInput)
        {
            Set(StingerIn, CheckResult.Fail, $"Endora ran {stinger} but the replay is vMix input {VmixMock.ReplayInput}. Check Endora's \"Replay input\" setting.");
            return;
        }
        var delay = cutAt - stinger.AtMs;
        var off = delay - S.StingerCutPointMs;
        var text = $"{stinger.Function} into the replay; ATEM cut {delay} ms after it (stinger transition point {S.StingerCutPointMs} ms, {off:+0;-0} ms)";
        if (Math.Abs(off) <= S.CutToleranceMs) Set(StingerIn, CheckResult.Pass, text);
        else if (Math.Abs(off) <= S.CutToleranceMs * 2)
            Set(StingerIn, CheckResult.Warn, text + $". Set Endora's \"ATEM cut after\" to {S.StingerCutPointMs} ms to match the stinger.");
        else Set(StingerIn, CheckResult.Fail, text + $". Viewers would see the cut. Set Endora's \"ATEM cut after\" to {S.StingerCutPointMs} ms, the stinger's transition point.");
    }

    /// <summary>Checks the keyed stinger on DSK 1 around a cut. <paramref name="step"/> null = add to <see cref="StingerOut"/>.</summary>
    private void CheckKey(CheckStep? step, long from, long cutAt, VmixFunctionCall? stinger, bool goingIn)
    {
        var replayIn = S.ReplayAtemInput;
        var on = FirstAtem(from, s => s.IsDskOnAir(1));
        if (on is null)
        {
            if (step is not null) Set(step, CheckResult.Skipped, "DSK 1 was not used (Endora is not in Keyed stinger mode).");
            return;
        }
        var problems = new List<string>();
        var dsk = on.Value.State.Dsks[0];
        if (dsk.Fill != replayIn) problems.Add($"DSK 1 keyed input {dsk.Fill}, not the vMix input {replayIn}");
        if (on.Value.Ms > cutAt) problems.Add("DSK 1 came on after the cut");
        if (goingIn && stinger is not null && on.Value.Ms > stinger.AtMs) problems.Add($"DSK 1 came on {on.Value.Ms - stinger.AtMs} ms after the stinger started, so its start was not seen");
        var vmixAtKeyOn = VmixActiveAt(on.Value.Ms);
        if (goingIn && vmixAtKeyOn != VmixMock.BlackInput) problems.Add($"vMix showed input {vmixAtKeyOn}, not black, when the key went on: its picture flashed over live");
        var off = FirstAtem(on.Value.Ms, s => !s.IsDskOnAir(1));
        if (off is null) problems.Add("DSK 1 is still on air");
        else if (off.Value.Ms < cutAt) problems.Add("DSK 1 went off before the cut");
        var text = $"DSK 1 on {on.Value.Ms - from} ms, off {(off is null ? "never" : (off.Value.Ms - from).ToString(CultureInfo.InvariantCulture) + " ms")} after the {(goingIn ? "PLAY" : "stop")}; cut at {cutAt - from} ms";
        if (step is not null)
            Set(step, problems.Count == 0 ? CheckResult.Pass : CheckResult.Fail, problems.Count == 0 ? text : string.Join("; ", problems) + ". " + text);
        else if (problems.Count > 0)
        {
            StingerOut.Result = CheckResult.Fail;
            StingerOut.Detail += ". Key: " + string.Join("; ", problems);
            Changed?.Invoke();
        }
    }

    private void CheckBlack(CheckStep step, long from, long to)
    {
        List<(long Ms, double Luma)> frames;
        lock (_gate) frames = _frames.Where(f => f.Ms >= from && f.Ms <= to).ToList();
        if (frames.Count < 5)
        {
            Set(step, CheckResult.Skipped, "Pictures are not being drawn (no render loop).");
            return;
        }
        long longest = 0, runStart = -1, worstAt = 0;
        foreach (var (ms, luma) in frames)
        {
            if (luma < 6)
            {
                if (runStart < 0) runStart = ms;
                if (ms - runStart >= longest) { longest = ms - runStart; worstAt = runStart; }
            }
            else runStart = -1;
        }
        var frameMs = 1000 / Math.Max(1, S.FramesPerSecond);
        var blackFrames = frames.Count(f => f.Luma < 6);
        if (blackFrames == 0) Set(step, CheckResult.Pass, $"{frames.Count} frames checked, darkest {frames.Min(f => f.Luma) / 2.55:0} % luma");
        else Set(step, CheckResult.Fail, $"Program was black for about {longest + frameMs} ms, {worstAt - from} ms after the start ({blackFrames} black frames).");
    }

    private async Task CheckApiAsync(HttpClient? http, int camera, int replayIn, CancellationToken ct)
    {
        Begin(Api);
        if (string.IsNullOrWhiteSpace(S.EndoraAccessCode) || string.IsNullOrWhiteSpace(S.EndoraApiUrl) || http is null)
        {
            Set(Api, CheckResult.Skipped, "Enter Endora's address and phone-remote access code in the tester to include this step.");
            return;
        }
        var baseUrl = S.EndoraApiUrl.TrimEnd('/');
        var code = Uri.EscapeDataString(S.EndoraAccessCode.Trim());
        try
        {
            var t = _rig.NowMs;
            var reply = await http.GetAsync($"{baseUrl}/api/cmd/Replay?code={code}", ct).ConfigureAwait(false);
            var body = await reply.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode)
            {
                Set(Api, CheckResult.Fail, $"REPLAY refused: HTTP {(int)reply.StatusCode} {body}");
                return;
            }
            if (!await WaitFor(() => _rig.Switcher.Snapshot.Program == replayIn, 8000, ct))
            {
                Set(Api, CheckResult.Fail, $"REPLAY was accepted ({body}) but the ATEM did not go to input {replayIn}.");
                return;
            }
            var inMs = _rig.NowMs - t;
            await Task.Delay(S.StingerLengthMs + 1000, ct).ConfigureAwait(false);
            t = _rig.NowMs;
            reply = await http.GetAsync($"{baseUrl}/api/cmd/Live?code={code}", ct).ConfigureAwait(false);
            body = await reply.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode)
            {
                Set(Api, CheckResult.Fail, $"LIVE refused: HTTP {(int)reply.StatusCode} {body}");
                return;
            }
            if (!await WaitFor(() => _rig.Switcher.Snapshot.Program == camera, 8000, ct))
            {
                Set(Api, CheckResult.Fail, $"LIVE was accepted but the ATEM did not go back to input {camera}.");
                return;
            }
            Set(Api, CheckResult.Pass, $"REPLAY on air in {inMs} ms, LIVE back in {_rig.NowMs - t} ms");
            await Task.Delay(S.StingerLengthMs + 800, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Set(Api, CheckResult.Fail, $"Could not reach Endora at {baseUrl}: {e.Message}. Is the phone remote on?");
        }
    }

    private void DescribeVmixCalls(long since, CheckStep step)
    {
        var calls = CallsSince(since);
        Set(step, CheckResult.Skipped, calls.Count == 0 ? "Endora sent nothing to vMix." : "vMix received: " + string.Join(", ", calls.Select(c => c.ToString())));
    }

    // ------------------------------------------------------------------ recording

    private async Task RecordAsync(CancellationToken ct)
    {
        AtemMockSnapshot? last = null;
        var lastActive = -1;
        var lastPlaying = false;
        while (!ct.IsCancellationRequested)
        {
            var now = _rig.NowMs;
            var s = _rig.Switcher.Snapshot;
            var v = _rig.Vmix.Snapshot;
            lock (_gate)
            {
                if (last is null || Differs(last, s))
                {
                    _atemHistory.Add((now, s));
                    if (last is not null) Describe(now, last, s);
                    last = s;
                }
                if (v.Active != lastActive)
                {
                    _vmixHistory.Add((now, v.Active));
                    if (lastActive >= 0) _timeline.Add((now, $"vMix Program → {v.Input(v.Active)?.Title ?? v.Active.ToString(CultureInfo.InvariantCulture)}"));
                    lastActive = v.Active;
                }
                if (v.ReplayPlaying != lastPlaying)
                {
                    _timeline.Add((now, v.ReplayPlaying ? "vMix replay playing" : "vMix replay paused"));
                    lastPlaying = v.ReplayPlaying;
                }
            }
            try { await Task.Delay(2, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static bool Differs(AtemMockSnapshot a, AtemMockSnapshot b) =>
        a.Program != b.Program || a.Preview != b.Preview || a.InTransition != b.InTransition
        || !a.Dsks.Select(d => (d.Fill, d.OnAir)).SequenceEqual(b.Dsks.Select(d => (d.Fill, d.OnAir)))
        || !a.Usks.Select(u => (u.Fill, u.OnAir)).SequenceEqual(b.Usks.Select(u => (u.Fill, u.OnAir)));

    private void Describe(long now, AtemMockSnapshot a, AtemMockSnapshot b)
    {
        if (a.Program != b.Program) _timeline.Add((now, $"ATEM Program → {b.Program} ({b.Name(b.Program)})"));
        if (a.Preview != b.Preview) _timeline.Add((now, $"ATEM Preview → {b.Preview}"));
        for (var i = 0; i < b.Dsks.Count; i++)
            if (a.Dsks[i].OnAir != b.Dsks[i].OnAir) _timeline.Add((now, $"ATEM DSK {i + 1} {(b.Dsks[i].OnAir ? "ON AIR" : "off")} (input {b.Dsks[i].Fill})"));
        for (var i = 0; i < b.Usks.Count; i++)
            if (a.Usks[i].OnAir != b.Usks[i].OnAir) _timeline.Add((now, $"ATEM key {i + 1} {(b.Usks[i].OnAir ? "ON AIR" : "off")} (input {b.Usks[i].Fill})"));
    }

    private void OnFunction(VmixFunctionCall c)
    {
        lock (_gate) _timeline.Add((c.AtMs, $"vMix ← {c} ({c.From})"));
    }

    private void OnFrame(long ms, double luma)
    {
        lock (_gate) _frames.Add((ms, luma));
    }

    private void Mark(long ms, string text)
    {
        lock (_gate) _timeline.Add((ms, "TESTER: " + text));
    }

    private (long Ms, AtemMockSnapshot State)? FirstAtem(long since, Func<AtemMockSnapshot, bool> match)
    {
        lock (_gate)
        {
            foreach (var h in _atemHistory)
                if (h.Ms >= since && match(h.State)) return h;
        }
        return null;
    }

    private int VmixActiveAt(long ms)
    {
        lock (_gate)
        {
            var found = _vmixHistory.LastOrDefault(h => h.Ms <= ms);
            return _vmixHistory.Count == 0 ? _rig.Vmix.Snapshot.Active : found.Active;
        }
    }

    private IReadOnlyList<VmixFunctionCall> CallsSince(long ms) =>
        _rig.Vmix.Calls.Where(c => c.AtMs >= ms && c.From != "vMix operator" && c.From != "Check").ToList();

    private async Task<bool> WaitFor(Func<bool> condition, int timeoutMs, CancellationToken ct)
    {
        var end = _rig.NowMs + timeoutMs;
        while (_rig.NowMs < end)
        {
            if (condition()) return true;
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
        return condition();
    }

    private void Begin(CheckStep step) => Set(step, CheckResult.Running, "");

    private void Set(CheckStep step, CheckResult result, string detail)
    {
        step.Result = result;
        step.Detail = detail;
        if (result is not CheckResult.Running) _rig.AddLog("Check", step.ToString());
        Changed?.Invoke();
    }

    /// <summary>The result as plain text, for the clipboard or a support message.</summary>
    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Endora Replay Tester - full system check, {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"Result: {(Passed ? "PASSED" : "FAILED")}");
        sb.AppendLine($"Replay on ATEM input {S.ReplayAtemInput}, scoreboard on input {S.ScoreboardAtemInput} ({KeyerName}), stinger {S.StingerLengthMs} ms with transition point {S.StingerCutPointMs} ms");
        sb.AppendLine();
        foreach (var s in Steps) sb.AppendLine(s.ToString());
        sb.AppendLine();
        sb.AppendLine("Timeline (ms from the start of the check):");
        foreach (var (ms, text) in Timeline.OrderBy(t => t.Ms)) sb.AppendLine($"{ms - _startMs,8}  {text}");
        return sb.ToString();
    }
}
