using EndoraReplay.Core.Config;
using EndoraReplay.Core.Services;
using EndoraReplay.Core.Vmix;
using EndoraReplay.Tester.Rig;
using EndoraReplay.Tester.Video;
using EndoraReplay.Tester.Vmix;
using Xunit.Abstractions;

namespace EndoraReplay.Tester.Tests;

public class MockVmixTests
{
    [Fact]
    public async Task Endora_vMix_client_reads_inputs_tally_and_playing()
    {
        await using var vmix = new VmixMock();
        vmix.Start(0, System.Net.IPAddress.Loopback);
        await using var diag = new DiagnosticsService(null, () => 0);
        await using var client = new VmixClient(diag);
        await client.StartAsync("127.0.0.1", vmix.Port, 1);

        Assert.True(await Wait.For(() => client.Snapshot.Connected));
        var s = client.Snapshot;
        Assert.Equal(VmixMock.Version, s.Version);
        Assert.Equal(VmixMock.ReplayInput, VmixProtocol.ResolveInput("", s.Inputs, "Replay"));
        Assert.Equal(VmixMock.BlackInput, VmixProtocol.ResolveInput("", s.Inputs, "Colour"));
        Assert.True(await Wait.For(() => client.Snapshot.OnProgram(VmixMock.BlackInput)));

        vmix.PressPlay();
        Assert.True(await Wait.For(() => client.Snapshot.Playing.Contains(VmixMock.ReplayInput)));
        Assert.True(await client.IsInputRunningAsync(VmixMock.ReplayInput));
        vmix.PressPause();
        Assert.True(await Wait.For(() => !client.Snapshot.Playing.Contains(VmixMock.ReplayInput)));
    }

    [Fact]
    public async Task Stinger_swaps_Program_at_the_transition_point()
    {
        await using var vmix = new VmixMock { StingerLengthMs = 400, StingerCutPointMs = 200 };
        vmix.Start(0, System.Net.IPAddress.Loopback);
        await using var diag = new DiagnosticsService(null, () => 0);
        await using var client = new VmixClient(diag);
        await client.StartAsync("127.0.0.1", vmix.Port, 1);
        Assert.True(await Wait.For(() => client.Snapshot.Connected));

        var t0 = Environment.TickCount64;
        Assert.Null(await client.FunctionAsync("Stinger1", "Input=2"));
        Assert.True(await Wait.For(() => client.Snapshot.OnProgram(2)));
        Assert.InRange(Environment.TickCount64 - t0, 150, 600);
        Assert.Equal("Stinger1 Input=2", vmix.Calls[^1].ToString());
        Assert.NotNull(await client.FunctionAsync("CutDirect", "Input=99"));
    }
}

[Collection("Atem port")]
public class FullSystemTests(ITestOutputHelper output)
{
    private static TesterSettings RigSettings() => new() { VmixPort = 0, FramesPerSecond = 10, CameraLinks = ["", "", "", "", ""] };

    private async Task<(TestRig Rig, SystemCheck Check, bool Passed)> Run(AppSettings endoraSettings, bool render = false, bool reconnect = false, TesterSettings? rigSettings = null)
    {
        var rig = new TestRig(rigSettings ?? RigSettings());
        rig.Start(render);
        await using var endora = await EndoraStack.StartAsync(rig, endoraSettings);
        var check = new SystemCheck(rig) { IncludeReconnect = reconnect, OnAirMs = 1500 };
        var passed = await check.RunAsync();
        output.WriteLine(check.Report());
        return (rig, check, passed);
    }

    private static CheckStep Step(SystemCheck c, string startsWith) => c.Steps.First(s => s.Title.StartsWith(startsWith, StringComparison.Ordinal));

    [Fact]
    public async Task Keyed_stinger_replay_passes_the_full_check_with_pictures_and_reconnects()
    {
        var (rig, check, passed) = await Run(EndoraStack.DefaultSettings(VmixStingerMode.Keyed), render: true, reconnect: true);
        await using var _ = rig;
        Assert.True(passed, check.Report());
        Assert.Equal(CheckResult.Pass, Step(check, "Stinger into").Result);
        Assert.Equal(CheckResult.Pass, Step(check, "Keyed stinger").Result);
        Assert.Equal(CheckResult.Pass, Step(check, "Scoreboard hidden").Result);
        Assert.Equal(CheckResult.Pass, Step(check, "Scoreboard back").Result);
        Assert.Equal(CheckResult.Pass, Step(check, "No black frames on Program going to").Result);
        Assert.Equal(CheckResult.Pass, Step(check, "Endora reconnects after the ATEM").Result);
        Assert.Equal(CheckResult.Pass, Step(check, "Endora reconnects after vMix").Result);
    }

    [Fact]
    public async Task Cover_cut_mode_passes()
    {
        var (rig, check, passed) = await Run(EndoraStack.DefaultSettings(VmixStingerMode.CoverCut));
        await using var _ = rig;
        Assert.True(passed, check.Report());
        Assert.Equal(CheckResult.Skipped, Step(check, "Keyed stinger").Result);
    }

    [Theory]
    [InlineData(VmixStingerMode.CoverCut)]
    [InlineData(VmixStingerMode.AtemOnly)]
    [InlineData(VmixStingerMode.Keyed)]
    public async Task A_slow_ATEM_reply_is_not_taken_for_an_operator_cutting_away(VmixStingerMode mode)
    {
        var rig = new TestRig(RigSettings());
        rig.AtemServer.LatencyMs = 120;
        rig.Start(render: false);
        await using var _ = rig;
        await using var endora = await EndoraStack.StartAsync(rig, EndoraStack.DefaultSettings(mode));
        var check = new SystemCheck(rig) { IncludeReconnect = false, OnAirMs = 1500 };
        var passed = await check.RunAsync();
        output.WriteLine(check.Report());
        Assert.True(passed, check.Report());
    }

    [Fact]
    public async Task Atem_only_mode_passes()
    {
        var (rig, check, passed) = await Run(EndoraStack.DefaultSettings(VmixStingerMode.AtemOnly));
        await using var _ = rig;
        Assert.True(passed, check.Report());
    }

    [Fact]
    public async Task Wrong_ATEM_input_in_Endora_is_reported()
    {
        var settings = EndoraStack.DefaultSettings();
        settings.Atem.ReplayInput = 8;
        var (rig, check, passed) = await Run(settings);
        await using var _ = rig;
        Assert.False(passed);
        var step = Step(check, "Replay plays in vMix");
        Assert.Equal(CheckResult.Fail, step.Result);
        Assert.Contains("input 8", step.Detail);
    }

    [Fact]
    public async Task Cut_point_that_does_not_match_the_stinger_is_reported()
    {
        var settings = EndoraStack.DefaultSettings();
        settings.Vmix.CutPointMs = 900;
        var (rig, check, passed) = await Run(settings);
        await using var _ = rig;
        Assert.False(passed);
        Assert.Equal(CheckResult.Fail, Step(check, "Stinger into").Result);
        Assert.Contains("ATEM cut after", Step(check, "Stinger into").Detail);
    }

    [Fact]
    public async Task Scoreboard_left_on_is_a_warning()
    {
        var settings = EndoraStack.DefaultSettings();
        settings.Scoreboard.HideDuringReplay = false;
        var (rig, check, _) = await Run(settings);
        await using var r = rig;
        Assert.Equal(CheckResult.Warn, Step(check, "Scoreboard hidden").Result);
    }

    [Fact]
    public async Task Scoreboard_on_upstream_key_1_is_hidden_and_restored()
    {
        var settings = EndoraStack.DefaultSettings();
        settings.Scoreboard.Keyer = ScoreboardKeyer.UpstreamKey1;
        var rigSettings = RigSettings();
        rigSettings.ScoreboardKeyer = ScoreboardKeyerChoice.UpstreamKey1;
        var (rig, check, passed) = await Run(settings, rigSettings: rigSettings);
        await using var _ = rig;
        Assert.True(passed, check.Report());
        Assert.Equal(CheckResult.Pass, Step(check, "Scoreboard hidden").Result);
    }

    [Fact]
    public async Task No_Endora_fails_the_connection_step_quickly()
    {
        await using var rig = new TestRig(RigSettings());
        rig.Start(render: false);
        var check = new SystemCheck(rig) { ConnectTimeoutMs = 500 };
        Assert.False(await check.RunAsync());
        Assert.Equal(CheckResult.Fail, check.Steps[0].Result);
        Assert.All(check.Steps.Skip(1), s => Assert.Equal(CheckResult.Skipped, s.Result));
    }
}

public class PictureTests
{
    [Fact]
    public void Stinger_covers_the_whole_picture_at_the_transition_point_and_is_keyable()
    {
        var f = new Frame();
        Painter.Fill(f, 0xFF000000);
        VmixOutputSource.DrawStinger(f, 500, 1000, 500);
        var table = Compositor.LumaKeyTable(3, 100, false);
        Assert.All(f.Pixels, p => Assert.Equal(256, table[Frame.Luma(p)]));

        Painter.Fill(f, 0xFF000000);
        VmixOutputSource.DrawStinger(f, 0, 1000, 500);
        Assert.All(f.Pixels, p => Assert.Equal(0u, p & 0xFFFFFF));
        Painter.Fill(f, 0xFF000000);
        VmixOutputSource.DrawStinger(f, 1000, 1000, 500);
        Assert.All(f.Pixels, p => Assert.Equal(0u, p & 0xFFFFFF));
    }

    [Fact]
    public void Hard_luma_key_keys_out_black_only()
    {
        var t = Compositor.LumaKeyTable(3, 100, false);
        Assert.Equal(0, t[0]);
        Assert.Equal(0, t[7]);
        Assert.Equal(256, t[12]);
        Assert.Equal(256, t[255]);
    }

    [Fact]
    public void Scoreboard_bar_survives_the_key_and_its_background_does_not()
    {
        var f = new Frame();
        new ScoreboardSource(new ScoreState { AutoScore = false }).Render(f, 0);
        var t = Compositor.LumaKeyTable(3, 100, false);
        Assert.Equal(0, t[Frame.Luma(f.Pixels[0])]);
        Assert.Contains(f.Pixels, p => t[Frame.Luma(p)] == 256);
    }

    [Fact]
    public async Task Rig_draws_program_with_the_dsk_keyed_over_it()
    {
        await using var rig = new TestRig(new TesterSettings { ScoreboardOnAtStart = false, CameraLinks = ["", "", "", "", ""] });
        rig.Switcher.SetProgram(1);
        rig.RenderOnce();
        var before = new uint[960 * 540];
        rig.CopyLatest(RigPicture.Program, before);
        var bar = new uint[960 * 540];
        rig.CopyLatest(RigPicture.Input7, bar);
        var barPixel = Array.FindIndex(bar, p => Frame.Luma(p) > 40);
        Assert.True(barPixel >= 0);

        rig.ScoreboardKey(true);
        rig.RenderOnce();
        var after = new uint[960 * 540];
        rig.CopyLatest(RigPicture.Program, after);
        rig.CopyLatest(RigPicture.Input7, bar);
        Assert.Equal(bar[barPixel], after[barPixel]);
        var mv = new uint[1920 * 1080];
        rig.CopyLatest(RigPicture.Multiview, mv);
        Assert.Contains(mv, p => p == Frame.Rgb(230, 30, 30)); // a red tally border
    }
}

public class VideoLinkTests
{
    [Fact]
    public async Task A_video_file_link_plays_as_a_camera_and_in_the_vmix_camera_input()
    {
        var tools = new VideoTools(Path.Combine(Path.GetTempPath(), "tester-tools-none"));
        var ffmpeg = tools.Find("ffmpeg");
        if (ffmpeg is null) return; // FFmpeg not installed on this machine: nothing to test
        var file = Path.Combine(Path.GetTempPath(), $"tester-clip-{Guid.NewGuid():N}.mp4");
        var gen = System.Diagnostics.Process.Start(ffmpeg, $"-hide_banner -loglevel error -y -f lavfi -i testsrc=size=640x360:rate=25 -t 2 -pix_fmt yuv420p \"{file}\"");
        await gen.WaitForExitAsync();
        Assert.True(File.Exists(file));
        try
        {
            using var player = new VideoLinkPlayer(file, tools);
            Assert.True(await Wait.For(() => player.FramesReceived > 30, 10000), player.Status);
            var f = new Frame();
            Assert.True(player.CopyLatest(f));
            Assert.True(f.MeanLuma() > 20);
            // A 2 s file keeps playing: it loops.
            Assert.True(await Wait.For(() => player.FramesReceived > 80, 10000), player.Status);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=2w7IJfXoLqs", true)]
    [InlineData("https://youtu.be/2w7IJfXoLqs", true)]
    [InlineData("https://cdn.example.com/live/match.m3u8", false)]
    [InlineData("rtmp://192.168.1.5/live/cam1", false)]
    [InlineData(@"C:\Videos\match.mp4", false)]
    public void Page_links_go_through_yt_dlp(string link, bool page) => Assert.Equal(page, VideoLinkPlayer.IsPageLink(link));

    [Fact]
    public void Defaults_have_the_four_match_links()
    {
        var s = new TesterSettings();
        Assert.Equal(5, s.CameraLinks.Count);
        Assert.All(s.CameraLinks.Take(4), l => Assert.StartsWith("https://www.youtube.com/watch?v=", l));
        Assert.Equal("", s.CameraLinks[4]); // the drone: drawn until a link is pasted
        Assert.Equal(("5", InputSourceKind.Camera), (s.Inputs[7].Detail, s.Inputs[7].Kind));
    }
}
