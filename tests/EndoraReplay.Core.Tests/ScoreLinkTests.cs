using EndoraReplay.Core.Config;

namespace EndoraReplay.Core.Tests;

public class ScoreLinkTests
{
    [Theory]
    [InlineData(ScoreOutputMode.ScoreOnBlack, true)]
    [InlineData(ScoreOutputMode.NdiWithScore, false)]
    [InlineData(ScoreOutputMode.NdiOnly, false)]
    public void Luma_key_is_only_allowed_with_the_score_on_black(ScoreOutputMode mode, bool allowed) =>
        Assert.Equal(allowed, ScoreKeyPolicy.KeyAllowed(mode));

    [Theory]
    // NDI picture: the key must come off, with or without automatic keying.
    [InlineData(ScoreOutputMode.NdiWithScore, true, true, false)]
    [InlineData(ScoreOutputMode.NdiOnly, true, false, false)]
    [InlineData(ScoreOutputMode.NdiOnly, false, true, null)]
    // Score on black: automatic keying puts it on; manual leaves it to the operator.
    [InlineData(ScoreOutputMode.ScoreOnBlack, false, true, true)]
    [InlineData(ScoreOutputMode.ScoreOnBlack, false, false, null)]
    [InlineData(ScoreOutputMode.ScoreOnBlack, true, true, null)]
    public void Key_follows_the_output_mode(ScoreOutputMode mode, bool keyOnAir, bool autoKey, bool? expected) =>
        Assert.Equal(expected, ScoreKeyPolicy.KeyAfterModeChange(mode, keyOnAir, autoKey));

    [Fact]
    public void Settings_round_trip_and_a_damaged_file_falls_back_to_defaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), "endora-score-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            var s = new ScoreLinkSettings
            {
                ScoreUrl = "https://example.com/overlay/123", ZoomPercent = 150, OutputDisplay = @"\\.\DISPLAY2",
                Mode = ScoreOutputMode.NdiWithScore, NdiSource = "PLAYOUT (Endora Replay)",
                Atem = { Enabled = true, Address = "192.168.1.50", LaptopInput = 6, Keyer = ScoreboardKeyer.UpstreamKey1, AutoKey = false },
            };
            s.Save(path);
            var back = ScoreLinkSettings.Load(path);
            Assert.Equal(s.ScoreUrl, back.ScoreUrl);
            Assert.Equal(150, back.ZoomPercent);
            Assert.Equal(ScoreOutputMode.NdiWithScore, back.Mode);
            Assert.Equal("PLAYOUT (Endora Replay)", back.NdiSource);
            Assert.Equal(6, back.Atem.LaptopInput);
            Assert.Equal(ScoreboardKeyer.UpstreamKey1, back.Atem.Keyer);
            Assert.False(back.Atem.AutoKey);
            Assert.Empty(back.Validate());

            File.WriteAllText(path, "{ not json");
            var fallback = ScoreLinkSettings.Load(path);
            Assert.Equal(ScoreOutputMode.ScoreOnBlack, fallback.Mode);
            Assert.True(File.Exists(path + ".bad"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Validation_names_what_is_missing_for_the_chosen_mode()
    {
        var s = new ScoreLinkSettings { Mode = ScoreOutputMode.ScoreOnBlack, ScoreUrl = "score.example.com" };
        var problems = s.Validate();
        Assert.Contains(problems, p => p.Contains("http"));
        Assert.Contains(problems, p => p.Contains("HDMI"));
        Assert.DoesNotContain(problems, p => p.Contains("NDI"));

        s.Mode = ScoreOutputMode.NdiOnly;
        Assert.Contains(s.Validate(), p => p.Contains("NDI"));
        Assert.DoesNotContain(s.Validate(), p => p.Contains("score link"));
    }
}

public class ScoreReplayTests
{
    private static ScoreLinkSettings Settings(bool atem = true, bool follow = true) =>
        new() { Atem = { Enabled = atem }, Replay = { FollowAtem = follow, AtemInput = 8 } };

    [Theory]
    [InlineData(true, true, true, 8, false, true)]   // Program on the replay input
    [InlineData(true, true, true, 1, false, false)]  // Program on a camera
    [InlineData(true, true, false, 8, false, false)] // ATEM disconnected: never hide the score by itself
    [InlineData(false, true, true, 8, false, false)] // ATEM control off
    [InlineData(true, false, true, 8, false, false)] // following the ATEM switched off
    [InlineData(false, false, false, null, true, true)] // operator pressed REPLAY
    public void Replay_look_follows_the_atem_program_or_the_operator(bool atem, bool follow, bool connected, int? program, bool manual, bool expected) =>
        Assert.Equal(expected, ScoreReplayPolicy.ReplayOnAir(Settings(atem, follow), connected, program, manual));

    [Fact]
    public void Defaults_hide_the_score_show_the_badge_and_fill_the_screen()
    {
        var s = new ScoreLinkSettings();
        Assert.True(s.Replay.HideScore);
        Assert.True(s.Replay.ShowBadge);
        Assert.Equal(6, s.Replay.AtemInput);
        Assert.Equal(ScoreVideoFit.Fill, s.VideoFit);
    }
}

public class ScoreSiteReplayTests
{
    [Fact]
    public void Builds_the_replay_endpoint_from_the_overlay_link()
    {
        var (url, problem) = ScoreSiteReplayClient.BuildUrl("https://score.example.com/overlay/endora_admin?replay=1", "k 1&2", true);
        Assert.Null(problem);
        Assert.Equal("https://score.example.com/api/replay/endora_admin?key=k%201%262&on=1", url!.AbsoluteUri);
        Assert.EndsWith("on=0", ScoreSiteReplayClient.BuildUrl("https://score.example.com/overlay/endora_admin", "k", false).Url!.Query);
    }

    [Theory]
    [InlineData("https://score.example.com/scoreboard", "k")]
    [InlineData("https://score.example.com/overlay/", "k")]
    [InlineData("not a link", "k")]
    [InlineData("https://score.example.com/overlay/endora_admin", "")]
    public void Explains_why_it_cannot_tell_the_site(string link, string key)
    {
        var (url, problem) = ScoreSiteReplayClient.BuildUrl(link, key, true);
        Assert.Null(url);
        Assert.False(string.IsNullOrWhiteSpace(problem));
    }

    [Fact]
    public void Sends_nothing_at_start_then_on_changes_and_heartbeats_while_on_air()
    {
        var c = new ScoreSiteReplayClient(new HttpClient());
        var t = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(c.Due(false, t));
        Assert.True(c.Due(true, t));
    }

    [Fact]
    public void Default_replay_look_is_the_score_site_so_there_is_one_badge()
    {
        Assert.Equal(ScoreReplayLook.ScoreSite, new ScoreLinkSettings().Replay.Look);
    }
}
