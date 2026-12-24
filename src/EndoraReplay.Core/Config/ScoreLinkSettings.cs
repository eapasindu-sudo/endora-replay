using System.Text.Json;
using EndoraReplay.Core.Model;

namespace EndoraReplay.Core.Config;

/// <summary>What the Endora Score laptop sends out of its HDMI output to the ATEM.</summary>
public enum ScoreOutputMode
{
    /// <summary>The score page on black. The ATEM luma key cuts the black away, so the score sits over Program.</summary>
    ScoreOnBlack,

    /// <summary>The playout's NDI feed, live, with the score page on top of it.</summary>
    NdiWithScore,

    /// <summary>The playout's NDI feed, live, without the score.</summary>
    NdiOnly,
}

/// <summary>How the NDI picture is sized on the HDMI output when its shape differs from the screen.</summary>
public enum ScoreVideoFit
{
    /// <summary>Fills the whole screen; a picture of another shape is cropped at the edges. No black bars.</summary>
    Fill,

    /// <summary>Whole picture visible, black bars where the shape differs.</summary>
    Fit,

    /// <summary>Fills the whole screen by stretching.</summary>
    Stretch,
}

/// <summary>Settings of the Endora Score laptop app (score web link + live NDI feed on one HDMI output into the ATEM).</summary>
public sealed class ScoreLinkSettings
{
    /// <summary>Web link of the score overlay page (the scoring service's "overlay" or "OBS" link).</summary>
    public string? ScoreUrl { get; set; }

    /// <summary>Page zoom in percent, for pages designed at another size than the output.</summary>
    public int ZoomPercent { get; set; } = 100;

    /// <summary>Windows display (the laptop's HDMI output) that goes to the ATEM, e.g. \\.\DISPLAY2.</summary>
    public string? OutputDisplay { get; set; }

    public ScoreOutputMode Mode { get; set; } = ScoreOutputMode.ScoreOnBlack;

    /// <summary>Full NDI name of the playout's output, e.g. "PLAYOUT-PC (Endora Replay)".</summary>
    public string? NdiSource { get; set; }

    /// <summary>Connect to the NDI source as soon as the app starts.</summary>
    public bool NdiAutoConnect { get; set; } = true;

    /// <summary>NDI picture sizing. Fill = full screen with no black bars.</summary>
    public ScoreVideoFit VideoFit { get; set; } = ScoreVideoFit.Fill;

    public ScoreAtemSettings Atem { get; set; } = new();

    public ScoreReplaySettings Replay { get; set; } = new();

    public UpdateSettings Updates { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = AppSettings.JsonOptions;

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EndoraScore");

    public static string DefaultSettingsPath => Path.Combine(DefaultFolder, "settings.json");

    public static ScoreLinkSettings Load(string path)
    {
        if (!File.Exists(path)) return new ScoreLinkSettings();
        try
        {
            return JsonSerializer.Deserialize<ScoreLinkSettings>(File.ReadAllText(path), JsonOptions) ?? new ScoreLinkSettings();
        }
        catch (JsonException)
        {
            // A damaged file must not stop the app on match day; start from defaults and keep the old file.
            File.Copy(path, path + ".bad", overwrite: true);
            return new ScoreLinkSettings();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Problems an operator must fix before the output is right, in plain words. Empty when ready.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (Mode != ScoreOutputMode.NdiOnly)
        {
            if (string.IsNullOrWhiteSpace(ScoreUrl)) problems.Add("Paste the score link.");
            else if (!IsWebLink(ScoreUrl)) problems.Add("The score link must start with http:// or https://.");
        }
        if (Mode != ScoreOutputMode.ScoreOnBlack && string.IsNullOrWhiteSpace(NdiSource)) problems.Add("Choose the playout NDI source.");
        if (string.IsNullOrWhiteSpace(OutputDisplay)) problems.Add("Choose the HDMI output that goes to the ATEM.");
        if (ZoomPercent is < 25 or > 400) problems.Add("Zoom must be between 25 and 400 %.");
        if (Atem.Enabled)
        {
            if (string.IsNullOrWhiteSpace(Atem.Address)) problems.Add("Enter the ATEM IP address.");
            if (Atem.LaptopInput is < 1 or > 40) problems.Add("The ATEM input of the laptop must be 1–40.");
            if (Replay.FollowAtem && Replay.AtemInput is < 1 or > 40) problems.Add("The ATEM replay input must be 1–40.");
        }
        return problems;
    }

    public static bool IsWebLink(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);
}

public sealed class ScoreAtemSettings
{
    /// <summary>Let the app control the ATEM key. Off = the operator keys the laptop input by hand on the ATEM.</summary>
    public bool Enabled { get; set; }

    public AtemBackendKind Backend { get; set; } = AtemBackendKind.NetworkProtocol;
    public string Address { get; set; } = "192.168.10.240";

    /// <summary>ATEM input the laptop's HDMI output is plugged into.</summary>
    public int LaptopInput { get; set; } = 7;

    public ScoreboardKeyer Keyer { get; set; } = ScoreboardKeyer.Dsk2;

    /// <summary>Put the score key on air when "Score only" is chosen, and take it off for the NDI modes.</summary>
    public bool AutoKey { get; set; } = true;
}

/// <summary>Who draws the replay look (score hidden + REPLAY badge).</summary>
public enum ScoreReplayLook
{
    /// <summary>The score website: the app tells it the replay is on air and its overlay hides the graphics and shows its own REPLAY roundel.</summary>
    ScoreSite,

    /// <summary>This app: it hides the score page and draws its own REPLAY badge. For score links that are not the Endora score site.</summary>
    App,
}

/// <summary>What the laptop output does while a replay is on air.</summary>
public sealed class ScoreReplaySettings
{
    /// <summary>ScoreSite by default, so there is only ever one REPLAY badge on air.</summary>
    public ScoreReplayLook Look { get; set; } = ScoreReplayLook.ScoreSite;

    /// <summary>Per-account replay key from the scorer panel ("Web version: vMix script"). Stored only in the laptop's settings file.</summary>
    public string? SiteKey { get; set; }

    /// <summary>Treat the replay as on air whenever the ATEM Program is <see cref="AtemInput"/> (needs ATEM control on).</summary>
    public bool FollowAtem { get; set; } = true;

    /// <summary>ATEM input of the replay (default 6, the vMix replay input in the Endora set-up; Endora Replay's own output is usually 8). May be the laptop's own input
    /// when the playout NDI feed shown by the laptop is the replay.</summary>
    public int AtemInput { get; set; } = 6;

    /// <summary>Hide the score page during the replay (only with <see cref="ScoreReplayLook.App"/>).</summary>
    public bool HideScore { get; set; } = true;

    /// <summary>Show the turning REPLAY badge at the bottom right during the replay (only with <see cref="ScoreReplayLook.App"/>).</summary>
    public bool ShowBadge { get; set; } = true;

    public string BadgeText { get; set; } = "REPLAY";
}

/// <summary>Decides when the laptop output is in replay look (score hidden, REPLAY badge).</summary>
public static class ScoreReplayPolicy
{
    /// <summary>
    /// True while a replay is on air: the operator pressed REPLAY, or ATEM control is on, the ATEM is connected and its
    /// Program is the replay input. A disconnected ATEM never counts as a replay, so the score cannot vanish by itself.
    /// </summary>
    public static bool ReplayOnAir(ScoreLinkSettings s, bool atemConnected, int? programInput, bool manualReplay) =>
        manualReplay || (s.Atem.Enabled && s.Replay.FollowAtem && atemConnected && programInput is { } p && p == s.Replay.AtemInput);
}

/// <summary>Decides whether the ATEM luma key of the laptop input may be on air.</summary>
public static class ScoreKeyPolicy
{
    /// <summary>
    /// The luma key keys everything bright on the laptop input. That is right only when the laptop shows the score on black:
    /// with the NDI picture underneath, the key would lay the bright parts of the playout picture over Program.
    /// </summary>
    public static bool KeyAllowed(ScoreOutputMode mode) => mode == ScoreOutputMode.ScoreOnBlack;

    /// <summary>
    /// The key state the app should set after the output mode changed, or null to leave it as it is.
    /// The key always comes off when the mode no longer allows it, even with automatic keying off.
    /// </summary>
    public static bool? KeyAfterModeChange(ScoreOutputMode mode, bool keyOnAir, bool autoKey)
    {
        if (!KeyAllowed(mode)) return keyOnAir ? false : null;
        if (autoKey && !keyOnAir) return true;
        return null;
    }
}
