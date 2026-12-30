using System.Windows;
using Trrent.Core.Config;
using Trrent.Core.Engine;

namespace Trrent.App;

public partial class App : System.Windows.Application
{
    private TorrentEngine? _engine;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var settings = SettingsStore.Load();
        _engine = new TorrentEngine(settings);
        _engine.Start();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        _mainWindow = new MainWindow(_engine, startMinimized);
        MainWindow = _mainWindow;

        if (!startMinimized)
            _mainWindow.Show();

        if (e.Args.Length > 0)
            _mainWindow.HandleCommandLineTargets(e.Args);
    }

    public async Task ShutdownCleanlyAsync()
    {
        if (_engine is not null)
        {
            await _engine.ShutdownAsync();
            _engine.Dispose();
            _engine = null;
        }
        Shutdown();
    }
}
