using Velopack;

namespace EndoraScore.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Must run first: handles install/update/uninstall hooks from the Velopack installer.
        VelopackApp.Build().Run();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
