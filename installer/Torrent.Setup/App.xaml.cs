using System.Windows;

namespace Torrent.Setup;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool uninstallMode = e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        var win = new SetupWindow(uninstallMode);
        MainWindow = win;
        win.Show();
    }
}
