using System.Net;
using System.Net.Sockets;
using System.Text;
using EndoraReplay.Core.Abstractions;
using EndoraReplay.Core.Model;
using EndoraReplay.Core.Services;
using EndoraReplay.Core.Simulation;
using EndoraReplay.Core.Vmix;

namespace EndoraReplay.Core.Tests;

public class VmixProtocolTests
{
    private const string Xml = """
        <vmix><version>27.0.0.49</version><edition>4K</edition>
        <inputs>
          <input key="aa-11" number="1" type="Capture" title="Cam 1" shortTitle="Cam 1" state="Running" />
          <input key="bb-22" number="2" type="Colour" title="Black" shortTitle="Black" state="Paused" />
          <input key="cc-33" number="3" type="Replay" title="Replay A" shortTitle="Replay" state="Paused" />
        </inputs>
        <active>2</active><preview>3</preview></vmix>
        """;

    [Fact]
    public void Parses_inputs_active_and_preview()
    {
        var s = VmixProtocol.ParseXml(Xml);
        Assert.Equal("27.0.0.49", s.Version);
        Assert.Equal(3, s.Inputs.Count);
        Assert.Equal(2, s.Active);
        Assert.Equal(3, s.Preview);
        Assert.True(s.Inputs[0].IsRunning);
        Assert.False(s.Inputs[2].IsRunning);
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("Replay A", 3)]
    [InlineData("replay", 3)]
    [InlineData("bb-22", 2)]
    [InlineData("black", 2)]
    public void Finds_input_by_number_title_short_title_or_key(string reference, int expected) =>
        Assert.Equal(expected, VmixProtocol.ParseXml(Xml).Find(reference)?.Number);

    [Fact]
    public void Unknown_input_is_null() => Assert.Null(VmixProtocol.ParseXml(Xml).Find("Nope"));

    [Theory]
    [InlineData("ACTS OK InputPlaying 3 1", "InputPlaying", 3, 1.0)]
    [InlineData("ACTS OK Input 2 0", "Input", 2, 0.0)]
    [InlineData("ACTS InputPlaying 3 0", "InputPlaying", 3, 0.0)]
    public void Parses_activator_lines(string line, string name, int input, double value)
    {
        var a = VmixProtocol.ParseActs(line)!;
        Assert.Equal(name, a.Name);
        Assert.Equal(input, a.Input);
        Assert.Equal(value, a.Value);
    }

    [Theory]
    [InlineData("SUBSCRIBE OK ACTS")]
    [InlineData("ACTS ER No Input")]
    [InlineData("FUNCTION OK Completed")]
    public void Ignores_other_lines(string line) => Assert.Null(VmixProtocol.ParseActs(line));

    [Fact]
    public void Function_line_is_url_encoded() =>
        Assert.Equal("FUNCTION Stinger1 Input=Replay%20A\r\n", VmixProtocol.Function("Stinger1", new Dictionary<string, string> { ["Input"] = "Replay A" }));
}

public class VmixFlowTests
{
    private static VmixSettings Opts(Action<VmixSettings>? edit = null)
    {
        var o = new VmixSettings
        {
            Enabled = true, ReplayInput = "Replay", BlackInput = "Black", AtemInput = 5, ReturnInput = 1,
            TransitionIn = VmixTransition.VmixStinger, TransitionOut = VmixTransition.VmixStinger,
            StingerCoverMs = 500, StingerDurationMs = 1200, VmixDelayMs = 100, StopHoldMs = 300, ScoreboardBackDelayMs = 500,
            MaxReplaySeconds = 30,
        };
        edit?.Invoke(o);
        return o;
    }

    /// <summary>A flow that is connected to vMix and sees CAM 2 on ATEM Program.</summary>
    private static VmixReplayFlow Ready(VmixSettings o)
    {
        var f = new VmixReplayFlow(o);
        f.OnVmixConnection(true, 0);
        f.OnAtem(true, 2, 0);
        return f;
    }

    /// <summary>Runs the flow from <paramref name="from"/> to <paramref name="to"/> ms, collecting actions with their time.</summary>
    private static List<(long T, VmixFlowAction A)> Run(VmixReplayFlow f, long from, long to)
    {
        var all = new List<(long, VmixFlowAction)>();
        for (var t = from; t <= to; t += 10)
            all.AddRange(f.Tick(t).Select(a => (t, a)));
        return all;
    }

    [Fact]
    public void Stinger_in_keys_over_live_cuts_at_cover_and_hides_scoreboard()
    {
        var f = Ready(Opts());
        var now = f.OnReplay(true, 1000);
        Assert.Equal(VmixFlowState.GoingIn, f.State);
        Assert.Contains(new VmixCommandAction("Stinger1", "Replay"), now);
        Assert.Contains(now, a => a is ScoreboardHideAction);
        Assert.Contains(new AtemKeyConfigureAction(1, 5), now);
        Assert.Contains(new AtemPreviewAction(5), now);

        var timed = Run(f, 1000, 3000);
        Assert.Equal(1100, timed.Single(x => x.A is AtemKeyOnAirAction { OnAir: true }).T);
        Assert.Equal(1600, timed.Single(x => x.A is AtemCutAction).T);
        Assert.Equal(new AtemCutAction(5), timed.Single(x => x.A is AtemCutAction).A);
        Assert.Equal(2300, timed.Single(x => x.A is AtemKeyOnAirAction { OnAir: false }).T);
        Assert.Equal(VmixFlowState.OnAir, f.State);
        Assert.Equal(2, f.ReturnInput);
    }

    [Fact]
    public void Replay_end_runs_stinger_out_back_to_previous_camera_and_restores_scoreboard()
    {
        var f = Ready(Opts());
        f.OnReplay(true, 0);
        Run(f, 0, 2000);
        f.OnAtem(true, 5, 1700);
        f.OnReplay(false, 5000);
        Assert.DoesNotContain(Run(f, 5000, 5290), x => x.A is AtemCutAction); // stop hold: a quick pause is ignored
        var timed = Run(f, 5300, 8000);
        Assert.Equal(VmixFlowState.Idle, f.State);
        Assert.Contains(timed, x => x.A == new VmixCommandAction("Stinger1", "Black"));
        Assert.Equal(new AtemCutAction(2), timed.Single(x => x.A is AtemCutAction).A);
        Assert.Equal(5300 + 100 + 500, timed.Single(x => x.A is AtemCutAction).T);
        Assert.Equal(5300 + 100 + 1200 + 500, timed.Single(x => x.A is ScoreboardRestoreAction).T);
        var done = (CycleDoneAction)timed.Single(x => x.A is CycleDoneAction).A;
        Assert.False(done.Manual);
        Assert.Null(done.Problem);
    }

    [Fact]
    public void Quick_pause_and_resume_keeps_the_replay_on_air()
    {
        var f = Ready(Opts());
        f.OnReplay(true, 0);
        Run(f, 0, 2000);
        f.OnReplay(false, 3000);
        Run(f, 3000, 3200);
        f.OnReplay(true, 3200);
        Run(f, 3200, 5000);
        Assert.Equal(VmixFlowState.OnAir, f.State);
    }

    [Fact]
    public void Cut_mode_puts_replay_on_vmix_output_then_cuts_atem()
    {
        var f = Ready(Opts(o => { o.TransitionIn = VmixTransition.Cut; o.TransitionOut = VmixTransition.Cut; }));
        var now = f.OnReplay(true, 0);
        Assert.Contains(new VmixCommandAction("CutDirect", "Replay"), now);
        Assert.DoesNotContain(now, a => a is AtemKeyConfigureAction);
        var timed = Run(f, 0, 500);
        Assert.Equal(100, timed.Single(x => x.A is AtemCutAction).T);
        f.OnReplay(false, 1000);
        var back = Run(f, 1000, 3000);
        Assert.Equal(new AtemCutAction(2), back.Single(x => x.A is AtemCutAction).A);
        Assert.Contains(back, x => x.A == new VmixCommandAction("CutDirect", "Black"));
        Assert.Equal(VmixFlowState.Idle, f.State);
    }

    [Fact]
    public void Mix_mode_uses_atem_auto()
    {
        var f = Ready(Opts(o => { o.TransitionIn = VmixTransition.Mix; o.MixStyle = AtemTransitionStyle.Dip; }));
        f.OnReplay(true, 0);
        Assert.Equal(new AtemAutoAction(5, AtemTransitionStyle.Dip), Run(f, 0, 500).Single(x => x.A is AtemAutoAction).A);
    }

    [Fact]
    public void Operator_cut_away_stops_the_cycle_without_fighting()
    {
        var f = Ready(Opts(o => o.TransitionIn = VmixTransition.Cut));
        f.OnReplay(true, 0);
        Run(f, 0, 500);
        f.OnAtem(true, 5, 200);
        var a = f.OnAtem(true, 3, 2000);
        Assert.Equal(VmixFlowState.Idle, f.State);
        Assert.Contains(a, x => x is ScoreboardRestoreAction);
        Assert.DoesNotContain(a, x => x is AtemCutAction or AtemAutoAction);
        f.OnReplay(false, 3000);
        Assert.DoesNotContain(Run(f, 3000, 5000), x => x.A is AtemCutAction);
    }

    [Fact]
    public void Auto_off_ignores_vmix_but_manual_buttons_work()
    {
        var f = Ready(Opts(o => { o.Auto = false; o.TransitionIn = VmixTransition.Cut; o.TransitionOut = VmixTransition.Cut; }));
        Assert.Empty(f.OnReplay(true, 0));
        Assert.Equal(VmixFlowState.Idle, f.State);
        f.CutToReplay(100);
        Run(f, 100, 400);
        Assert.Equal(VmixFlowState.OnAir, f.State);
        f.BackToLive(1000);
        var timed = Run(f, 1000, 2000);
        Assert.True(((CycleDoneAction)timed.Single(x => x.A is CycleDoneAction).A).Manual);
    }

    [Fact]
    public void Manual_cycle_is_not_ended_by_vmix_stopping()
    {
        var f = Ready(Opts(o => o.TransitionIn = VmixTransition.Cut));
        f.CutToReplay(0);
        Run(f, 0, 300);
        f.OnReplay(true, 400);
        f.OnReplay(false, 600);
        Run(f, 600, 2000);
        Assert.Equal(VmixFlowState.OnAir, f.State);
    }

    [Fact]
    public void Too_long_replay_goes_back_to_live()
    {
        var f = Ready(Opts(o => { o.TransitionIn = VmixTransition.Cut; o.TransitionOut = VmixTransition.Cut; o.MaxReplaySeconds = 2; }));
        f.OnReplay(true, 0);
        var timed = Run(f, 0, 4000);
        Assert.Contains(timed, x => x.A == new AtemCutAction(2));
        Assert.Equal("too long", ((CycleDoneAction)timed.Single(x => x.A is CycleDoneAction).A).Problem);
    }

    [Fact]
    public void Vmix_loss_on_air_stays_by_default_and_goes_live_when_asked()
    {
        var stay = Ready(Opts(o => o.TransitionIn = VmixTransition.Cut));
        stay.OnReplay(true, 0);
        Run(stay, 0, 300);
        stay.OnVmixConnection(false, 1000);
        Run(stay, 1000, 3000);
        Assert.Equal(VmixFlowState.OnAir, stay.State);

        var live = Ready(Opts(o => { o.TransitionIn = VmixTransition.Cut; o.OnDisconnect = VmixDisconnectAction.BackToLive; }));
        live.OnReplay(true, 0);
        Run(live, 0, 300);
        var a = live.OnVmixConnection(false, 1000);
        var timed = Run(live, 1000, 4000);
        // vMix is gone, so the stinger out falls back to an ATEM cut.
        Assert.Contains(a.Concat(timed.Select(x => x.A)), x => x == new AtemCutAction(2));
        Assert.Equal(VmixFlowState.Offline, live.State);
    }

    [Fact]
    public void Stinger_without_black_input_falls_back_to_cut()
    {
        var f = Ready(Opts(o => o.BlackInput = null));
        var now = f.OnReplay(true, 0);
        Assert.Contains(now, a => a is FlowAlertAction { Warning: true });
        Assert.DoesNotContain(now, a => a is AtemKeyConfigureAction);
    }

    [Fact]
    public void Operator_trigger_mode_never_switches_vmix()
    {
        var f = Ready(Opts(o => o.Trigger = VmixTrigger.ReplayOnVmixOutput));
        var all = f.OnReplay(true, 0).Concat(Run(f, 0, 2000).Select(x => x.A)).ToList();
        f.OnReplay(false, 3000);
        all.AddRange(Run(f, 3000, 6000).Select(x => x.A));
        Assert.DoesNotContain(all, a => a is VmixCommandAction);
        Assert.Contains(all, a => a == new AtemCutAction(5));
        Assert.Contains(all, a => a == new AtemCutAction(2));
    }

    [Fact]
    public void Returns_to_fixed_input_when_set()
    {
        var f = Ready(Opts(o => { o.ReturnTo = VmixReturnTo.FixedInput; o.ReturnInput = 4; }));
        f.OnReplay(true, 0);
        Assert.Equal(4, f.ReturnInput);
    }
}

public class VmixClientTests
{
    [Fact]
    public async Task Subscribes_reads_xml_and_activators_and_sends_functions()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = new StringBuilder();
        var serverDone = new TaskCompletionSource();
        var functionSeen = new TaskCompletionSource();
        _ = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var xml = "<vmix><version>27</version><inputs><input key=\"k\" number=\"3\" type=\"Replay\" title=\"Replay\" shortTitle=\"Replay\" state=\"Paused\"/></inputs><active>1</active><preview>2</preview></vmix>";
            var buf = new byte[4096];
            var sentXml = false;
            while (true)
            {
                var n = await s.ReadAsync(buf);
                if (n == 0) break;
                lock (received) received.Append(Encoding.UTF8.GetString(buf, 0, n));
                string text;
                lock (received) text = received.ToString();
                if (!sentXml && text.Contains("XML\r\n"))
                {
                    sentXml = true;
                    var body = Encoding.UTF8.GetBytes(xml);
                    await s.WriteAsync(Encoding.UTF8.GetBytes($"SUBSCRIBE OK ACTS\r\nXML {body.Length}\r\n"));
                    await s.WriteAsync(body);
                    await s.WriteAsync(Encoding.UTF8.GetBytes("ACTS OK InputPlaying 3 1\r\n"));
                }
                if (text.Contains("FUNCTION Stinger1 Input=Replay\r\n"))
                {
                    await s.WriteAsync(Encoding.UTF8.GetBytes("FUNCTION OK Completed\r\n"));
                    functionSeen.TrySetResult();
                    break;
                }
            }
            serverDone.TrySetResult();
        });

        await using var client = new VmixClient();
        var running = new TaskCompletionSource();
        client.StateChanged += st => { if (st.Find("Replay")?.IsRunning == true) running.TrySetResult(); };
        client.Start("127.0.0.1", port, 5000);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(client.Connected);
        await client.SendFunctionAsync("Stinger1", new Dictionary<string, string> { ["Input"] = "Replay" });
        await functionSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lock (received) Assert.StartsWith("SUBSCRIBE ACTS\r\n", received.ToString());
        listener.Stop();
    }

    [Fact]
    public async Task Sending_while_disconnected_throws()
    {
        await using var client = new VmixClient();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendFunctionAsync("Cut"));
    }
}

public class VmixServiceTests
{
    private sealed class FakeVmix : IVmixClient
    {
        public bool Connected { get; private set; }
        public VmixState State { get; private set; } = VmixState.Empty;
        public List<string> Sent { get; } = [];
        public event Action<bool>? ConnectionChanged;
        public event Action<VmixState>? StateChanged;
        public event Action<VmixActivator>? Activator { add { } remove { } }
        public event Action<string>? FunctionError { add { } remove { } }

        public void Start(string host, int port, int pollMs)
        {
            Connected = true;
            ConnectionChanged?.Invoke(true);
            Push(false);
        }

        public void Push(bool replayRunning)
        {
            State = new VmixState("27", [
                new VmixInput(2, "b", "Black", "Black", "Colour", "Paused"),
                new VmixInput(3, "r", "Replay", "Replay", "Replay", replayRunning ? "Running" : "Paused")], 2, 3);
            StateChanged?.Invoke(State);
        }

        public Task StopAsync() => Task.CompletedTask;

        public Task SendFunctionAsync(string function, IReadOnlyDictionary<string, string>? args = null)
        {
            lock (Sent) Sent.Add(args is null ? function : $"{function} {string.Join(",", args.Select(a => $"{a.Key}={a.Value}"))}");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeScoreboard : IScoreboardControl
    {
        public bool Enabled => true;
        public bool HideDuringReplay => true;
        public bool OnAir { get; set; } = true;
        public string? Set(bool onAir) { OnAir = onAir; return null; }
    }

    [Fact]
    public async Task Full_cycle_against_simulated_atem()
    {
        var clock = new ManualClock();
        await using var diag = new DiagnosticsService(null, () => clock.NowTicks);
        var sim = new SimulatedAtemSwitcher();
        await using var atem = new AtemSwitcherService(_ => sim, diag);
        await atem.StartAsync(new Config.AtemSettings());
        for (var i = 0; i < 100 && !atem.IsConnected; i++) await Task.Delay(10);

        var vmix = new FakeVmix();
        var score = new FakeScoreboard();
        var o = new VmixSettings { Enabled = true, VmixDelayMs = 50, StingerCoverMs = 400, StingerDurationMs = 1000, ScoreboardBackDelayMs = 200 };
        await using var svc = new VmixReplayService(vmix, atem, score, diag, clock, () => false, o);
        sim.PanelProgram(2);
        vmix.Start("x", 1, 500);
        async Task Advance(int ms)
        {
            for (var t = 0; t < ms; t += 10)
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
                await svc.StepAsync();
            }
        }
        await Advance(50);
        Assert.Equal(VmixFlowState.Idle, svc.State);

        vmix.Push(true);
        await Advance(1200);
        Assert.Equal(VmixFlowState.OnAir, svc.State);
        Assert.Equal(5, sim.Snapshot.ProgramInput);
        Assert.False(score.OnAir);
        Assert.False(sim.Snapshot.IsDownstreamKeyOnAir(1));
        Assert.Contains("Stinger1 Input=Replay", vmix.Sent);

        vmix.Push(false);
        await Advance(2500);
        Assert.Equal(VmixFlowState.Idle, svc.State);
        Assert.Equal(2, sim.Snapshot.ProgramInput);
        Assert.True(score.OnAir);
        Assert.Contains("Stinger1 Input=Black", vmix.Sent);
        Assert.Single(svc.History);
    }
}
