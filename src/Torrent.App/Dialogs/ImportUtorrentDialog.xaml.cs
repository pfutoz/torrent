using System.Windows;
using Torrent.Core.Config;
using Torrent.Core.Migration;

namespace Torrent.App.Dialogs;

public partial class ImportUtorrentDialog : Window
{
    private readonly AppSettings _currentSettings;
    private MigrationReport? _report;

    public AppSettings? ImportedSettings => _report?.PreviewSettings;
    public MigrationReport? Report => _report;

    public ImportUtorrentDialog(AppSettings currentSettings)
    {
        InitializeComponent();
        _currentSettings = currentSettings;
        SourceDirBox.Text = UtorrentWebImporter.DefaultUtorrentWebDir;
        LoadPreview();
    }

    private void LoadPreview()
    {
        _report = UtorrentWebImporter.Inspect(_currentSettings, SourceDirBox.Text.Trim());
        ImportedGrid.ItemsSource = _report.ImportedItems;
        SkippedGrid.ItemsSource = _report.SkippedItems;

        if (!_report.FoundSettingsDat)
        {
            ImportHeaderText.Text = "⚠ settings.dat が見つかりませんでした。フォルダを確認してください。";
            ApplyButton.IsEnabled = false;
        }
        else
        {
            ImportHeaderText.Text = $"✓ 引き継ぐ設定項目: {_report.ImportedItems.Count} 件 (settings.dat 検出済" +
                                    (_report.FoundSesState ? " / .ses_state 検出済)" : ")");
            ApplyButton.IsEnabled = _report.ImportedItems.Count > 0;
        }

        SkippedHeaderText.Text = $"🛡 安全のため除外するテレメトリ・広告・不要キー: {_report.SkippedItems.Count} 件";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = SourceDirBox.Text,
            Description = "uTorrent Web の設定フォルダ (settings.dat がある場所) を選択"
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            SourceDirBox.Text = dlg.SelectedPath;
            LoadPreview();
        }
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => LoadPreview();

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
