using EndoraReplay.Core.Model;
using EndoraReplay.Hardware.Atem;
using EndoraReplay.Tester.Atem;
using EndoraReplay.Tester.Rig;

namespace EndoraReplay.Tester.Tests;

/// <summary>ATEM tests all use UDP 9910 (LibAtem's client has no port setting), so they never run in parallel.</summary>
[CollectionDefinition("Atem port", DisableParallelization = true)]
public sealed class AtemPortCollection;

[Collection("Atem port")]
public class MockAtemTests
{
    private static async Task<(AtemMockSwitcher Switcher, AtemMockServer Server)> StartMock()
    {
        var sw = new AtemMockSwitcher();
        var server = new AtemMockServer(sw);
        server.Start(AtemMockServer.DefaultPort);
        await Task.Yield();
        return (sw, server);
    }

    [Fact]
    public async Task Endora_LibAtem_backend_connects_and_reads_the_state()
    {
        var (sw, server) = await StartMock();
        await using var _ = server;
        await using var endora = new LibAtemSwitcher();
        await endora.ConnectAsync("127.0.0.1", 1, CancellationToken.None);

        Assert.True(await Wait.For(() => endora.Snapshot is { Connected: true, ProgramInput: 1, PreviewInput: 2 }));
        var s = endora.Snapshot;
        Assert.Equal(AtemMockSwitcher.ModelName, s.ModelName);
        Assert.Equal("HDMI 6", s.InputNames![6]);
        Assert.Contains(1, s.ProgramTally!);
        Assert.Contains(2, s.PreviewTally!);
        Assert.Single(server.Clients);
    }

    [Fact]
    public async Task Preview_and_cut_from_Endora_switch_the_mock_and_come_back_as_state()
    {
        var (sw, server) = await StartMock();
        await using var _ = server;
        await using var endora = new LibAtemSwitcher();
        await endora.ConnectAsync("127.0.0.1", 1, CancellationToken.None);
        Assert.True(await Wait.For(() => endora.Snapshot.ProgramInput == 1));

        // Endora always sends Preview then CUT back to back; the mock must apply them in order.
        await endora.SetPreviewInputAsync(6);
        await endora.PerformCutAsync();

        Assert.True(await Wait.For(() => sw.Snapshot.Program == 6));
        Assert.Equal(1, sw.Snapshot.Preview);
        Assert.True(await Wait.For(() => endora.Snapshot.ProgramInput == 6 && endora.Snapshot.PreviewInput == 1));
        Assert.Contains(6, endora.Snapshot.ProgramTally!);
    }

    [Fact]
    public async Task Auto_mix_runs_for_the_rate_and_reports_the_transition()
    {
        var (sw, server) = await StartMock();
        await using var _ = server;
        await using var endora = new LibAtemSwitcher();
        await endora.ConnectAsync("127.0.0.1", 1, CancellationToken.None);
        Assert.True(await Wait.For(() => endora.Snapshot.Connected));

        var sawTransition = false;
        endora.StateChanged += s => sawTransition |= s.InTransition;
        await endora.SetPreviewInputAsync(3);
        await endora.SetNextTransitionStyleAsync(AtemTransitionStyle.Mix);
        var t0 = Environment.TickCount64;
        await endora.PerformAutoTransitionAsync();

        Assert.True(await Wait.For(() => endora.Snapshot.ProgramInput == 3 && !endora.Snapshot.InTransition));
        var took = Environment.TickCount64 - t0;
        Assert.True(sawTransition);
        Assert.InRange(took, 400, 1500); // 25 frames at 50p = 500 ms
    }

    [Fact]
    public async Task Downstream_and_upstream_luma_keys_from_Endora()
    {
        var (sw, server) = await StartMock();
        await using var _ = server;
        await using var endora = new LibAtemSwitcher();
        await endora.ConnectAsync("127.0.0.1", 1, CancellationToken.None);
        Assert.True(await Wait.For(() => endora.Snapshot.Connected));

        await endora.ConfigureDownstreamKeyAsync(1, 6, 3, 100);
        await endora.SetDownstreamKeyOnAirAsync(1, true);
        await endora.ConfigureUpstreamKeyAsync(1, 7, 3, 100);
        await endora.SetUpstreamKeyOnAirAsync(1, true);

        Assert.True(await Wait.For(() => sw.Snapshot.IsDskOnAir(1) && sw.Snapshot.IsUskOnAir(1)));
        var s = sw.Snapshot;
        Assert.Equal((6, 6, 3.0, 100.0), (s.Dsks[0].Fill, s.Dsks[0].Cut, s.Dsks[0].Clip, s.Dsks[0].Gain));
        Assert.Equal((7, 7), (s.Usks[0].Fill, s.Usks[0].Cut));
        Assert.True(await Wait.For(() => endora.Snapshot.IsDownstreamKeyOnAir(1) && endora.Snapshot.IsUpstreamKeyOnAir(1)));
        Assert.Contains(6, endora.Snapshot.ProgramTally!);

        await endora.SetDownstreamKeyOnAirAsync(1, false);
        Assert.True(await Wait.For(() => !endora.Snapshot.IsDownstreamKeyOnAir(1)));
    }

    [Fact]
    public async Task Panel_cut_on_the_mock_reaches_Endora()
    {
        var (sw, server) = await StartMock();
        await using var _ = server;
        await using var endora = new LibAtemSwitcher();
        await endora.ConnectAsync("127.0.0.1", 1, CancellationToken.None);
        Assert.True(await Wait.For(() => endora.Snapshot.Connected));

        sw.SetProgram(4);
        Assert.True(await Wait.For(() => endora.Snapshot.ProgramInput == 4));
    }

    [Fact]
    public async Task Endora_notices_a_dropped_ATEM_and_reconnects()
    {
        var (sw, server) = await StartMock();
        await using var _ = server;
        await using var diag = new Core.Services.DiagnosticsService(null, () => 0);
        await using var atem = new Core.Services.AtemSwitcherService(_ => new LibAtemSwitcher(), diag);
        await atem.StartAsync(new Core.Config.AtemSettings { Address = "127.0.0.1", ReconnectSeconds = 1 });
        Assert.True(await Wait.For(() => atem.IsConnected && server.Clients.Count == 1));

        server.DropAllClients();
        Assert.True(await Wait.For(() => server.Clients.Count == 1, 15000));
        Assert.True(await Wait.For(() => atem.IsConnected));
        sw.SetProgram(5);
        Assert.True(await Wait.For(() => atem.Snapshot.ProgramInput == 5));
    }
}
