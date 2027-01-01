using System.Diagnostics;
using System.Windows;
using Torrent.Core.Update;

namespace Torrent.App.Dialogs;

/// <summary>
/// 新バージョン検出時にリリースノートを表示し、公式 GitHub Releases から
/// TorrentSetup.exe をダウンロード・起動するアップデートダイアログ。
/// </summary>
public partial class UpdateDialog : Window
{
    private readonly AutoUpdater _updater;
    private readonly UpdateInfo _info;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>インストーラ起動のためアプリ終了が必要か。</summary>
    public bool ShouldExitForUpdate { get; private set; }

    public UpdateDialog(AutoUpdater updater, UpdateInfo info)
    {
        InitializeComponent();
        _updater = updater;
        _info = info;

        TitleText.Text = $"Torrent {info.TagName} が利用可能です";
        VersionSummaryText.Text = $"現在のバージョン: v{info.CurrentVersion.ToString(3)}  →  最新バージョン: v{info.LatestVersion.ToString(3)}";
        NotesText.Text = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "リリースノートはありません。" : info.ReleaseNotes;
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_info.InstallerDownloadUrl))
        {
            Process.Start(new ProcessStartInfo(_info.ReleasePageUrl) { UseShellExecute = true });
            Close();
            return;
        }

        UpdateButton.IsEnabled = false;
        LaterButton.IsEnabled = false;
        ProgressLabel.Text = "公式インストーラ (TorrentSetup.exe) をダウンロードしています...";

        try
        {
            var progress = new Progress<double>(pct =>
            {
                DownloadProgressBar.Value = pct;
                ProgressLabel.Text = $"ダウンロード中... {pct:0.0}%";
            });

            var installerPath = await _updater.DownloadInstallerAsync(_info, progress, _cts.Token);
            ProgressLabel.Text = "インストーラを起動しています...";

            Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true
            });

            ShouldExitForUpdate = true;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ProgressLabel.Text = $"ダウンロードに失敗しました: {ex.Message}";
            System.Windows.MessageBox.Show($"アップデートのダウンロードに失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateButton.IsEnabled = true;
            LaterButton.IsEnabled = true;
        }
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        _cts.Cancel();
        DialogResult = false;
        Close();
    }
}
