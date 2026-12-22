using EndoraReplay.Core.Model;

namespace EndoraReplay.Core.Vmix;

public enum VmixFlowState
{
    /// <summary>vMix is not connected. Manual buttons still work.</summary>
    Offline,

    /// <summary>Watching vMix, nothing on air.</summary>
    Idle,

    /// <summary>Going to the replay: stinger running / waiting for the cut.</summary>
    GoingIn,

    /// <summary>The vMix replay is on ATEM Program.</summary>
    OnAir,

    /// <summary>Going back to live.</summary>
    GoingOut,
}

public abstract record VmixFlowAction;

/// <summary>vMix shortcut function, e.g. <c>Stinger1 Input=Replay</c>.</summary>
public sealed record VmixCommandAction(string Function, string? Input) : VmixFlowAction;

public sealed record AtemPreviewAction(int Input) : VmixFlowAction;

public sealed record AtemCutAction(int Input) : VmixFlowAction;

public sealed record AtemAutoAction(int Input, AtemTransitionStyle Style) : VmixFlowAction;

/// <summary>Self-keyed luma key of <paramref name="Input"/> on a downstream keyer (black is keyed out).</summary>
public sealed record AtemKeyConfigureAction(int Keyer, int Input) : VmixFlowAction;

public sealed record AtemKeyOnAirAction(int Keyer, bool OnAir) : VmixFlowAction;

/// <summary>Take the scoreboard off air if it is on, and remember that Endora did it.</summary>
public sealed record ScoreboardHideAction : VmixFlowAction;

/// <summary>Put the scoreboard back if Endora took it off.</summary>
public sealed record ScoreboardRestoreAction : VmixFlowAction;

public sealed record FlowAlertAction(bool Warning, string Message) : VmixFlowAction;

/// <summary>A replay cycle ended. Times are in flow milliseconds.</summary>
public sealed record CycleDoneAction(long StartMs, long OnAirMs, long EndMs, bool Manual, string? Problem) : VmixFlowAction;

/// <summary>
/// The vMix replay cycle as a pure state machine: vMix replay plays → ATEM onto the vMix input (cut, mix or vMix stinger
/// keyed over live) → scoreboard off → replay ends → ATEM back to live → scoreboard back. Time is passed in (ms), every
/// method returns the actions to run now, and <see cref="Tick"/> releases timed steps. Not thread-safe: one caller.
/// </summary>
public sealed class VmixReplayFlow
{
    private VmixSettings _o;
    private readonly List<(long Due, Action<List<VmixFlowAction>> Run, int Order)> _steps = [];
    private int _order;
    private bool _vmixConnected;
    private bool _replayActive;
    private long? _stopSince;
    private int? _program;
    private bool _atemConnected;
    private bool _keyOnAir;
    private bool _cutInSent;
    private long _cycleStart, _onAirAt;
    private bool _manual;
    private string? _problem;

    public VmixReplayFlow(VmixSettings options) => _o = options;

    public VmixFlowState State { get; private set; } = VmixFlowState.Offline;

    /// <summary>Steps of the current cycle that are done (0-6), for the operator screen.</summary>
    public int StepsDone { get; private set; }

    /// <summary>Input Endora returns to after the replay.</summary>
    public int ReturnInput { get; private set; }

    public long OnAirSinceMs => _onAirAt;
    public bool ManualCycle => _manual;
    public bool VmixConnected => _vmixConnected;
    public bool HasPendingSteps => _steps.Count > 0;

    public event Action<VmixFlowState>? StateChanged;

    public void UpdateOptions(VmixSettings options) => _o = options;

    // ---------------- inputs ----------------

    public List<VmixFlowAction> OnVmixConnection(bool connected, long now)
    {
        var a = new List<VmixFlowAction>();
        if (connected == _vmixConnected) return a;
        _vmixConnected = connected;
        if (connected)
        {
            if (State == VmixFlowState.Offline) SetState(VmixFlowState.Idle);
            a.Add(new FlowAlertAction(false, "vMix connected."));
            return a;
        }
        _replayActive = false;
        _stopSince = null;
        a.Add(new FlowAlertAction(true, "vMix disconnected."));
        switch (State)
        {
            case VmixFlowState.Idle:
                SetState(VmixFlowState.Offline);
                break;
            case VmixFlowState.GoingIn or VmixFlowState.OnAir when _o.OnDisconnect == VmixDisconnectAction.BackToLive:
                _problem = "vMix disconnected";
                GoOut(now, a);
                break;
            case VmixFlowState.GoingIn or VmixFlowState.OnAir:
                a.Add(new FlowAlertAction(true, "vMix lost while the replay is on air. Press BACK TO LIVE when ready."));
                break;
        }
        return a;
    }

    /// <summary>The replay is running in vMix (or on the vMix output, depending on <see cref="VmixSettings.Trigger"/>).</summary>
    public List<VmixFlowAction> OnReplay(bool active, long now)
    {
        var a = new List<VmixFlowAction>();
        if (active == _replayActive) return a;
        _replayActive = active;
        if (active)
        {
            _stopSince = null;
            if (State == VmixFlowState.Idle && _o.Auto) GoIn(now, manual: false, a);
            else if (State == VmixFlowState.GoingOut) a.Add(new FlowAlertAction(false, "vMix replay started while going back to live; ignored."));
        }
        else
        {
            _stopSince = now;
        }
        return a;
    }

    public List<VmixFlowAction> OnAtem(bool connected, int? program, long now)
    {
        var a = new List<VmixFlowAction>();
        _atemConnected = connected;
        var prev = _program;
        _program = connected ? program : null;
        if (!connected || prev == program || program is null) return a;
        // The operator took Program somewhere else mid-replay: stop, and don't fight them.
        if (State == VmixFlowState.OnAir && program != _o.AtemInput && !HasPendingCut())
        {
            a.Add(new FlowAlertAction(true, $"ATEM Program moved to input {program} by hand; the replay cycle stopped."));
            _steps.Clear();
            if (_keyOnAir) KeyOff(a);
            a.Add(new ScoreboardRestoreAction());
            Finish(now, "operator cut away", a);
        }
        return a;
    }

    public List<VmixFlowAction> Tick(long now)
    {
        var a = new List<VmixFlowAction>();
        foreach (var s in _steps.Where(s => s.Due <= now).OrderBy(s => s.Due).ThenBy(s => s.Order).ToList())
        {
            _steps.Remove(s);
            s.Run(a);
        }
        if (_stopSince is { } since && now - since >= _o.StopHoldMs && !_replayActive)
        {
            _stopSince = null;
            if (State is VmixFlowState.OnAir or VmixFlowState.GoingIn && !_manual && _o.Auto) GoOut(now, a);
        }
        if (State == VmixFlowState.OnAir && _o.MaxReplaySeconds > 0 && now - _onAirAt >= _o.MaxReplaySeconds * 1000L)
        {
            a.Add(new FlowAlertAction(true, $"Replay longer than {_o.MaxReplaySeconds} s; back to live."));
            _problem = "too long";
            GoOut(now, a);
        }
        return a;
    }

    public List<VmixFlowAction> CutToReplay(long now)
    {
        var a = new List<VmixFlowAction>();
        if (State is VmixFlowState.Idle or VmixFlowState.Offline) GoIn(now, manual: true, a);
        else a.Add(new FlowAlertAction(false, "A replay cycle is already running."));
        return a;
    }

    public List<VmixFlowAction> BackToLive(long now)
    {
        var a = new List<VmixFlowAction>();
        if (State is VmixFlowState.OnAir or VmixFlowState.GoingIn) GoOut(now, a);
        else if (State == VmixFlowState.GoingOut) a.Add(new FlowAlertAction(false, "Already going back to live."));
        else a.Add(new FlowAlertAction(false, "Nothing is on air."));
        return a;
    }

    // ---------------- sequences ----------------

    private bool DrivesVmix => _o.Trigger == VmixTrigger.ReplayPlays;
    private string? Black => string.IsNullOrWhiteSpace(_o.BlackInput) ? null : _o.BlackInput;

    private void GoIn(long now, bool manual, List<VmixFlowAction> a)
    {
        _steps.Clear();
        _manual = manual;
        _problem = null;
        _cycleStart = now;
        _cutInSent = false;
        ReturnInput = _o.ReturnTo == VmixReturnTo.PreviousProgram && _program is { } p && p != _o.AtemInput ? p : _o.ReturnInput;
        SetState(VmixFlowState.GoingIn);
        StepsDone = 1;
        var mode = _o.TransitionIn;
        if (mode == VmixTransition.VmixStinger && Black is null)
        {
            a.Add(new FlowAlertAction(true, "vMix stinger needs a black input in vMix; using CUT."));
            mode = VmixTransition.Cut;
        }
        a.Add(new FlowAlertAction(false, manual ? "Cut to replay (manual)." : "vMix replay started."));
        a.Add(new ScoreboardHideAction());
        var d = Math.Max(0, _o.VmixDelayMs);
        switch (mode)
        {
            case VmixTransition.VmixStinger:
                if (DrivesVmix) a.Add(new VmixCommandAction($"Stinger{_o.StingerNumber}", _o.ReplayInput));
                a.Add(new AtemKeyConfigureAction(_o.StingerKeyer, _o.AtemInput));
                a.Add(new AtemPreviewAction(_o.AtemInput));
                At(now + d, x => { x.Add(new AtemKeyOnAirAction(_o.StingerKeyer, true)); _keyOnAir = true; });
                At(now + d + _o.StingerCoverMs, x => CutIn(x, now + d + _o.StingerCoverMs, auto: null));
                At(now + d + _o.StingerDurationMs, KeyOff);
                break;
            case VmixTransition.Mix:
                if (DrivesVmix) a.Add(new VmixCommandAction("CutDirect", _o.ReplayInput));
                a.Add(new AtemPreviewAction(_o.AtemInput));
                At(now + d, x => CutIn(x, now + d, _o.MixStyle));
                break;
            default:
                if (DrivesVmix) a.Add(new VmixCommandAction("CutDirect", _o.ReplayInput));
                a.Add(new AtemPreviewAction(_o.AtemInput));
                At(now + d, x => CutIn(x, now + d, auto: null));
                break;
        }
    }

    private void CutIn(List<VmixFlowAction> a, long at, AtemTransitionStyle? auto)
    {
        a.Add(auto is { } style ? new AtemAutoAction(_o.AtemInput, style) : new AtemCutAction(_o.AtemInput));
        _cutInSent = true;
        _onAirAt = at;
        StepsDone = 3;
        SetState(VmixFlowState.OnAir);
    }

    private void GoOut(long now, List<VmixFlowAction> a)
    {
        var wasKeyed = _keyOnAir;
        _steps.Clear();
        if (!_cutInSent)
        {
            // Never reached the replay: just tidy up.
            if (wasKeyed) KeyOff(a);
            if (DrivesVmix && Black is { } blk) a.Add(new VmixCommandAction("CutDirect", blk));
            a.Add(new ScoreboardRestoreAction());
            Finish(now, _problem ?? "stopped before the cut", a);
            return;
        }
        SetState(VmixFlowState.GoingOut);
        StepsDone = 4;
        a.Add(new FlowAlertAction(false, "vMix replay ended; back to live."));
        var back = ReturnInput;
        var mode = _o.TransitionOut;
        if (mode == VmixTransition.VmixStinger && (Black is null || !DrivesVmix && !_vmixConnected))
            mode = VmixTransition.Cut;
        if (mode == VmixTransition.VmixStinger && !_vmixConnected)
        {
            a.Add(new FlowAlertAction(true, "vMix not connected: back to live with CUT instead of the stinger."));
            mode = VmixTransition.Cut;
        }
        var d = Math.Max(0, _o.VmixDelayMs);
        a.Add(new AtemPreviewAction(back));
        switch (mode)
        {
            case VmixTransition.VmixStinger:
                if (DrivesVmix) a.Add(new VmixCommandAction($"Stinger{_o.StingerNumber}", Black));
                a.Add(new AtemKeyConfigureAction(_o.StingerKeyer, _o.AtemInput));
                At(now + d, x => { x.Add(new AtemKeyOnAirAction(_o.StingerKeyer, true)); _keyOnAir = true; });
                At(now + d + _o.StingerCoverMs, x => { x.Add(new AtemCutAction(back)); StepsDone = 5; });
                At(now + d + _o.StingerDurationMs, KeyOff);
                At(now + d + _o.StingerDurationMs + _o.ScoreboardBackDelayMs, x => Done(x, now + d + _o.StingerDurationMs + _o.ScoreboardBackDelayMs));
                break;
            case VmixTransition.Mix:
                if (wasKeyed) KeyOff(a);
                a.Add(new AtemAutoAction(back, _o.MixStyle));
                StepsDone = 5;
                if (DrivesVmix && Black is { } b1) At(now + _o.MixDurationMs, x => x.Add(new VmixCommandAction("CutDirect", b1)));
                At(now + Math.Max(_o.MixDurationMs, _o.ScoreboardBackDelayMs), x => Done(x, now + Math.Max(_o.MixDurationMs, _o.ScoreboardBackDelayMs)));
                break;
            default:
                if (wasKeyed) KeyOff(a);
                a.Add(new AtemCutAction(back));
                StepsDone = 5;
                if (DrivesVmix && Black is { } b2) At(now + Math.Max(d, 100), x => x.Add(new VmixCommandAction("CutDirect", b2)));
                At(now + _o.ScoreboardBackDelayMs, x => Done(x, now + _o.ScoreboardBackDelayMs));
                break;
        }
    }

    private void Done(List<VmixFlowAction> a, long at)
    {
        a.Add(new ScoreboardRestoreAction());
        StepsDone = 6;
        Finish(at, _problem, a);
    }

    private void Finish(long at, string? problem, List<VmixFlowAction> a)
    {
        a.Add(new CycleDoneAction(_cycleStart, _cutInSent ? _onAirAt : at, at, _manual, problem));
        _cutInSent = false;
        _manual = false;
        _problem = null;
        StepsDone = 0;
        SetState(_vmixConnected ? VmixFlowState.Idle : VmixFlowState.Offline);
    }

    private void KeyOff(List<VmixFlowAction> a)
    {
        a.Add(new AtemKeyOnAirAction(_o.StingerKeyer, false));
        _keyOnAir = false;
    }

    private bool HasPendingCut() => State != VmixFlowState.OnAir || _steps.Count > 0 && !_cutInSent;

    private void At(long due, Action<List<VmixFlowAction>> run) => _steps.Add((due, run, _order++));

    private void SetState(VmixFlowState s)
    {
        if (State == s) return;
        State = s;
        StateChanged?.Invoke(s);
    }
}
