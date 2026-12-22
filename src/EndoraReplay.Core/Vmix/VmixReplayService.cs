using System.Collections.Concurrent;
using EndoraReplay.Core.Abstractions;
using EndoraReplay.Core.Config;
using EndoraReplay.Core.Model;
using EndoraReplay.Core.Services;

namespace EndoraReplay.Core.Vmix;

/// <summary>The scoreboard key as the vMix flow needs it. Implemented by the app over ATEM DSK 2 / upstream key 1.</summary>
public interface IScoreboardControl
{
    bool Enabled { get; }
    bool HideDuringReplay { get; }
    bool OnAir { get; }

    /// <summary>Puts the scoreboard on or off air. Returns an error for the operator, or null.</summary>
    string? Set(bool onAir);
}

/// <summary>One vMix replay that went to air, for the history list.</summary>
public sealed record VmixReplayRecord(int Number, DateTime StartLocal, double OnAirSeconds, bool Manual, string? Problem);

/// <summary>
/// Runs <see cref="VmixReplayFlow"/> against the real world: vMix events in, ATEM / vMix / scoreboard commands out.
/// One loop thread owns the flow; inputs are queued and timed steps are released every 10 ms.
/// </summary>
public sealed class VmixReplayService : IAsyncDisposable
{
    private readonly IVmixClient _vmix;
    private readonly AtemSwitcherService _atem;
    private readonly IScoreboardControl _scoreboard;
    private readonly DiagnosticsService _diag;
    private readonly IClock _clock;
    private readonly Func<bool> _overrideActive;
    private readonly ConcurrentQueue<Func<long, List<VmixFlowAction>>> _inputs = new();
    private readonly List<VmixReplayRecord> _history = [];
    private readonly object _gate = new();
    private VmixReplayFlow _flow;
    private VmixSettings _o;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _scoreboardHiddenByUs;
    private bool _replayActive;
    private int _replayCount;

    public VmixReplayService(IVmixClient vmix, AtemSwitcherService atem, IScoreboardControl scoreboard,
        DiagnosticsService diagnostics, IClock clock, Func<bool> overrideActive, VmixSettings options)
    {
        _vmix = vmix;
        _atem = atem;
        _scoreboard = scoreboard;
        _diag = diagnostics;
        _clock = clock;
        _overrideActive = overrideActive;
        _o = options;
        _flow = new VmixReplayFlow(options);
        _vmix.ConnectionChanged += c => _inputs.Enqueue(now => _flow.OnVmixConnection(c, now));
        _vmix.StateChanged += OnVmixState;
        _vmix.FunctionError += e => _diag.Warn(LogCategory.Vmix, $"vMix refused a command: {e}");
        _atem.StateChanged += s => _inputs.Enqueue(now => _flow.OnAtem(s.Connected, s.ProgramInput, now));
    }

    public VmixFlowState State => _flow.State;
    public int StepsDone => _flow.StepsDone;
    public int ReturnInput => _flow.ReturnInput;
    public bool VmixConnected => _vmix.Connected;
    public VmixState VmixState => _vmix.State;
    public VmixSettings Options => _o;
    public bool ReplayActive => _replayActive;
    public bool ScoreboardHiddenForReplay => _scoreboardHiddenByUs;

    /// <summary>Seconds the replay has been on air, while on air.</summary>
    public double OnAirSeconds => _flow.State is VmixFlowState.OnAir or VmixFlowState.GoingOut
        ? Math.Max(0, (NowMs - _flow.OnAirSinceMs) / 1000.0) : 0;

    public VmixInput? ReplayInputInfo => _vmix.State.Find(_o.ReplayInput);

    public IReadOnlyList<VmixReplayRecord> History { get { lock (_gate) return _history.ToList(); } }

    /// <summary>Raised on the loop thread when anything shown on screen changes.</summary>
    public event Action? Changed;

    private long NowMs => _clock.NowTicks / TimeSpan.TicksPerMillisecond;

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        _flow.StateChanged += _ => Changed?.Invoke();
        if (_o.Enabled) _vmix.Start(_o.Host, _o.Port, _o.PollMs);
        var ct = _cts.Token;
        _loop = Task.Run(() => LoopAsync(ct));
    }

    /// <summary>Applies new settings. Reconnects vMix when its address changed.</summary>
    public async Task ApplyAsync(VmixSettings options)
    {
        var reconnect = options.Enabled != _o.Enabled || options.Host != _o.Host || options.Port != _o.Port || options.PollMs != _o.PollMs;
        _inputs.Enqueue(_ => { _flow.UpdateOptions(options); return []; });
        _o = options;
        if (!reconnect) return;
        await _vmix.StopAsync().ConfigureAwait(false);
        if (options.Enabled) _vmix.Start(options.Host, options.Port, options.PollMs);
    }

    public void CutToReplay() => _inputs.Enqueue(now => _flow.CutToReplay(now));
    public void BackToLive() => _inputs.Enqueue(now => _flow.BackToLive(now));

    /// <summary>Turns the automatic cycle on or off (manual buttons keep working).</summary>
    public void SetAuto(bool auto)
    {
        _o.Auto = auto;
        _inputs.Enqueue(_ => { _flow.UpdateOptions(_o); return []; });
        _diag.Info(LogCategory.Vmix, auto ? "Automatic replay cycle on." : "Automatic replay cycle off: manual buttons only.");
        Changed?.Invoke();
    }

    /// <summary>The operator's own scoreboard choice wins over bringing it back after a replay.</summary>
    public void ForgetScoreboardHidden() => _scoreboardHiddenByUs = false;

    private void OnVmixState(VmixState s)
    {
        var input = s.Find(_o.ReplayInput);
        var active = input is not null && (_o.Trigger == VmixTrigger.ReplayPlays ? input.IsRunning : s.Active == input.Number);
        if (active != _replayActive)
        {
            _replayActive = active;
            _inputs.Enqueue(now => _flow.OnReplay(active, now));
        }
        Changed?.Invoke();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        // Seed with the switcher's current state.
        var snap = _atem.Snapshot;
        _inputs.Enqueue(now => _flow.OnAtem(snap.Connected, snap.ProgramInput, now));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await StepAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Runs queued inputs and due steps. Public for tests that drive time by hand.</summary>
    public async Task StepAsync()
    {
        var actions = new List<VmixFlowAction>();
        while (_inputs.TryDequeue(out var input))
        {
            try { actions.AddRange(input(NowMs)); }
            catch (Exception e) { _diag.Error(LogCategory.Vmix, $"Replay flow error: {e.Message}"); }
        }
        actions.AddRange(_flow.Tick(NowMs));
        if (actions.Count == 0) return;
        foreach (var a in actions) await RunAsync(a).ConfigureAwait(false);
        Changed?.Invoke();
    }

    private async Task RunAsync(VmixFlowAction action)
    {
        try
        {
            switch (action)
            {
                case FlowAlertAction f:
                    if (f.Warning) _diag.Warn(LogCategory.Vmix, f.Message); else _diag.Info(LogCategory.Vmix, f.Message);
                    break;
                case VmixCommandAction v:
                    var args = v.Input is null ? null : new Dictionary<string, string> { ["Input"] = v.Input };
                    await _vmix.SendFunctionAsync(v.Function, args).ConfigureAwait(false);
                    _diag.Info(LogCategory.Vmix, v.Input is null ? v.Function : $"{v.Function} → {v.Input}");
                    break;
                case CycleDoneAction c:
                    lock (_gate)
                    {
                        _replayCount++;
                        _history.Insert(0, new VmixReplayRecord(_replayCount, _clock.UtcNow.AddMilliseconds(c.StartMs - NowMs).ToLocalTime(),
                            Math.Max(0, (c.EndMs - c.OnAirMs) / 1000.0), c.Manual, c.Problem));
                        if (_history.Count > 200) _history.RemoveAt(_history.Count - 1);
                    }
                    break;
                case ScoreboardHideAction:
                    if (!_scoreboard.Enabled || !_scoreboard.HideDuringReplay || !_scoreboard.OnAir || _scoreboardHiddenByUs) break;
                    if (Blocked("scoreboard off")) break;
                    if (_scoreboard.Set(false) is { } e1) _diag.Warn(LogCategory.Scoreboard, e1);
                    else { _scoreboardHiddenByUs = true; _diag.Info(LogCategory.Scoreboard, "Scoreboard hidden for the replay."); }
                    break;
                case ScoreboardRestoreAction:
                    if (!_scoreboardHiddenByUs) break;
                    _scoreboardHiddenByUs = false;
                    if (Blocked("scoreboard on")) break;
                    if (_scoreboard.Set(true) is { } e2) _diag.Warn(LogCategory.Scoreboard, e2);
                    else _diag.Info(LogCategory.Scoreboard, "Scoreboard back after the replay.");
                    break;
                default:
                    if (Blocked(action.ToString())) break;
                    await RunAtemAsync(action).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception e)
        {
            _diag.Error(action is VmixCommandAction ? LogCategory.Vmix : LogCategory.Atem, $"{Describe(action)} failed: {e.Message}");
        }
    }

    private async Task RunAtemAsync(VmixFlowAction action)
    {
        switch (action)
        {
            case AtemPreviewAction p:
                await _atem.SetPreviewAsync(p.Input).ConfigureAwait(false);
                break;
            case AtemCutAction c:
                if (_atem.Snapshot.PreviewInput != c.Input) await _atem.SetPreviewAsync(c.Input).ConfigureAwait(false);
                await _atem.CutAsync().ConfigureAwait(false);
                break;
            case AtemAutoAction m:
                if (_atem.Snapshot.PreviewInput != m.Input) await _atem.SetPreviewAsync(m.Input).ConfigureAwait(false);
                await _atem.AutoAsync(m.Style).ConfigureAwait(false);
                break;
            case AtemKeyConfigureAction k:
                await _atem.ConfigureDownstreamKeyAsync(k.Keyer, k.Input, AutomationSettings.StingerKeyClip, AutomationSettings.StingerKeyGain).ConfigureAwait(false);
                break;
            case AtemKeyOnAirAction o:
                await _atem.SetDownstreamKeyOnAirAsync(o.Keyer, o.OnAir).ConfigureAwait(false);
                break;
        }
    }

    private bool _overrideWarned;

    private bool Blocked(string what)
    {
        if (!_overrideActive()) { _overrideWarned = false; return false; }
        if (!_overrideWarned) _diag.Warn(LogCategory.Vmix, $"Emergency override is on: Endora sends no ATEM commands ({what} skipped).");
        _overrideWarned = true;
        return true;
    }

    private static string Describe(VmixFlowAction a) => a switch
    {
        VmixCommandAction v => $"vMix {v.Function}",
        AtemCutAction c => $"ATEM cut to {c.Input}",
        AtemAutoAction m => $"ATEM {m.Style} to {m.Input}",
        AtemPreviewAction p => $"ATEM preview {p.Input}",
        AtemKeyConfigureAction k => $"ATEM DSK {k.Keyer} setup",
        AtemKeyOnAirAction o => $"ATEM DSK {o.Keyer} {(o.OnAir ? "on" : "off")}",
        _ => a.GetType().Name,
    };

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try { if (_loop is not null) await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
            _cts.Dispose();
        }
        await _vmix.DisposeAsync().ConfigureAwait(false);
    }
}
