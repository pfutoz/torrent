using System.Windows;
using Torrent.Core.Protocol;

namespace Torrent.App.Dialogs;

public sealed class AddFileRow
{
    public int Index { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public FilePriority Priority { get; set; } = FilePriority.Normal;
}

public partial class AddTorrentDialog : Window
{
    private readonly TorrentMetadata? _metadata;
    private readonly List<AddFileRow> _rows = new();

    public string SelectedSavePath => SavePathBox.Text.Trim();
    public bool SequentialDownload => SequentialCheck.IsChecked == true;
    public bool AutoStart => AutoStartCheck.IsChecked == true;
    public MagnetLink? ParsedMagnet { get; private set; }

    public AddTorrentDialog(TorrentMetadata metadata, string defaultSavePath, bool defaultSequential)
    {
        InitializeComponent();
        _metadata = metadata;
        TitleHeader.Text = $".torrent の追加: {metadata.Name}";
        SavePathBox.Text = defaultSavePath;
        SequentialCheck.IsChecked = defaultSequential;
        PriorityColumn.ItemsSource = Enum.GetValues<FilePriority>();

        MetaSummaryText.Text = $"合計サイズ: {FormatHelper.FormatBytes(metadata.TotalLength)} / {metadata.Files.Count} ファイル / {metadata.PieceCount} ピース ({FormatHelper.FormatBytes(metadata.PieceLength)})";

        foreach (var f in metadata.Files)
        {
            _rows.Add(new AddFileRow
            {
                Index = f.Index,
                RelativePath = f.RelativePath,
                SizeText = FormatHelper.FormatBytes(f.Length),
                Priority = f.Priority
            });
        }
        FilesGrid.ItemsSource = _rows;
    }

    public AddTorrentDialog(string defaultSavePath, bool defaultSequential, string? initialMagnet = null)
    {
        InitializeComponent();
        TitleHeader.Text = "Magnet リンクを追加";
        MagnetPanel.Visibility = Visibility.Visible;
        FilesPanel.Visibility = Visibility.Collapsed;
        Height = 290;
        SavePathBox.Text = defaultSavePath;
        SequentialCheck.IsChecked = defaultSequential;
        if (!string.IsNullOrWhiteSpace(initialMagnet))
            MagnetUriBox.Text = initialMagnet;
    }

    private void BrowseSavePath_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = SavePathBox.Text,
            Description = "ダウンロード保存先フォルダを選択"
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            SavePathBox.Text = dlg.SelectedPath;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SelectedSavePath))
        {
            System.Windows.MessageBox.Show("保存先フォルダを指定してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_metadata is not null)
        {
            foreach (var row in _rows)
                _metadata.Files[row.Index].Priority = row.Priority;
        }
        else
        {
            if (!MagnetLink.TryParse(MagnetUriBox.Text, out var magnet) || magnet is null)
            {
                System.Windows.MessageBox.Show("有効な Magnet URI (magnet:?xt=urn:btih:...) を入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ParsedMagnet = magnet;
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
