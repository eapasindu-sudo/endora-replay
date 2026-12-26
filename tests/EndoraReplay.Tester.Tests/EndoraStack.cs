using EndoraReplay.Core.Config;
using EndoraReplay.Core.Model;
using EndoraReplay.Core.Services;
using EndoraReplay.Core.Vmix;
using EndoraReplay.Hardware.Atem;
using EndoraReplay.Tester.Rig;

namespace EndoraReplay.Tester.Tests;

/// <summary>
/// Endora Replay's own ATEM service (with its real LibAtem network backend), vMix client and vMix replay automation,
/// wired the way the app wires them, pointed at the tester's mocks over real sockets.
/// </summary>
internal sealed class EndoraStack : IAsyncDisposable
{
    private EndoraStack(DiagnosticsService diag, AtemSwitcherService atem, VmixClient vmix, VmixBridge bridge, AppSettings settings)
    {
        Diagnostics = diag;
        Atem = atem;
        Vmix = vmix;
        Bridge = bridge;
        Settings = settings;
    }

    public DiagnosticsService Diagnostics { get; }
    public AtemSwitcherService Atem { get; }
    public VmixClient Vmix { get; }
    public VmixBridge Bridge { get; }
    public AppSettings Settings { get; }

    public static AppSettings DefaultSettings(VmixStingerMode mode = VmixStingerMode.Keyed)
    {
        var s = new AppSettings { Engine = ReplayEngine.Vmix };
        s.Atem.Address = "127.0.0.1";
        s.Atem.Backend = AtemBackendKind.NetworkProtocol;
        s.Atem.ReplayInput = 6;
        s.Atem.ReconnectSeconds = 1;
        s.Vmix.Host = "127.0.0.1";
        s.Vmix.Mode = mode;
        s.Vmix.CutPointMs = 500;
        s.Vmix.StingerLengthMs = 1000;
        s.Vmix.ReconnectSeconds = 1;
        s.Scoreboard.Enabled = true;
        s.Scoreboard.Url = "https://example.com/overlay";
        s.Scoreboard.AtemInput = 7;
        s.Scoreboard.Keyer = ScoreboardKeyer.Dsk2;
        s.Scoreboard.HideDuringReplay = true;
        return s;
    }

    public static async Task<EndoraStack> StartAsync(TestRig rig, AppSettings settings)
    {
        settings.Vmix.Port = rig.Vmix.Port;
        var diag = new DiagnosticsService(null, () => 0);
        var atem = new AtemSwitcherService(_ => new LibAtemSwitcher(), diag);
        await atem.StartAsync(settings.Atem);
        var vmix = new VmixClient(diag);
        await vmix.StartAsync(settings.Vmix.Host, settings.Vmix.Port, settings.Vmix.ReconnectSeconds);
        var bridge = new VmixBridge(vmix, atem, () => settings, diag);
        // Same scoreboard hide/restore as VmixHost in the app.
        bool OnAir() => settings.Scoreboard.Keyer == ScoreboardKeyer.UpstreamKey1 ? atem.Snapshot.IsUpstreamKeyOnAir(1) : atem.Snapshot.IsDownstreamKeyOnAir(2);
        void SetScoreboard(bool on)
        {
            var sb = settings.Scoreboard;
            if (sb.Keyer == ScoreboardKeyer.UpstreamKey1)
            {
                if (on) atem.ConfigureUpstreamKeyAsync(1, sb.AtemInput, ScoreboardSettings.KeyClip, ScoreboardSettings.KeyGain).GetAwaiter().GetResult();
                atem.SetUpstreamKeyOnAirAsync(1, on).GetAwaiter().GetResult();
            }
            else
            {
                if (on) atem.ConfigureDownstreamKeyAsync(2, sb.AtemInput, ScoreboardSettings.KeyClip, ScoreboardSettings.KeyGain).GetAwaiter().GetResult();
                atem.SetDownstreamKeyOnAirAsync(2, on).GetAwaiter().GetResult();
            }
        }
        bridge.HideScoreboard = () =>
        {
            var sb = settings.Scoreboard;
            if (!(sb.Enabled && sb.HideDuringReplay && OnAir())) return false;
            SetScoreboard(false);
            return true;
        };
        bridge.ShowScoreboard = () => SetScoreboard(true);
        bridge.Start();
        return new EndoraStack(diag, atem, vmix, bridge, settings);
    }

    public async ValueTask DisposeAsync()
    {
        await Bridge.DisposeAsync();
        await Vmix.DisposeAsync();
        await Atem.DisposeAsync();
        await Diagnostics.DisposeAsync();
    }
}

internal static class Wait
{
    public static async Task<bool> For(Func<bool> condition, int timeoutMs = 5000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }
}
