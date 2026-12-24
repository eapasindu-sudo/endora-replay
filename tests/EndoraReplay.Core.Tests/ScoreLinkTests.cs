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
