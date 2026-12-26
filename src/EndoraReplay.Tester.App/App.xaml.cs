using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace EndoraReplay.Tester.App;

public partial class App : Application
{
    public static string DataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EndoraReplayTester");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Directory.CreateDirectory(DataFolder);
        DispatcherUnhandledException += OnUnhandled;
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try { File.AppendAllText(Path.Combine(DataFolder, "errors.log"), $"{DateTime.Now:u} {e.Exception}\r\n"); } catch (IOException) { }
        MessageBox.Show(e.Exception.Message, "Endora Replay Tester", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
