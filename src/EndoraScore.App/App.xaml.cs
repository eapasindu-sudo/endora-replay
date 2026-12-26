using System.IO;
using System.Windows;
using System.Windows.Threading;
using EndoraReplay.Core.Abstractions;
using EndoraReplay.Core.Config;
using EndoraReplay.Core.Services;

namespace EndoraScore.App;

public partial class App : Application
{
    private DiagnosticsService? _diag;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        var clock = new MonotonicClock();
        _diag = new DiagnosticsService(Path.Combine(ScoreLinkSettings.DefaultFolder, "logs"), () => clock.NowTicks);
        var settings = ScoreLinkSettings.Load(ScoreLinkSettings.DefaultSettingsPath);
        var window = new MainWindow(settings, _diag);
        MainWindow = window;
        window.Show();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // The output feeds a live programme: log and keep running rather than drop the picture.
        _diag?.Error(LogCategory.App, "Unexpected error: " + e.Exception);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _diag?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        base.OnExit(e);
    }
}
