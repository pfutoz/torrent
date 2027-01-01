using System.Windows;
using Torrent.Core.Config;
using Torrent.Core.Engine;

namespace Torrent.App;

public partial class App : System.Windows.Application
{
    private SingleInstanceManager? _singleInstance;
    private TorrentEngine? _engine;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new SingleInstanceManager();
        if (!_singleInstance.TryAcquirePrimary())
        {
            _singleInstance.SendArgsToPrimary(e.Args);
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        var settings = SettingsStore.Load();
        _engine = new TorrentEngine(settings, SessionStateStore.DefaultStatePath);
        _engine.Start();

        SessionEnding += (_, _) =>
        {
            try
            {
                _engine?.ShutdownAsync().GetAwaiter().GetResult();
            }
            catch { }
        };

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        _mainWindow = new MainWindow(_engine, startMinimized);
        MainWindow = _mainWindow;

        _singleInstance.ArgumentsReceived += args =>
        {
            Dispatcher.BeginInvoke(() => _mainWindow?.ReceiveExternalArguments(args));
        };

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
        _singleInstance?.Dispose();
        _singleInstance = null;
        Shutdown();
    }
}
