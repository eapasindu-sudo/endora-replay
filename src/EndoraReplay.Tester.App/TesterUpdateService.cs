using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace EndoraReplay.Tester.App;

/// <summary>
/// Updates for the tester from the same GitHub releases as Endora Replay, on its own Velopack channel ("tester"), so the
/// two apps never pick up each other's packages. Downloads in the background; installs when the tester closes or when
/// the operator presses the update button.
/// </summary>
public sealed class TesterUpdateService
{
    public const string Channel = "tester";
    private readonly UpdateManager _manager;
    private UpdateInfo? _pending;

    public TesterUpdateService(string repositoryUrl)
    {
        _manager = new UpdateManager(new GithubSource(repositoryUrl, null, false), new UpdateOptions { ExplicitChannel = Channel });
    }

    public static string CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "dev";

    public bool IsInstalled => _manager.IsInstalled;
    public string Status { get; private set; } = "";
    public string? ReadyVersion => _pending?.TargetFullRelease.Version.ToString();
    public event Action? Changed;

    public async Task CheckAsync()
    {
        if (!_manager.IsInstalled)
        {
            Set("Updates work after installing with EndoraReplayTester-tester-Setup.exe.");
            return;
        }
        if (_pending is not null) return;
        try
        {
            Set("Checking for updates…");
            var info = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is null)
            {
                Set($"Up to date ({CurrentVersion}).");
                return;
            }
            Set($"Downloading {info.TargetFullRelease.Version}…");
            await _manager.DownloadUpdatesAsync(info, p => Set($"Downloading {info.TargetFullRelease.Version}… {p} %")).ConfigureAwait(false);
            _pending = info;
            Set($"Update {info.TargetFullRelease.Version} is ready: press Install, or it installs when the tester closes.");
        }
        catch (Exception e)
        {
            Set($"Update check failed: {e.Message}");
        }
    }

    public async Task RunBackgroundAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                await CheckAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromHours(1), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void ApplyAndRestart()
    {
        if (_pending is not null) _manager.ApplyUpdatesAndRestart(_pending);
    }

    public void InstallOnExit()
    {
        if (_pending is null || !_manager.IsInstalled) return;
        try { _manager.WaitExitThenApplyUpdates(_pending.TargetFullRelease, silent: true, restart: false); }
        catch (Exception) { }
    }

    private void Set(string status)
    {
        Status = status;
        Changed?.Invoke();
    }
}
