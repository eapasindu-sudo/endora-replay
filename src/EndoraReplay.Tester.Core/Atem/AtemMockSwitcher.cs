using System.Diagnostics;
using LibAtem.Commands;
using LibAtem.Commands.DeviceProfile;
using LibAtem.Commands.DownstreamKey;
using LibAtem.Commands.MixEffects;
using LibAtem.Commands.MixEffects.Key;
using LibAtem.Commands.MixEffects.Transition;
using LibAtem.Commands.Settings;
using LibAtem;
using LibAtem.Common;

namespace EndoraReplay.Tester.Atem;

/// <summary>Transition styles of the mock switcher (the ATEM Mini Extreme has no stinger transition).</summary>
public enum MockTransitionStyle { Mix, Dip, Wipe, Dve, Stinger }

/// <summary>One downstream keyer of the mock switcher.</summary>
public sealed class MockDsk
{
    public int Fill { get; internal set; }
    public int Cut { get; internal set; }
    public double ClipPercent { get; internal set; } = 50;
    public double GainPercent { get; internal set; } = 70;
    public bool PreMultiplied { get; internal set; } = true;
    public bool Invert { get; internal set; }
    public bool Tie { get; internal set; }
    public bool OnAir { get; internal set; }
    public int RateFrames { get; internal set; } = 25;
    public bool InTransition { get; internal set; }
    public bool TowardsOnAir { get; internal set; }
    /// <summary>0 = off, 1 = fully on. Equals OnAir ? 1 : 0 outside a DSK AUTO.</summary>
    public double Level { get; internal set; }
    internal long StartMs;
}

/// <summary>One upstream keyer of the mock switcher (luma key only is drawn).</summary>
public sealed class MockUsk
{
    public MixEffectKeyType Type { get; internal set; } = MixEffectKeyType.Luma;
    public int Fill { get; internal set; }
    public int Cut { get; internal set; }
    public double ClipPercent { get; internal set; } = 15;
    public double GainPercent { get; internal set; } = 50;
    public bool PreMultiplied { get; internal set; } = true;
    public bool Invert { get; internal set; }
    public bool OnAir { get; internal set; }
}

/// <summary>A read-only copy of the mock switcher state, for the picture compositor and the UI.</summary>
public sealed record AtemMockSnapshot(
    int Program,
    int Preview,
    bool InTransition,
    double TransitionPosition,
    MockTransitionStyle TransitionStyle,
    MockTransitionStyle NextStyle,
    int MixRateFrames,
    IReadOnlyList<(int Fill, int Cut, double Clip, double Gain, bool Invert, double Level, bool OnAir)> Dsks,
    IReadOnlyList<(MixEffectKeyType Type, int Fill, int Cut, double Clip, double Gain, bool Invert, bool OnAir)> Usks,
    double FadeToBlack,
    bool FadeToBlackFull,
    IReadOnlyDictionary<int, string> Names)
{
    public bool IsDskOnAir(int keyer) => keyer >= 1 && keyer <= Dsks.Count && Dsks[keyer - 1].OnAir;
    public bool IsUskOnAir(int keyer) => keyer >= 1 && keyer <= Usks.Count && Usks[keyer - 1].OnAir;
    public string Name(int source) => Names.TryGetValue(source, out var n) ? n : AtemMockSwitcher.DefaultName(source);
}

/// <summary>
/// The switching logic of a simulated ATEM Mini Extreme: one M/E with Program, Preview, CUT and AUTO (mix, dip, wipe),
/// four upstream keyers, two downstream keyers, fade to black, input names and tally. Commands from network clients and
/// from the tester's own panel go through the same methods. Every change is turned into the ATEM state commands a real
/// switcher would send, raised through <see cref="Broadcast"/> for the network server.
/// </summary>
public sealed class AtemMockSwitcher
{
    public const int InputCount = 8;
    public const int FrameRate = 50; // 1080p50, as set up on the Endora ATEM
    public const ProtocolVersion Protocol = ProtocolVersion.V8_1_1;
    public const string ModelName = "ATEM Mini Extreme (Endora Tester mock)";

    /// <summary>Sources a client may pick for Program, Preview or a key.</summary>
    public static readonly int[] ValidSources =
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 1000, 2001, 2002, 3010, 3011, 3020, 3021];

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<long> _now;
    private readonly MockDsk[] _dsk = [new(), new()];
    private readonly MockUsk[] _usk = [new(), new(), new(), new()];
    private readonly Dictionary<int, string> _names = [];

    private int _program = 1;
    private int _preview = 2;
    private MockTransitionStyle _style = MockTransitionStyle.Mix;
    private MockTransitionStyle _nextStyle = MockTransitionStyle.Mix;
    private int _mixRate = 25, _dipRate = 25, _wipeRate = 25, _dveRate = 25;
    private bool _inTransition;
    private double _position;
    private long _transitionStart;
    private MockTransitionStyle _runningStyle;
    private int _ftbRate = 25;
    private double _ftb;
    private bool _ftbFull;
    private bool _ftbRunning;
    private bool _ftbTowardsBlack;
    private long _ftbStart;
    private long _lastPositionSent;

    public AtemMockSwitcher(Func<long>? clockMs = null)
    {
        _now = clockMs ?? (() => _clock.ElapsedMilliseconds);
        for (var i = 1; i <= InputCount; i++) _names[i] = DefaultName(i);
    }

    /// <summary>State commands to send to every connected client (already in the order a real ATEM sends them).</summary>
    public event Action<IReadOnlyList<ICommand>>? Broadcast;

    /// <summary>Raised after any change, for the UI and the system check. May come on any thread.</summary>
    public event Action? Changed;

    /// <summary>A human-readable line for every command received or action taken.</summary>
    public event Action<string>? Log;

    public static string DefaultName(int source) => source switch
    {
        0 => "Black",
        >= 1 and <= InputCount => $"HDMI {source}",
        1000 => "Color Bars",
        2001 => "Color 1",
        2002 => "Color 2",
        3010 => "Media Player 1",
        3011 => "Media Player 1 Key",
        3020 => "Media Player 2",
        3021 => "Media Player 2 Key",
        _ => $"Source {source}",
    };

    private static string ShortName(int source) => source switch
    {
        0 => "BLK",
        >= 1 and <= InputCount => $"IN{source}",
        1000 => "BARS",
        2001 => "COL1",
        2002 => "COL2",
        3010 => "MP1",
        3011 => "MP1K",
        3020 => "MP2",
        3021 => "MP2K",
        _ => "SRC",
    };

    public AtemMockSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new AtemMockSnapshot(_program, _preview, _inTransition, _position, _runningStyle, _nextStyle, _mixRate,
                    _dsk.Select(d => (d.Fill, d.Cut, d.ClipPercent, d.GainPercent, d.Invert, d.Level, d.OnAir)).ToArray(),
                    _usk.Select(u => (u.Type, u.Fill, u.Cut, u.ClipPercent, u.GainPercent, u.Invert, u.OnAir)).ToArray(),
                    _ftb, _ftbFull, new Dictionary<int, string>(_names));
            }
        }
    }

    // ------------------------------------------------------------------ the state dump a client gets on connect

    /// <summary>Everything a client needs after the handshake, ending with InitializationComplete ("InCm").</summary>
    public IReadOnlyList<ICommand> InitialState()
    {
        lock (_gate)
        {
            var list = new List<ICommand>
            {
                new VersionCommand { ProtocolVersion = Protocol },
                new ProductIdentifierCommand { Name = ModelName, Model = ModelId.MiniExtreme },
                new TopologyV811Command
                {
                    MixEffectBlocks = 1, VideoSources = (uint)(InputCount + 10), DownstreamKeyers = 2, Auxiliaries = 1,
                    MediaPlayers = 2, Multiviewers = 1, SerialPort = 0, HyperDecks = 0, DVE = 1, Stingers = 0, SuperSource = 1,
                    TalkbackChannels = 0, CameraControl = true, AdvancedChromaKeyers = true, OnlyConfigurableOutputs = true,
                },
                new MixEffectBlockConfigCommand { Index = MixEffectBlockId.One, KeyCount = (uint)_usk.Length },
                new VideoModeGetCommand { VideoMode = VideoMode.P1080p50 },
            };
            foreach (var src in ValidSources) list.Add(InputProps(src));
            list.Add(new InputPropertiesGetCommand
            {
                Id = VideoSource.ME1Prog, LongName = "Program", ShortName = "PGM", AreNamesDefault = true,
                ExternalPortType = VideoPortType.Internal, InternalPortType = InternalPortType.MEOutput,
                SourceAvailability = SourceAvailability.Auxiliary | SourceAvailability.Multiviewer, MeAvailability = MeAvailability.None,
            });
            list.Add(new InputPropertiesGetCommand
            {
                Id = VideoSource.ME1Prev, LongName = "Preview", ShortName = "PVW", AreNamesDefault = true,
                ExternalPortType = VideoPortType.Internal, InternalPortType = InternalPortType.MEOutput,
                SourceAvailability = SourceAvailability.Auxiliary | SourceAvailability.Multiviewer, MeAvailability = MeAvailability.None,
            });
            list.Add(new TransitionMixGetCommand { Index = MixEffectBlockId.One, Rate = (uint)_mixRate });
            list.Add(TransitionProps());
            list.AddRange(ProgramPreview());
            list.Add(Position());
            for (var i = 0; i < _usk.Length; i++) list.AddRange(UskState(i));
            for (var i = 0; i < _dsk.Length; i++) list.AddRange(DskState(i));
            list.Add(new FadeToBlackPropertiesGetCommand { Index = MixEffectBlockId.One, Rate = (uint)_ftbRate });
            list.Add(FtbState());
            list.Add(Tally());
            list.Add(new InitializationCompleteCommand());
            return list;
        }
    }

    private InputPropertiesGetCommand InputProps(int src)
    {
        var external = src is >= 1 and <= InputCount;
        return new InputPropertiesGetCommand
        {
            Id = (VideoSource)src,
            LongName = _names.TryGetValue(src, out var n) ? n : DefaultName(src),
            ShortName = ShortName(src),
            AreNamesDefault = !_names.TryGetValue(src, out var m) || m == DefaultName(src),
            AvailableExternalPorts = external ? VideoPortType.HDMI : VideoPortType.Internal,
            ExternalPortType = external ? VideoPortType.HDMI : VideoPortType.Internal,
            InternalPortType = src switch
            {
                0 => InternalPortType.Black,
                1000 => InternalPortType.ColorBars,
                2001 or 2002 => InternalPortType.ColorGenerator,
                3010 or 3020 => InternalPortType.MediaPlayerFill,
                3011 or 3021 => InternalPortType.MediaPlayerKey,
                _ => InternalPortType.External,
            },
            SourceAvailability = SourceAvailability.Auxiliary | SourceAvailability.Multiviewer | SourceAvailability.KeySource,
            MeAvailability = MeAvailability.Me1,
        };
    }

    // ------------------------------------------------------------------ commands from network clients

    /// <summary>Applies one command received from a client. Unknown commands are logged and ignored, like a real ATEM.</summary>
    public void Handle(ICommand command, string from)
    {
        switch (command)
        {
            case ProgramInputSetCommand c: SetProgram((int)c.Source, from); break;
            case PreviewInputSetCommand c: SetPreview((int)c.Source, from); break;
            case MixEffectCutCommand: Cut(from); break;
            case MixEffectAutoCommand: Auto(from); break;
            case TransitionPropertiesSetCommand c when c.Mask.HasFlag(TransitionPropertiesSetCommand.MaskFlags.NextStyle):
                SetNextStyle(c.NextStyle switch
                {
                    TransitionStyle.Dip => MockTransitionStyle.Dip,
                    TransitionStyle.Wipe => MockTransitionStyle.Wipe,
                    TransitionStyle.DVE => MockTransitionStyle.Dve,
                    TransitionStyle.Stinger => MockTransitionStyle.Stinger,
                    _ => MockTransitionStyle.Mix,
                }, from);
                break;
            case TransitionPropertiesSetCommand: break;
            case TransitionMixSetCommand c:
                lock (_gate) _mixRate = (int)Math.Clamp(c.Rate, 1, 250);
                Emit($"{from}: mix rate {c.Rate} frames", new TransitionMixGetCommand { Index = MixEffectBlockId.One, Rate = c.Rate });
                break;
            case TransitionPositionSetCommand c: SetTBar(c.HandlePosition, from); break;

            case DownstreamKeyFillSourceSetCommand c: EditDsk((int)c.Index, d => d.Fill = (int)c.FillSource, $"{from}: DSK {(int)c.Index + 1} fill = {(int)c.FillSource}"); break;
            case DownstreamKeyCutSourceSetCommand c: EditDsk((int)c.Index, d => d.Cut = (int)c.CutSource, $"{from}: DSK {(int)c.Index + 1} key = {(int)c.CutSource}"); break;
            case DownstreamKeyGeneralSetCommand c:
                EditDsk((int)c.Index, d =>
                {
                    if (c.Mask.HasFlag(DownstreamKeyGeneralSetCommand.MaskFlags.PreMultipliedKey)) d.PreMultiplied = c.PreMultipliedKey;
                    if (c.Mask.HasFlag(DownstreamKeyGeneralSetCommand.MaskFlags.Clip)) d.ClipPercent = c.Clip;
                    if (c.Mask.HasFlag(DownstreamKeyGeneralSetCommand.MaskFlags.Gain)) d.GainPercent = c.Gain;
                    if (c.Mask.HasFlag(DownstreamKeyGeneralSetCommand.MaskFlags.Invert)) d.Invert = c.Invert;
                }, $"{from}: DSK {(int)c.Index + 1} luma clip {c.Clip:0.#} % gain {c.Gain:0.#} %{(c.PreMultipliedKey ? " pre-multiplied" : "")}");
                break;
            case DownstreamKeyMaskSetCommand: break;
            case DownstreamKeyTieSetCommand c: EditDsk((int)c.Index, d => d.Tie = c.Tie, $"{from}: DSK {(int)c.Index + 1} tie {(c.Tie ? "on" : "off")}"); break;
            case DownstreamKeyRateSetCommand c: EditDsk((int)c.Index, d => d.RateFrames = (int)Math.Clamp(c.Rate, 1, 250), $"{from}: DSK {(int)c.Index + 1} rate {c.Rate}"); break;
            case DownstreamKeyOnAirSetCommand c: SetDskOnAir((int)c.Index + 1, c.OnAir, from); break;
            case DownstreamKeyAutoV8Command c: DskAuto((int)c.Index + 1, from); break;
            case DownstreamKeyAutoCommand c: DskAuto((int)c.Index + 1, from); break;

            case MixEffectKeyTypeSetCommand c:
                EditUsk((int)c.KeyerIndex, u => { if (c.Mask.HasFlag(MixEffectKeyTypeSetCommand.MaskFlags.KeyType)) u.Type = c.KeyType; },
                    $"{from}: key {(int)c.KeyerIndex + 1} type {c.KeyType}");
                break;
            case MixEffectKeyFillSourceSetCommand c: EditUsk((int)c.KeyerIndex, u => u.Fill = (int)c.FillSource, $"{from}: key {(int)c.KeyerIndex + 1} fill = {(int)c.FillSource}"); break;
            case MixEffectKeyCutSourceSetCommand c: EditUsk((int)c.KeyerIndex, u => u.Cut = (int)c.CutSource, $"{from}: key {(int)c.KeyerIndex + 1} key = {(int)c.CutSource}"); break;
            case MixEffectKeyLumaSetCommand c:
                EditUsk((int)c.KeyerIndex, u =>
                {
                    if (c.Mask.HasFlag(MixEffectKeyLumaSetCommand.MaskFlags.PreMultiplied)) u.PreMultiplied = c.PreMultiplied;
                    if (c.Mask.HasFlag(MixEffectKeyLumaSetCommand.MaskFlags.Clip)) u.ClipPercent = c.Clip;
                    if (c.Mask.HasFlag(MixEffectKeyLumaSetCommand.MaskFlags.Gain)) u.GainPercent = c.Gain;
                    if (c.Mask.HasFlag(MixEffectKeyLumaSetCommand.MaskFlags.Invert)) u.Invert = c.Invert;
                }, $"{from}: key {(int)c.KeyerIndex + 1} luma clip {c.Clip:0.#} % gain {c.Gain:0.#} %");
                break;
            case MixEffectKeyMaskSetCommand: break;
            case MixEffectKeyOnAirSetCommand c: SetUskOnAir((int)c.KeyerIndex + 1, c.OnAir, from); break;

            case FadeToBlackAutoCommand: FadeToBlack(from); break;
            case FadeToBlackRateSetCommand c:
                lock (_gate) _ftbRate = (int)Math.Clamp(c.Rate, 1, 250);
                Emit($"{from}: FTB rate {c.Rate}", new FadeToBlackPropertiesGetCommand { Index = MixEffectBlockId.One, Rate = c.Rate });
                break;
            case InputPropertiesSetCommand c when c.Mask.HasFlag(InputPropertiesSetCommand.MaskFlags.LongName):
                Rename((int)c.Id, c.LongName, from);
                break;
            default:
                Log?.Invoke($"{from}: {command.GetType().Name.Replace("Command", "")} (not simulated, ignored)");
                break;
        }
    }

    // ------------------------------------------------------------------ the panel (also used by Handle)

    public void SetProgram(int source, string from = "Panel")
    {
        if (!ValidSources.Contains(source)) { Log?.Invoke($"{from}: Program {source} refused (no such source)"); return; }
        lock (_gate) _program = source;
        Emit($"{from}: Program → {Name(source)}", Locked(() => [.. ProgramPreview(), Tally()]));
    }

    public void SetPreview(int source, string from = "Panel")
    {
        if (!ValidSources.Contains(source)) { Log?.Invoke($"{from}: Preview {source} refused (no such source)"); return; }
        lock (_gate) _preview = source;
        Emit($"{from}: Preview → {Name(source)}", Locked(() => [.. ProgramPreview(), Tally()]));
    }

    public void Cut(string from = "Panel")
    {
        List<ICommand> cmds;
        lock (_gate)
        {
            (_program, _preview) = (_preview, _program);
            _inTransition = false;
            _position = 0;
            cmds = [.. ProgramPreview(), Position(), .. TieDsks(), Tally()];
        }
        Emit($"{from}: CUT → Program {Name(Snapshot.Program)}", cmds);
    }

    public void Auto(string from = "Panel")
    {
        lock (_gate)
        {
            if (_inTransition) return;
            _inTransition = true;
            _runningStyle = _nextStyle == MockTransitionStyle.Stinger ? MockTransitionStyle.Mix : _nextStyle;
            _style = _runningStyle;
            _position = 0;
            _transitionStart = _now();
            _lastPositionSent = 0;
        }
        Emit($"{from}: AUTO ({_runningStyle}, {RateMs(CurrentRate()):0} ms) → {Name(Snapshot.Preview)}", Locked(() => [Position(), TransitionProps(), Tally()]));
    }

    public void SetNextStyle(MockTransitionStyle style, string from = "Panel")
    {
        lock (_gate) _nextStyle = style;
        Emit($"{from}: next transition {style}", Locked(() => [TransitionProps()]));
    }

    /// <summary>Moves the T-bar by hand (0-1). Reaching the end completes the transition.</summary>
    public void SetTBar(double position, string from = "Panel")
    {
        position = Math.Clamp(position, 0, 1);
        lock (_gate)
        {
            _runningStyle = _nextStyle == MockTransitionStyle.Stinger ? MockTransitionStyle.Mix : _nextStyle;
            _inTransition = position > 0 && position < 1;
            _position = position;
        }
        if (position >= 1) Cut(from);
        else Emit(null, Locked(() => [Position(), Tally()]));
    }

    public void SetDskOnAir(int keyer, bool onAir, string from = "Panel")
    {
        if (keyer is < 1 or > 2) return;
        lock (_gate)
        {
            var d = _dsk[keyer - 1];
            d.OnAir = onAir;
            d.InTransition = false;
            d.Level = onAir ? 1 : 0;
        }
        Emit($"{from}: DSK {keyer} {(onAir ? "ON AIR" : "off air")}", Locked(() => [.. DskState(keyer - 1), Tally()]));
    }

    public void DskAuto(int keyer, string from = "Panel")
    {
        if (keyer is < 1 or > 2) return;
        lock (_gate)
        {
            var d = _dsk[keyer - 1];
            if (d.InTransition) return;
            d.InTransition = true;
            d.TowardsOnAir = !d.OnAir;
            d.OnAir = true;
            d.StartMs = _now();
        }
        Emit($"{from}: DSK {keyer} AUTO", Locked(() => [.. DskState(keyer - 1), Tally()]));
    }

    public void SetUskOnAir(int keyer, bool onAir, string from = "Panel")
    {
        if (keyer is < 1 or > 4) return;
        lock (_gate) _usk[keyer - 1].OnAir = onAir;
        Emit($"{from}: key {keyer} {(onAir ? "ON AIR" : "off air")}", Locked(() => [.. UskState(keyer - 1), Tally()]));
    }

    public void FadeToBlack(string from = "Panel")
    {
        lock (_gate)
        {
            if (_ftbRunning) return;
            _ftbRunning = true;
            _ftbTowardsBlack = !_ftbFull;
            _ftbStart = _now();
        }
        Emit($"{from}: FADE TO BLACK {(_ftbTowardsBlack ? "on" : "off")}", Locked(() => [FtbState()]));
    }

    public void Rename(int source, string name, string from = "Panel")
    {
        if (!ValidSources.Contains(source) || string.IsNullOrWhiteSpace(name)) return;
        InputPropertiesGetCommand cmd;
        lock (_gate)
        {
            _names[source] = name.Length > 20 ? name[..20] : name;
            cmd = InputProps(source);
        }
        Emit($"{from}: input {source} named \"{name}\"", cmd);
    }

    /// <summary>Configures a downstream key from the panel (fill and key from one source, luma key).</summary>
    public void ConfigureDsk(int keyer, int source, double clip, double gain, string from = "Panel")
    {
        if (keyer is < 1 or > 2) return;
        EditDsk(keyer - 1, d => { d.Fill = source; d.Cut = source; d.ClipPercent = clip; d.GainPercent = gain; d.PreMultiplied = false; },
            $"{from}: DSK {keyer} = luma key of {Name(source)}");
    }

    /// <summary>Configures an upstream luma key from the panel.</summary>
    public void ConfigureUsk(int keyer, int source, double clip, double gain, string from = "Panel")
    {
        if (keyer is < 1 or > 4) return;
        EditUsk(keyer - 1, u => { u.Type = MixEffectKeyType.Luma; u.Fill = source; u.Cut = source; u.ClipPercent = clip; u.GainPercent = gain; u.PreMultiplied = false; },
            $"{from}: key {keyer} = luma key of {Name(source)}");
    }

    public string Name(int source)
    {
        lock (_gate) return _names.TryGetValue(source, out var n) ? n : DefaultName(source);
    }

    // ------------------------------------------------------------------ time: transitions run here

    /// <summary>Advances running transitions. The server calls it every few milliseconds.</summary>
    public void Tick()
    {
        var now = _now();
        var cmds = new List<ICommand>();
        string? log = null;
        lock (_gate)
        {
            if (_inTransition && _transitionStart > 0)
            {
                var length = RateMs(CurrentRate());
                var p = Math.Clamp((now - _transitionStart) / length, 0, 1);
                _position = p;
                if (p >= 1)
                {
                    (_program, _preview) = (_preview, _program);
                    _inTransition = false;
                    _position = 0;
                    _transitionStart = 0;
                    cmds.AddRange(ProgramPreview());
                    cmds.Add(Position());
                    cmds.AddRange(TieDsks());
                    cmds.Add(Tally());
                    log = $"AUTO complete: Program {(_names.TryGetValue(_program, out var n) ? n : DefaultName(_program))}";
                }
                else if (now - _lastPositionSent >= 40)
                {
                    _lastPositionSent = now;
                    cmds.Add(Position());
                }
            }
            for (var i = 0; i < _dsk.Length; i++)
            {
                var d = _dsk[i];
                if (!d.InTransition) continue;
                var p = Math.Clamp((now - d.StartMs) / RateMs(d.RateFrames), 0, 1);
                d.Level = d.TowardsOnAir ? p : 1 - p;
                if (p >= 1)
                {
                    d.InTransition = false;
                    d.OnAir = d.TowardsOnAir;
                    d.Level = d.OnAir ? 1 : 0;
                    cmds.AddRange(DskState(i));
                    cmds.Add(Tally());
                }
            }
            if (_ftbRunning)
            {
                var p = Math.Clamp((now - _ftbStart) / RateMs(_ftbRate), 0, 1);
                _ftb = _ftbTowardsBlack ? p : 1 - p;
                if (p >= 1)
                {
                    _ftbRunning = false;
                    _ftbFull = _ftbTowardsBlack;
                    _ftb = _ftbFull ? 1 : 0;
                    cmds.Add(FtbState());
                }
            }
        }
        if (cmds.Count > 0) Emit(log, cmds);
        else if (_inTransition || _dsk.Any(d => d.InTransition) || _ftbRunning) Changed?.Invoke();
    }

    private int CurrentRate() => _runningStyle switch
    {
        MockTransitionStyle.Dip => _dipRate,
        MockTransitionStyle.Wipe => _wipeRate,
        MockTransitionStyle.Dve => _dveRate,
        _ => _mixRate,
    };

    private static double RateMs(int frames) => Math.Max(1, frames) * 1000.0 / FrameRate;

    // ------------------------------------------------------------------ state commands

    private ICommand[] ProgramPreview() =>
    [
        new ProgramInputGetCommand { Index = MixEffectBlockId.One, Source = (VideoSource)_program },
        new PreviewInputGetCommand { Index = MixEffectBlockId.One, Source = (VideoSource)_preview },
    ];

    private TransitionPositionGetCommand Position() => new()
    {
        Index = MixEffectBlockId.One,
        InTransition = _inTransition,
        RemainingFrames = (uint)Math.Round((1 - _position) * CurrentRate()),
        HandlePosition = Math.Min(0.9999, _position),
    };

    private TransitionPropertiesGetCommand TransitionProps() => new()
    {
        Index = MixEffectBlockId.One,
        Style = ToAtem(_style),
        Selection = TransitionLayer.Background,
        NextStyle = ToAtem(_nextStyle),
        NextSelection = TransitionLayer.Background,
    };

    private static TransitionStyle ToAtem(MockTransitionStyle s) => s switch
    {
        MockTransitionStyle.Dip => TransitionStyle.Dip,
        MockTransitionStyle.Wipe => TransitionStyle.Wipe,
        MockTransitionStyle.Dve => TransitionStyle.DVE,
        MockTransitionStyle.Stinger => TransitionStyle.Stinger,
        _ => TransitionStyle.Mix,
    };

    private ICommand[] DskState(int i)
    {
        var d = _dsk[i];
        var id = (DownstreamKeyId)i;
        return
        [
            new DownstreamKeySourceGetCommand { Index = id, FillSource = (VideoSource)d.Fill, CutSource = (VideoSource)d.Cut },
            new DownstreamKeyPropertiesGetCommand
            {
                Index = id, Tie = d.Tie, Rate = (uint)d.RateFrames, PreMultipliedKey = d.PreMultiplied,
                Clip = d.ClipPercent, Gain = d.GainPercent, Invert = d.Invert, MaskEnabled = false,
            },
            new DownstreamKeyStateGetV8Command
            {
                Index = id, OnAir = d.OnAir, InTransition = d.InTransition, IsAuto = d.InTransition, IsTowardsOnAir = d.TowardsOnAir,
                RemainingFrames = (uint)(d.InTransition ? Math.Round((1 - (d.TowardsOnAir ? d.Level : 1 - d.Level)) * d.RateFrames) : 0),
            },
        ];
    }

    private ICommand[] UskState(int i)
    {
        var u = _usk[i];
        var id = (UpstreamKeyId)i;
        return
        [
            new MixEffectKeyPropertiesGetCommand
            {
                MixEffectIndex = MixEffectBlockId.One, KeyerIndex = id, KeyType = u.Type, CanFlyKey = true, FlyEnabled = false,
                FillSource = (VideoSource)u.Fill, CutSource = (VideoSource)u.Cut, MaskEnabled = false,
            },
            new MixEffectKeyLumaGetCommand
            {
                MixEffectIndex = MixEffectBlockId.One, KeyerIndex = id, PreMultiplied = u.PreMultiplied,
                Clip = u.ClipPercent, Gain = u.GainPercent, Invert = u.Invert,
            },
            new MixEffectKeyOnAirGetCommand { MixEffectIndex = MixEffectBlockId.One, KeyerIndex = id, OnAir = u.OnAir },
        ];
    }

    private FadeToBlackStateCommand FtbState() => new()
    {
        Index = MixEffectBlockId.One, IsFullyBlack = _ftbFull, InTransition = _ftbRunning,
        RemainingFrames = (uint)(_ftbRunning ? Math.Round((1 - (_ftbTowardsBlack ? _ftb : 1 - _ftb)) * _ftbRate) : 0),
    };

    /// <summary>A tied DSK follows the background transition: it toggles on every CUT or completed AUTO.</summary>
    private IEnumerable<ICommand> TieDsks()
    {
        for (var i = 0; i < _dsk.Length; i++)
        {
            var d = _dsk[i];
            if (!d.Tie) continue;
            d.OnAir = !d.OnAir;
            d.Level = d.OnAir ? 1 : 0;
            foreach (var c in DskState(i)) yield return c;
        }
    }

    /// <summary>Program tally: the Program input, both inputs during a transition, and the sources of keys on air.</summary>
    private TallyBySourceCommand Tally()
    {
        var program = new HashSet<int> { _program };
        var preview = new HashSet<int> { _preview };
        if (_inTransition) program.Add(_preview);
        foreach (var u in _usk.Where(u => u.OnAir)) { program.Add(u.Fill); program.Add(u.Cut); }
        foreach (var d in _dsk.Where(d => d.OnAir)) { program.Add(d.Fill); program.Add(d.Cut); }
        var tally = new Dictionary<VideoSource, Tuple<bool, bool>>();
        foreach (var src in ValidSources) tally[(VideoSource)src] = Tuple.Create(program.Contains(src), preview.Contains(src));
        return new TallyBySourceCommand { Tally = tally };
    }

    // ------------------------------------------------------------------ helpers

    private void EditDsk(int index, Action<MockDsk> edit, string log)
    {
        if (index is < 0 or > 1) return;
        ICommand[] cmds;
        lock (_gate)
        {
            edit(_dsk[index]);
            cmds = [.. DskState(index), Tally()];
        }
        Emit(log, cmds);
    }

    private void EditUsk(int index, Action<MockUsk> edit, string log)
    {
        if (index is < 0 or > 3) return;
        ICommand[] cmds;
        lock (_gate)
        {
            edit(_usk[index]);
            cmds = [.. UskState(index), Tally()];
        }
        Emit(log, cmds);
    }

    private ICommand[] Locked(Func<ICommand[]> build)
    {
        lock (_gate) return build();
    }

    private void Emit(string? log, ICommand cmd) => Emit(log, new[] { cmd });

    private void Emit(string? log, IReadOnlyList<ICommand> cmds)
    {
        if (log is not null) Log?.Invoke(log);
        Broadcast?.Invoke(cmds);
        Changed?.Invoke();
    }
}
