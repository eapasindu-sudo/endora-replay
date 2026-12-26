using EndoraReplay.Core.Config;
using EndoraReplay.Core.Model;
using EndoraReplay.Core.Services;
using EndoraReplay.Hardware;

namespace EndoraScore.App;

/// <summary>
/// Optional ATEM control: keys the laptop input over Program with a hard luma key (black = transparent) on DSK 2 or
/// upstream key 1, and takes the key off whenever the laptop shows the NDI picture. It never changes Program or Preview.
/// HARDWARE PATH: LibAtem network protocol, not yet tested on the real switcher from this app.
/// </summary>
public sealed class AtemScoreKey(DiagnosticsService diagnostics) : IAsyncDisposable
{
    private readonly AtemSwitcherService _atem = new(HardwareFactory.CreateSwitcher, diagnostics);
    private ScoreAtemSettings _s = new();
    private bool _running;

    public event Action<AtemSnapshot>? StateChanged
    {
        add => _atem.StateChanged += value;
        remove => _atem.StateChanged -= value;
    }

    public bool Connected => _running && _atem.IsConnected;

    public bool KeyOnAir => Connected && (_s.Keyer == ScoreboardKeyer.UpstreamKey1
        ? _atem.Snapshot.IsUpstreamKeyOnAir(1)
        : _atem.Snapshot.IsDownstreamKeyOnAir(2));

    public string Status => !_s.Enabled ? "Off — key the laptop input on the ATEM yourself."
        : !_running ? "Not started"
        : _atem.IsConnected ? $"{_atem.Snapshot.ModelName} · Program {_atem.Snapshot.InputName(_atem.Snapshot.ProgramInput ?? 0)}"
        : $"Connecting to {_s.Address}…";

    /// <summary>Current Program input, or null when not connected.</summary>
    public int? ProgramInput => Connected ? _atem.Snapshot.ProgramInput : null;

    public string KeyerName => _s.Keyer == ScoreboardKeyer.UpstreamKey1 ? "Upstream key 1" : "DSK 2";

    /// <summary>Connects, reconnects or disconnects to match the settings.</summary>
    public async Task ApplyAsync(ScoreAtemSettings settings)
    {
        var restart = !_running || settings.Address != _s.Address || settings.Backend != _s.Backend || settings.Enabled != _s.Enabled;
        _s = new ScoreAtemSettings
        {
            Enabled = settings.Enabled, Backend = settings.Backend, Address = settings.Address.Trim(),
            LaptopInput = settings.LaptopInput, Keyer = settings.Keyer, AutoKey = settings.AutoKey,
        };
        if (!restart) return;
        await _atem.StopAsync();
        _running = false;
        if (!_s.Enabled || string.IsNullOrWhiteSpace(_s.Address)) return;
        await _atem.StartAsync(new AtemSettings { Backend = _s.Backend, Address = _s.Address, ReplayInput = _s.LaptopInput });
        _running = true;
    }

    /// <summary>Puts the score key on or off air. Returns a reason for the operator when it cannot, otherwise null.</summary>
    public async Task<string?> SetKeyAsync(bool onAir)
    {
        if (!_s.Enabled) return "ATEM control is off.";
        if (!Connected) return "The ATEM is not connected.";
        try
        {
            if (_s.Keyer == ScoreboardKeyer.UpstreamKey1)
            {
                if (onAir) await _atem.ConfigureUpstreamKeyAsync(1, _s.LaptopInput, ScoreboardSettings.KeyClip, ScoreboardSettings.KeyGain);
                await _atem.SetUpstreamKeyOnAirAsync(1, onAir);
            }
            else
            {
                if (onAir) await _atem.ConfigureDownstreamKeyAsync(2, _s.LaptopInput, ScoreboardSettings.KeyClip, ScoreboardSettings.KeyGain);
                await _atem.SetDownstreamKeyOnAirAsync(2, onAir);
            }
            diagnostics.Info(LogCategory.Atem, $"Score key ({KeyerName}, input {_s.LaptopInput}) {(onAir ? "ON AIR" : "off")}");
            return null;
        }
        catch (Exception e)
        {
            diagnostics.Error(LogCategory.Atem, $"Score key ({KeyerName}): {e.Message}");
            return e.Message;
        }
    }

    public async ValueTask DisposeAsync() => await _atem.DisposeAsync();
}
