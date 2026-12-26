using EndoraReplay.Core.Config;
using EndoraReplay.Core.Vmix;
using Xunit;

namespace EndoraReplay.Core.Tests;

public class VmixProjectCheckTests
{
    private static VmixSnapshot Snap(params VmixInput[] inputs) =>
        new(true, "28.0", new HashSet<int>(), new HashSet<int>(), new HashSet<int>(), inputs);

    [Fact]
    public void Not_connected_says_so()
    {
        var (text, ok) = VmixProjectCheck.Describe(VmixSnapshot.Disconnected, new VmixSettings(), "127.0.0.1:8099", false);
        Assert.False(ok);
        Assert.Contains("not connected", text);
    }

    [Fact]
    public void Finds_default_replay_and_black_inputs()
    {
        var s = Snap(new VmixInput(1, "a", "Capture", "Cam 1", "", ""), new VmixInput(2, "b", "Replay", "Replay", "", ""), new VmixInput(3, "c", "Colour", "Black", "", ""));
        var (text, ok) = VmixProjectCheck.Describe(s, new VmixSettings(), "x", true);
        Assert.True(ok);
        Assert.Contains("Replay input: 2 Replay ✓", text);
        Assert.Contains("Black input: 3 Black ✓", text);
        Assert.DoesNotContain("ATEM is not connected", text);
    }

    [Fact]
    public void Missing_replay_input_fails_and_atem_hint_shows()
    {
        var s = Snap(new VmixInput(1, "a", "Capture", "Cam 1", "", ""));
        var (text, ok) = VmixProjectCheck.Describe(s, new VmixSettings(), "x", false);
        Assert.False(ok);
        Assert.Contains("Replay input: none found", text);
        Assert.Contains("SIMULATED", text);
    }
}
