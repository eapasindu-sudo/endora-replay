using EndoraReplay.Core.Config;

namespace EndoraReplay.Core.Vmix;

/// <summary>
/// Checks the project open in vMix against Endora's vMix settings: is vMix reachable, and are the replay and black
/// inputs there. Needs only vMix, so it can be run before the ATEM is connected.
/// </summary>
public static class VmixProjectCheck
{
    public static (string Text, bool Ok) Describe(VmixSnapshot s, VmixSettings v, string address, bool atemConnected)
    {
        if (!s.Connected)
            return ($"vMix is not connected at {address}. Is vMix open, and is its TCP API on (port {v.Port})? Save first if you changed the address.", false);

        var lines = new List<string> { $"vMix {s.Version} connected · {s.Inputs.Count} inputs in this project." };
        var ok = true;

        var replay = VmixProtocol.ResolveInput(v.ReplayInput, s.Inputs, "Replay");
        var replayInput = s.Inputs.FirstOrDefault(i => i.Number == replay);
        if (replayInput is null)
        {
            ok = false;
            lines.Add(string.IsNullOrWhiteSpace(v.ReplayInput)
                ? "Replay input: none found. Add a Replay input in vMix, or type its number or title."
                : $"Replay input: '{v.ReplayInput}' is not in this project.");
        }
        else
        {
            var warn = replayInput.Type.Equals("Replay", StringComparison.OrdinalIgnoreCase) ? "" : $" (type {replayInput.Type}, not Replay)";
            if (warn.Length > 0) ok = false;
            lines.Add($"Replay input: {replayInput.Number} {replayInput.Label}{(warn.Length > 0 ? warn : " ✓")}");
        }

        var black = VmixProtocol.ResolveInput(v.BlackInput, s.Inputs, "Colour");
        var blackInput = s.Inputs.FirstOrDefault(i => i.Number == black);
        if (blackInput is null)
        {
            if (v.Mode == VmixStingerMode.Keyed) ok = false;
            lines.Add(string.IsNullOrWhiteSpace(v.BlackInput)
                ? $"Black input: none found. Add a Colour input set to black{(v.Mode == VmixStingerMode.Keyed ? " (the keyed stinger needs it)" : "")}."
                : $"Black input: '{v.BlackInput}' is not in this project.");
        }
        else lines.Add($"Black input: {blackInput.Number} {blackInput.Label} ✓");

        if (v.Mode != VmixStingerMode.AtemOnly)
            lines.Add($"Stingers {v.TransitionIn} / {v.TransitionOut}: check they are set up in vMix's transition buttons (Endora cannot read them).");
        if (!atemConnected)
            lines.Add("The ATEM is not connected. For a full run without it, set ATEM Connection to SIMULATED (rehearsal).");
        return (string.Join("\n", lines), ok);
    }
}
