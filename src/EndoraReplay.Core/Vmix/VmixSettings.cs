using EndoraReplay.Core.Config;
using EndoraReplay.Core.Model;

namespace EndoraReplay.Core.Vmix;

/// <summary>How Endora takes the ATEM onto or off the vMix input.</summary>
public enum VmixTransition
{
    /// <summary>ATEM CUT.</summary>
    Cut,

    /// <summary>ATEM AUTO with <see cref="VmixSettings.MixStyle"/>.</summary>
    Mix,

    /// <summary>
    /// The stinger plays in vMix on the same output that carries the replay. Endora keys that ATEM input over Program
    /// with a downstream luma key (so the stinger shows over the live camera) and cuts the ATEM at the cover point.
    /// The stinger must be on a black background.
    /// </summary>
    VmixStinger,
}

/// <summary>What in vMix starts the automatic replay cycle.</summary>
public enum VmixTrigger
{
    /// <summary>The replay input starts playing in vMix. Endora also switches the vMix output.</summary>
    ReplayPlays,

    /// <summary>The vMix operator puts the replay input on the vMix output. Endora does not switch vMix.</summary>
    ReplayOnVmixOutput,
}

public enum VmixReturnTo
{
    /// <summary>The input that was on ATEM Program before the replay.</summary>
    PreviousProgram,

    /// <summary>Always <see cref="VmixSettings.ReturnInput"/>.</summary>
    FixedInput,
}

public enum VmixDisconnectAction
{
    /// <summary>Stay on the current picture and alert the operator.</summary>
    StayAndAlert,

    /// <summary>Go back to live straight away.</summary>
    BackToLive,
}

public sealed class VmixSettings
{
    /// <summary>vMix replay mode on: the operator screen shows the vMix flow and vMix drives the ATEM.</summary>
    public bool Enabled { get; set; }

    /// <summary>Address of the PC running vMix.</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>vMix TCP API port (fixed at 8099 in vMix).</summary>
    public int Port { get; set; } = 8099;

    /// <summary>The vMix replay input: its number, title or key.</summary>
    public string ReplayInput { get; set; } = "Replay";

    /// <summary>vMix input shown on the vMix output between replays, e.g. a black Colour input. Needed for the vMix stinger.</summary>
    public string? BlackInput { get; set; } = "Black";

    public VmixTrigger Trigger { get; set; } = VmixTrigger.ReplayPlays;

    /// <summary>Automatic cycle on. Off: only the manual buttons switch the ATEM.</summary>
    public bool Auto { get; set; } = true;

    /// <summary>ATEM input that the vMix output is plugged into.</summary>
    public int AtemInput { get; set; } = 5;

    public VmixTransition TransitionIn { get; set; } = VmixTransition.VmixStinger;
    public VmixTransition TransitionOut { get; set; } = VmixTransition.VmixStinger;

    /// <summary>ATEM transition style used by <see cref="VmixTransition.Mix"/>.</summary>
    public AtemTransitionStyle MixStyle { get; set; } = AtemTransitionStyle.Mix;

    /// <summary>Time Endora allows for an ATEM AUTO to finish before it changes the vMix output under it.</summary>
    public int MixDurationMs { get; set; } = 1000;

    /// <summary>vMix stinger slot (Stinger1..Stinger8) that holds the stinger video.</summary>
    public int StingerNumber { get; set; } = 1;

    /// <summary>From the start of the stinger to the frame where it fully covers the picture. The ATEM cuts here.</summary>
    public int StingerCoverMs { get; set; } = 500;

    /// <summary>Full length of the stinger. The ATEM key comes off after this.</summary>
    public int StingerDurationMs { get; set; } = 1200;

    /// <summary>ATEM downstream keyer used for the stinger. DSK 2 is normally the scoreboard.</summary>
    public int StingerKeyer { get; set; } = 1;

    /// <summary>
    /// vMix output delay: time from sending a command to vMix until its picture reaches the ATEM.
    /// Endora waits this long before keying or cutting the ATEM.
    /// </summary>
    public int VmixDelayMs { get; set; } = 80;

    public VmixReturnTo ReturnTo { get; set; } = VmixReturnTo.PreviousProgram;

    /// <summary>Fallback (and fixed) return input.</summary>
    public int ReturnInput { get; set; } = 1;

    /// <summary>The replay must stay stopped this long before Endora goes back to live (ignores a quick pause).</summary>
    public int StopHoldMs { get; set; } = 300;

    /// <summary>Back to live if vMix never stops the replay. 0 = no limit.</summary>
    public int MaxReplaySeconds { get; set; } = 30;

    public VmixDisconnectAction OnDisconnect { get; set; } = VmixDisconnectAction.StayAndAlert;

    /// <summary>Delay before the scoreboard comes back after the replay.</summary>
    public int ScoreboardBackDelayMs { get; set; } = 500;

    /// <summary>How often Endora reads the full vMix state, as a back-up to the live events.</summary>
    public int PollMs { get; set; } = 500;

    /// <summary>Optional capture source (1-8) showing the vMix output, for the vMix monitor on the operator screen.</summary>
    public int? PreviewSourceId { get; set; }

    public IReadOnlyList<string> Validate(AppSettings all)
    {
        var p = new List<string>();
        if (!Enabled) return p;
        if (string.IsNullOrWhiteSpace(Host)) p.Add("vMix PC address is empty.");
        if (Port is < 1 or > 65535) p.Add("vMix port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(ReplayInput)) p.Add("vMix replay input is not set.");
        if (AtemInput is < 1 or > 40) p.Add("ATEM input for vMix must be between 1 and 40.");
        if (ReturnInput is < 1 or > 40) p.Add("Return input must be between 1 and 40.");
        if (ReturnInput == AtemInput) p.Add("Return input cannot be the vMix input.");
        if (all.Scoreboard.Enabled && all.Scoreboard.AtemInput == AtemInput) p.Add("Scoreboard and vMix cannot use the same ATEM input.");
        if (StingerNumber is < 1 or > 8) p.Add("vMix stinger must be 1-8.");
        if (StingerKeyer is < 1 or > 2) p.Add("Stinger keyer must be DSK 1 or DSK 2.");
        var usesStinger = TransitionIn == VmixTransition.VmixStinger || TransitionOut == VmixTransition.VmixStinger;
        if (usesStinger)
        {
            if (string.IsNullOrWhiteSpace(BlackInput)) p.Add("The vMix stinger needs a black input in vMix to show between replays.");
            if (StingerCoverMs < 0 || StingerDurationMs <= StingerCoverMs) p.Add("Stinger length must be longer than its cover point.");
            if (all.Scoreboard.Enabled && all.Scoreboard.Keyer == ScoreboardKeyer.Dsk2 && StingerKeyer == 2)
                p.Add("The stinger and the scoreboard cannot both use DSK 2.");
        }
        if (VmixDelayMs is < 0 or > 2000) p.Add("vMix delay must be 0-2000 ms.");
        if (PollMs is < 100 or > 5000) p.Add("vMix poll interval must be 100-5000 ms.");
        return p;
    }
}
