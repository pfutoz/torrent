using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using Microsoft.Win32;

namespace Torrent.Setup;

public partial class SetupWindow : Window
{
    private const string AppName = "Torrent";
    private const string AppVersion = "1.0.0";
    private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Torrent";

    private readonly bool _uninstallMode;
    private bool _completed;

    public SetupWindow(bool uninstallMode)
    {
        InitializeComponent();
        _uninstallMode = uninstallMode;

        InstallDirBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            AppName);

        if (_uninstallMode)
        {
            Title = "Torrent アンインストール";
            HeaderTitle.Text = "Torrent アンインストール";
            HeaderSubtitle.Text = "Torrent をシステムから削除します。";
            InstallOptionsPanel.Visibility = Visibility.Collapsed;
            UninstallPanel.Visibility = Visibility.Visible;
            ActionButton.Content = "アンインストール";
            ActionButton.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = InstallDirBox.Text,
            Description = "Torrent のインストール先フォルダを選択"
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            InstallDirBox.Text = dlg.SelectedPath;
    }

    private async void Action_Click(object sender, RoutedEventArgs e)
    {
        if (_completed)
        {
            Close();
            return;
        }

        ActionButton.IsEnabled = false;
        CancelButton.IsEnabled = false;

        try
        {
            if (_uninstallMode)
                await RunUninstallAsync();
            else
                await RunInstallAsync();

            _completed = true;
            ActionButton.Content = "完了";
            ActionButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"エラー: {ex.Message}";
            System.Windows.MessageBox.Show($"処理中にエラーが発生しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            ActionButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
        }
    }

    private async Task RunInstallAsync()
    {
        var installDir = InstallDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(installDir))
            throw new InvalidOperationException("インストール先フォルダを指定してください。");

        bool createDesktop = DesktopShortcutCheck.IsChecked == true;
        bool createStartMenu = StartMenuCheck.IsChecked == true;
        bool assocTorrent = AssocTorrentCheck.IsChecked == true;
        bool assocMagnet = AssocMagnetCheck.IsChecked == true;
        bool launchAfter = LaunchAfterCheck.IsChecked == true;

        StatusText.Text = "ファイルを展開しています...";
        ProgressBar.Value = 20;

        await Task.Run(() =>
        {
            Directory.CreateDirectory(installDir);

            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("TorrentPayload.zip")
                ?? throw new InvalidOperationException("インストーラパッケージ (TorrentPayload.zip) が見つかりません。");

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            archive.ExtractToDirectory(installDir, overwriteFiles: true);

            // Copy self as Uninstall.exe
            if (Environment.ProcessPath is { } selfExe && File.Exists(selfExe))
            {
                var uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
                if (!string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
                    File.Copy(selfExe, uninstallerPath, overwrite: true);
            }
        });

        var exePath = Path.Combine(installDir, "Torrent.exe");
        var iconPath = Path.Combine(installDir, "Assets", "torrent.ico");
        if (!File.Exists(iconPath)) iconPath = exePath;

        StatusText.Text = "ショートカットを作成しています...";
        ProgressBar.Value = 55;

        if (createDesktop)
        {
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Torrent.lnk");
            CreateShortcut(desktopLnk, exePath, installDir, iconPath, "Torrent — 自作セキュア BitTorrent クライアント");
        }

        if (createStartMenu)
        {
            var startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
            Directory.CreateDirectory(startDir);
            CreateShortcut(Path.Combine(startDir, "Torrent.lnk"), exePath, installDir, iconPath, "Torrent — 自作セキュア BitTorrent クライアント");
            CreateShortcut(Path.Combine(startDir, "Torrent をアンインストール.lnk"), Path.Combine(installDir, "Uninstall.exe"), installDir, iconPath, "Torrent をアンインストール", "--uninstall");
        }

        StatusText.Text = "ファイル関連付け・アンインストーラを登録しています...";
        ProgressBar.Value = 80;

        if (assocTorrent) RegisterTorrentAssociation(exePath, iconPath);
        if (assocMagnet) RegisterMagnetAssociation(exePath, iconPath);
        RegisterUninstaller(installDir, exePath, iconPath);

        ProgressBar.Value = 100;
        StatusText.Text = $"インストールが完了しました ({installDir})";

        if (launchAfter && File.Exists(exePath))
        {
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true, WorkingDirectory = installDir });
        }
    }

    private async Task RunUninstallAsync()
    {
        StatusText.Text = "ショートカットとレジストリ登録を削除しています...";
        ProgressBar.Value = 35;

        string? installDir = null;
        using (var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath))
        {
            installDir = key?.GetValue("InstallLocation") as string;
        }
        installDir ??= AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        await Task.Run(() =>
        {
            // Remove shortcuts
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Torrent.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

            var startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
            if (Directory.Exists(startDir)) Directory.Delete(startDir, recursive: true);

            // Remove registry entries
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Torrent.TorrentFile", throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\magnet", throwOnMissingSubKey: false);
            using (var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                runKey?.DeleteValue(AppName, throwOnMissingValue: false);
            }
        });

        ProgressBar.Value = 85;
        StatusText.Text = "インストールフォルダのクリーンアップを予約しています...";

        // Schedule delayed folder removal after Uninstall.exe exits
        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 > nul && rmdir /s /q \"{installDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }

        ProgressBar.Value = 100;
        StatusText.Text = "アンインストールが完了しました。";
    }

    private static void RegisterTorrentAssociation(string exePath, string iconPath)
    {
        using (var ext = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.torrent"))
            ext.SetValue(string.Empty, "Torrent.TorrentFile");

        using (var prog = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Torrent.TorrentFile"))
            prog.SetValue(string.Empty, "BitTorrent File");

        using (var icon = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Torrent.TorrentFile\DefaultIcon"))
            icon.SetValue(string.Empty, $"\"{iconPath}\",0");

        using (var cmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Torrent.TorrentFile\shell\open\command"))
            cmd.SetValue(string.Empty, $"\"{exePath}\" \"%1\"");
    }

    private static void RegisterMagnetAssociation(string exePath, string iconPath)
    {
        using (var mag = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet"))
        {
            mag.SetValue(string.Empty, "URL:Magnet URI");
            mag.SetValue("URL Protocol", string.Empty);
        }

        using (var icon = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet\DefaultIcon"))
            icon.SetValue(string.Empty, $"\"{iconPath}\",0");

        using (var cmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet\shell\open\command"))
            cmd.SetValue(string.Empty, $"\"{exePath}\" \"%1\"");
    }

    private static void RegisterUninstaller(string installDir, string exePath, string iconPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath);
        key.SetValue("DisplayName", AppName);
        key.SetValue("DisplayVersion", AppVersion);
        key.SetValue("Publisher", "pfutoz");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", iconPath);
        key.SetValue("UninstallString", $"\"{Path.Combine(installDir, "Uninstall.exe")}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description, string arguments = "")
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;
        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell is null) return;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDir;
        shortcut.IconLocation = iconPath;
        shortcut.Description = description;
        if (!string.IsNullOrEmpty(arguments))
            shortcut.Arguments = arguments;
        shortcut.Save();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
