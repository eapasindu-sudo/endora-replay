using System.Text.Json;
using System.Text.Json.Serialization;

namespace EndoraReplay.Tester.Rig;

/// <summary>What feeds an ATEM input of the mock.</summary>
public enum InputSourceKind
{
    Camera,
    Playout,
    ReplayPcVmix,
    ReplayPcScoreboard,
    Bars,
    Black,
    /// <summary>A display of this PC, captured (Windows only).</summary>
    DisplayCapture,
    /// <summary>A window of this PC found by its title, captured (Windows only).</summary>
    WindowCapture,
    /// <summary>An NDI source on the network, e.g. the real playout PC's NDI output (Windows, NDI Runtime).</summary>
    Ndi,
}

public sealed class InputRoute
{
    public InputSourceKind Kind { get; set; }
    /// <summary>Camera number for <see cref="InputSourceKind.Camera"/>; display device name or window title for captures; NDI source name.</summary>
    public string Detail { get; set; } = "";
    public string Name { get; set; } = "";
}

public enum ScoreboardKeyerChoice { Dsk2, UpstreamKey1 }

/// <summary>The tester's settings, saved as JSON next to its logs.</summary>
public sealed class TesterSettings
{
    public int AtemPort { get; set; } = 9910;
    public int VmixPort { get; set; } = 8099;

    /// <summary>ATEM input 1-8, in order.</summary>
    public List<InputRoute> Inputs { get; set; } = Defaults();

    /// <summary>ATEM input that carries the replay PC's vMix output (Endora: "ATEM input from vMix").</summary>
    public int ReplayAtemInput { get; set; } = 6;

    /// <summary>ATEM input that carries the scoreboard (Endora: Scoreboard → ATEM input).</summary>
    public int ScoreboardAtemInput { get; set; } = 7;

    public ScoreboardKeyerChoice ScoreboardKeyer { get; set; } = ScoreboardKeyerChoice.Dsk2;

    /// <summary>Put the scoreboard key on air when the tester starts, as the operator would.</summary>
    public bool ScoreboardOnAtStart { get; set; } = true;

    public int StingerLengthMs { get; set; } = 1000;
    public int StingerCutPointMs { get; set; } = 500;
    public double ReplayAutoStopSeconds { get; set; } = 8;

    /// <summary>Endora Replay's phone-remote address for the HTTP API step of the check (empty = skip that step).</summary>
    public string EndoraApiUrl { get; set; } = "http://127.0.0.1:8686";
    public string EndoraAccessCode { get; set; } = "";

    /// <summary>Allowed difference between the ATEM cut and the stinger's transition point.</summary>
    public int CutToleranceMs { get; set; } = 150;

    public int FramesPerSecond { get; set; } = 25;

    /// <summary>Cameras 1-4 on the ground and camera 5, the drone.</summary>
    public const int CameraCount = 5;

    /// <summary>
    /// Video links for cameras 1-5 (5 = drone) (YouTube links of cricket matches, video files or stream addresses). Each camera
    /// plays its link into its ATEM input and into the mock vMix's camera input. Empty = the drawn mock camera.
    /// </summary>
    public List<string> CameraLinks { get; set; } = DefaultCameraLinks();

    public static List<string> DefaultCameraLinks() =>
    [
        "https://www.youtube.com/watch?v=2w7IJfXoLqs",
        "https://www.youtube.com/watch?v=fx-Xi51MNqU",
        "https://www.youtube.com/watch?v=vp4yaXCYPIM",
        "https://www.youtube.com/watch?v=YSx35WMJq3w",
        "",
    ];

    /// <summary>Where FFmpeg and yt-dlp are kept (set by the app).</summary>
    [JsonIgnore]
    public string ToolsFolder { get; set; } = Path.Combine(Path.GetTempPath(), "EndoraReplayTester", "tools");

    public bool CheckForUpdates { get; set; } = true;
    public string UpdateRepositoryUrl { get; set; } = "https://github.com/eapasindu-sudo/endora-replay";

    public static List<InputRoute> Defaults() =>
    [
        new() { Kind = InputSourceKind.Camera, Detail = "1", Name = "Cam 1" },
        new() { Kind = InputSourceKind.Camera, Detail = "2", Name = "Cam 2" },
        new() { Kind = InputSourceKind.Camera, Detail = "3", Name = "Cam 3" },
        new() { Kind = InputSourceKind.Camera, Detail = "4", Name = "Cam 4" },
        new() { Kind = InputSourceKind.Playout, Name = "Playout PC" },
        new() { Kind = InputSourceKind.ReplayPcVmix, Name = "vMix Replay" },
        new() { Kind = InputSourceKind.ReplayPcScoreboard, Name = "Scoreboard" },
        new() { Kind = InputSourceKind.Camera, Detail = "5", Name = "Drone" },
    ];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static TesterSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<TesterSettings>(File.ReadAllText(path), Json) ?? new TesterSettings();
                s.Normalise();
                return s;
            }
        }
        catch (Exception) { }
        return new TesterSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public void Normalise()
    {
        var defaults = Defaults();
        while (Inputs.Count < defaults.Count) Inputs.Add(defaults[Inputs.Count]);
        if (Inputs.Count > defaults.Count) Inputs.RemoveRange(defaults.Count, Inputs.Count - defaults.Count);
        CameraLinks ??= [];
        while (CameraLinks.Count < CameraCount) CameraLinks.Add("");
        if (CameraLinks.Count > CameraCount) CameraLinks.RemoveRange(CameraCount, CameraLinks.Count - CameraCount);
        ReplayAtemInput = Math.Clamp(ReplayAtemInput, 1, 8);
        ScoreboardAtemInput = Math.Clamp(ScoreboardAtemInput, 1, 8);
        StingerLengthMs = Math.Clamp(StingerLengthMs, 100, 10000);
        StingerCutPointMs = Math.Clamp(StingerCutPointMs, 0, StingerLengthMs);
        FramesPerSecond = Math.Clamp(FramesPerSecond, 5, 50);
        CutToleranceMs = Math.Clamp(CutToleranceMs, 20, 2000);
    }
}
