using Velopack;

namespace EndoraReplay.Tester.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Must run first: handles the install, update and uninstall hooks of the Velopack installer.
        VelopackApp.Build().Run();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
