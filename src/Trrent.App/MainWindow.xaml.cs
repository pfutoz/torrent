using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Trrent.App.Dialogs;
using Trrent.Core.Audit;
using Trrent.Core.Config;
using Trrent.Core.Engine;
using Trrent.Core.Protocol;

namespace Trrent.App;

public sealed class TorrentRowViewModel
{
    public string InfoHashHex { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public double ProgressPercent { get; init; }
    public string ProgressText => $"{ProgressPercent:0.0}%";
    public string StateText { get; init; } = string.Empty;
    public string PeersText { get; init; } = string.Empty;
    public string DlSpeedText { get; init; } = string.Empty;
    public string UlSpeedText { get; init; } = string.Empty;
    public string EtaText { get; init; } = string.Empty;
    public string RatioText { get; init; } = string.Empty;
    public string SavePath { get; init; } = string.Empty;
}

public sealed class FileDetailRow
{
    public int Index { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public string ProgressText { get; init; } = string.Empty;
    public FilePriority Priority { get; set; }
    public FilePriority[] PriorityChoices => Enum.GetValues<FilePriority>();
}

public sealed class PeerDetailRow
{
    public string EndPoint { get; init; } = string.Empty;
    public string ClientName { get; init; } = string.Empty;
    public string EncryptedText { get; init; } = string.Empty;
    public string Flags { get; init; } = string.Empty;
    public string DlText { get; init; } = string.Empty;
    public string UlText { get; init; } = string.Empty;
    public string ProgressText { get; init; } = string.Empty;
    public int InFlightRequests { get; init; }
}

public partial class MainWindow : Window
{
    private readonly TorrentEngine _engine;
    private readonly DispatcherTimer _uiTimer;
    private readonly ObservableCollection<AuditEntry> _auditEntries = new();
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private string? _selectedInfoHash;
    private string? _lastInspectorInfoHash;
    private bool _forceExit;
    private bool _updatingSelectionUi;

    public MainWindow(TorrentEngine engine, bool startMinimized)
    {
        InitializeComponent();
        _engine = engine;

        foreach (var e in _engine.Audit.Snapshot())
            _auditEntries.Add(e);
        AuditLogGrid.ItemsSource = _auditEntries;
        _engine.Audit.EntryAdded += OnAuditEntryAdded;

        SetupTrayIcon();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _uiTimer.Tick += (_, _) => RefreshUi();
        _uiTimer.Start();

        RefreshUi();
        if (startMinimized)
            Hide();
    }

    private void SetupTrayIcon()
    {
        System.Drawing.Icon appIcon = SystemIcons.Shield;
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/trrent.ico"));
            if (res is not null)
            {
                using var s = res.Stream;
                appIcon = new System.Drawing.Icon(s);
            }
            else
            {
                var icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "trrent.ico");
                if (File.Exists(icoPath))
                    appIcon = new System.Drawing.Icon(icoPath);
            }
        }
        catch { }

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "Trrent — 自作セキュア BitTorrent クライアント",
            Icon = appIcon,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("ウィンドウを表示", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("ヘルプを開く", null, (_, _) => Dispatcher.Invoke(OpenHelp));
        menu.Items.Add("すべて一時停止", null, async (_, _) =>
        {
            foreach (var snap in _engine.GetAllSnapshots())
            {
                var s = _engine.GetSession(snap.InfoHashHex);
                if (s is not null) await s.PauseAsync();
            }
        });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Trrent を終了", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        _trayIcon.ContextMenuStrip = menu;
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void ExitApplication()
    {
        _forceExit = true;
        _uiTimer.Stop();
        _engine.Audit.EntryAdded -= OnAuditEntryAdded;
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        await ((App)System.Windows.Application.Current).ShutdownCleanlyAsync();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceExit && _engine.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (!_forceExit)
        {
            e.Cancel = true;
            ExitApplication();
        }
    }

    private void OnAuditEntryAdded(AuditEntry entry)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _auditEntries.Add(entry);
            while (_auditEntries.Count > 500)
                _auditEntries.RemoveAt(0);
        });
    }

    private void RefreshUi()
    {
        var snapshots = _engine.GetAllSnapshots(_selectedInfoHash);
        var rows = snapshots.Select(s => new TorrentRowViewModel
        {
            InfoHashHex = s.InfoHashHex,
            Name = s.Name,
            SizeText = s.TotalLength > 0 ? FormatHelper.FormatBytes(s.TotalLength) : "-",
            ProgressPercent = s.ProgressPercent,
            StateText = FormatHelper.FormatState(s.State),
            PeersText = $"{s.ConnectedPeers} ({s.KnownPeers})",
            DlSpeedText = FormatHelper.FormatSpeed(s.DownloadSpeedBps),
            UlSpeedText = FormatHelper.FormatSpeed(s.UploadSpeedBps),
            EtaText = FormatHelper.FormatEta(s.Eta),
            RatioText = $"{s.Ratio:0.00}",
            SavePath = s.SavePath
        }).ToList();

        _updatingSelectionUi = true;
        TorrentsGrid.ItemsSource = rows;
        if (_selectedInfoHash is not null)
        {
            var match = rows.FirstOrDefault(r => r.InfoHashHex == _selectedInfoHash);
            if (match is not null)
                TorrentsGrid.SelectedItem = match;
        }
        _updatingSelectionUi = false;

        var selectedSnap = _selectedInfoHash is not null
            ? snapshots.FirstOrDefault(s => s.InfoHashHex == _selectedInfoHash)
            : null;
        UpdateInspector(selectedSnap);
        UpdateStatusBar(snapshots);
    }

    private void UpdateInspector(TorrentSnapshot? snap)
    {
        if (snap is null)
        {
            _lastInspectorInfoHash = null;
            InfoHashText.Text = "InfoHash: トレントを選択してください";
            SavePathInfoText.Text = "保存先: -";
            TransferInfoText.Text = "転送量: -";
            PiecesInfoText.Text = "ピース: -";
            SelectedDlLimitBox.Text = string.Empty;
            SelectedUlLimitBox.Text = string.Empty;
            PieceMapCanvas.Children.Clear();
            FilesDetailGrid.ItemsSource = null;
            PeersDetailGrid.ItemsSource = null;
            TrackersDetailGrid.ItemsSource = null;
            return;
        }

        InfoHashText.Text = $"InfoHash: {snap.InfoHashHex}";
        SavePathInfoText.Text = $"保存先: {snap.SavePath}";
        TransferInfoText.Text = $"ダウンロード済: {FormatHelper.FormatBytes(snap.TotalDownloaded)}   アップロード済: {FormatHelper.FormatBytes(snap.TotalUploaded)}   共有比: {snap.Ratio:0.00}";
        PiecesInfoText.Text = $"ピース: {snap.HavePieces} / {snap.PieceCount} ({snap.ProgressPercent:0.0}%)";
        SelectedSequentialCheck.IsChecked = snap.SequentialDownload;

        // Only populate limit inputs when selection changes so 500ms refresh never overwrites user edits
        if (!string.Equals(_lastInspectorInfoHash, snap.InfoHashHex, StringComparison.OrdinalIgnoreCase))
        {
            _lastInspectorInfoHash = snap.InfoHashHex;
            SelectedDlLimitBox.Text = snap.DownloadLimitKBps.ToString();
            SelectedUlLimitBox.Text = snap.UploadLimitKBps.ToString();
        }

        DrawPieceMap(snap.PieceMap);

        FilesDetailGrid.ItemsSource = snap.Files.Select(f => new FileDetailRow
        {
            Index = f.Index,
            RelativePath = f.RelativePath,
            SizeText = FormatHelper.FormatBytes(f.Length),
            ProgressText = $"{f.ProgressPercent:0.0}%",
            Priority = f.Priority
        }).ToList();

        PeersDetailGrid.ItemsSource = snap.Peers.Select(p => new PeerDetailRow
        {
            EndPoint = p.EndPoint,
            ClientName = p.ClientName,
            EncryptedText = p.IsEncrypted ? "🔒 MSE" : "平文",
            Flags = p.Flags,
            DlText = FormatHelper.FormatSpeed(p.DownloadSpeedBps),
            UlText = FormatHelper.FormatSpeed(p.UploadSpeedBps),
            ProgressText = $"{p.ProgressPercent:0.0}%",
            InFlightRequests = p.InFlightRequests
        }).ToList();

        TrackersDetailGrid.ItemsSource = snap.Trackers;
    }

    private void DrawPieceMap(bool[]? map)
    {
        PieceMapCanvas.Children.Clear();
        if (map is null || map.Length == 0) return;

        double width = PieceMapCanvas.ActualWidth;
        double height = PieceMapCanvas.ActualHeight;
        if (width <= 1 || height <= 1) return;

        int buckets = Math.Min(map.Length, Math.Max(1, (int)(width / 2)));
        double bucketWidth = width / buckets;
        var completedBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246));

        for (int b = 0; b < buckets; b++)
        {
            int start = (int)((long)b * map.Length / buckets);
            int end = Math.Max(start + 1, (int)((long)(b + 1) * map.Length / buckets));
            int have = 0;
            for (int i = start; i < end && i < map.Length; i++)
                if (map[i]) have++;

            if (have > 0)
            {
                var rect = new System.Windows.Shapes.Rectangle
                {
                    Width = Math.Ceiling(bucketWidth),
                    Height = height,
                    Fill = completedBrush,
                    Opacity = 0.35 + 0.65 * ((double)have / (end - start))
                };
                Canvas.SetLeft(rect, b * bucketWidth);
                PieceMapCanvas.Children.Add(rect);
            }
        }
    }

    private void UpdateStatusBar(List<TorrentSnapshot> snaps)
    {
        var guard = _engine.NetworkGuard;
        if (guard.IsKillSwitchTripped)
        {
            KillSwitchBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(185, 28, 28));
            KillSwitchStatusText.Text = "⛔ KILL-SWITCH 作動中（全通信停止）";
        }
        else if (!string.IsNullOrWhiteSpace(guard.BoundInterfaceId))
        {
            KillSwitchBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(21, 128, 61));
            KillSwitchStatusText.Text = $"🛡 保護中: {guard.BoundInterfaceName} ({guard.BoundIPv4})";
        }
        else
        {
            KillSwitchBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(120, 53, 15));
            KillSwitchStatusText.Text = "⚠ NIC 未固定（設定で VPN 固定可能）";
        }

        EncryptionStatusText.Text = $"🔒 {FormatHelper.FormatEncryption(_engine.Settings.EncryptionMode)}";
        AnonStatusText.Text = _engine.Settings.AnonymousMode ? "👤 匿名 ON" : "👤 匿名 OFF";

        var mode = _engine.Bandwidth.GetEffectiveMode();
        SpeedModeButton.Content = _engine.Settings.ScheduleEnabled
            ? $"🕒 スケジュール: {mode}"
            : (_engine.Settings.UseAltSpeeds ? "🐢 帯域: 低速モード" : "⚡ 帯域: 通常");

        DhtStatusText.Text = _engine.Settings.EnableDht ? $"DHT: {_engine.Dht.NodeCount} ノード" : "DHT: OFF";
        double usedMb = _engine.DiskCache.CurrentUsageBytes / (1024.0 * 1024.0);
        CacheStatusText.Text = $"RAMキャッシュ: {usedMb:0.0} / {_engine.Settings.DiskCacheSizeMb} MB";

        double totalDl = snaps.Sum(s => s.DownloadSpeedBps);
        double totalUl = snaps.Sum(s => s.UploadSpeedBps);
        GlobalSpeedText.Text = $"↓ {FormatHelper.FormatSpeed(totalDl)}   ↑ {FormatHelper.FormatSpeed(totalUl)}";
    }

    private void TorrentsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelectionUi) return;
        if (TorrentsGrid.SelectedItem is TorrentRowViewModel row)
            _selectedInfoHash = row.InfoHashHex;
        else
            _selectedInfoHash = null;
        RefreshUi();
    }

    private void AddTorrentFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Torrent ファイル (*.torrent)|*.torrent|すべてのファイル (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
        {
            foreach (var file in dlg.FileNames)
                HandleAddTorrentFile(file);
        }
    }

    private void HandleAddTorrentFile(string path)
    {
        try
        {
            var meta = TorrentMetadata.FromFile(path);
            if (_engine.ContainsTorrent(meta.InfoHashHex))
            {
                _selectedInfoHash = meta.InfoHashHex;
                _engine.Audit.Info(AuditCategory.Engine, $"既に登録・通信中のため追加をスキップしました: {meta.Name}");
                RefreshUi();
                return;
            }

            if (_engine.Settings.ShowAddTorrentDialog)
            {
                var addDlg = new AddTorrentDialog(meta, _engine.Settings.SavePath, _engine.Settings.SequentialByDefault)
                {
                    Owner = this
                };
                if (addDlg.ShowDialog() == true)
                    _engine.AddTorrent(meta, addDlg.SelectedSavePath, addDlg.SequentialDownload, addDlg.AutoStart);
            }
            else
            {
                _engine.AddTorrent(meta);
            }
            _selectedInfoHash = meta.InfoHashHex;
            RefreshUi();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($".torrent の読み込みに失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void AddMagnet_Click(object sender, RoutedEventArgs e)
    {
        string? clip = null;
        try
        {
            var text = System.Windows.Clipboard.GetText();
            if (text.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
                clip = text;
        }
        catch { }

        var addDlg = new AddTorrentDialog(_engine.Settings.SavePath, _engine.Settings.SequentialByDefault, clip)
        {
            Owner = this
        };
        if (addDlg.ShowDialog() == true && addDlg.ParsedMagnet is not null)
        {
            if (_engine.ContainsTorrent(addDlg.ParsedMagnet.InfoHashHex))
            {
                _selectedInfoHash = addDlg.ParsedMagnet.InfoHashHex;
                _engine.Audit.Info(AuditCategory.Engine, $"既に登録・通信中のため追加をスキップしました: {addDlg.ParsedMagnet.DisplayName}");
                RefreshUi();
                return;
            }
            _engine.AddMagnet(addDlg.ParsedMagnet, addDlg.SelectedSavePath, addDlg.SequentialDownload, addDlg.AutoStart);
            _selectedInfoHash = addDlg.ParsedMagnet.InfoHashHex;
            RefreshUi();
        }
    }

    private void ImportUtorrent_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ImportUtorrentDialog(_engine.Settings) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ImportedSettings is not null)
        {
            _engine.ApplySettings(dlg.ImportedSettings, saveToDisk: true);
            _engine.Audit.Info(AuditCategory.Migration, $"uTorrent Web の設定を {dlg.Report?.ImportedItems.Count ?? 0} 件インポートしました（テレメトリ {dlg.Report?.SkippedItems.Count ?? 0} 件除外）。");
            RefreshUi();
            System.Windows.MessageBox.Show(
                $"uTorrent Web の設定を正常に引き継ぎました。\n保存先: {dlg.ImportedSettings.SavePath}",
                "インポート完了", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_engine.Settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _engine.ApplySettings(dlg.ResultSettings, saveToDisk: true);
            RefreshUi();
        }
    }

    private void ToggleSpeedMode_Click(object sender, RoutedEventArgs e)
    {
        var updated = _engine.Settings.Clone();
        if (updated.ScheduleEnabled)
            updated.ScheduleEnabled = false;
        updated.UseAltSpeeds = !updated.UseAltSpeeds;
        _engine.ApplySettings(updated, saveToDisk: true);
        RefreshUi();
    }

    private TorrentSession? GetSelectedSession() =>
        _selectedInfoHash is not null ? _engine.GetSession(_selectedInfoHash) : null;

    private void StartSelected_Click(object sender, RoutedEventArgs e)
    {
        GetSelectedSession()?.Start();
        RefreshUi();
    }

    private async void PauseSelected_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is not null) await s.PauseAsync();
        RefreshUi();
    }

    private async void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is null) return;
        if (System.Windows.MessageBox.Show($"「{s.Name}」をリストから削除しますか？（保存済みファイルは削除されません）",
            "確認", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            await _engine.RemoveTorrentAsync(s.InfoHashHex);
            _selectedInfoHash = null;
            RefreshUi();
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is null) return;
        var path = s.GetPrimaryOpenPath();
        if (Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private async void ForceRecheck_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is not null) await s.ForceRecheckAsync();
        RefreshUi();
    }

    private void ToggleSequential_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is not null) s.SequentialDownload = !s.SequentialDownload;
        RefreshUi();
    }

    private void SelectedSequential_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is not null) s.SequentialDownload = SelectedSequentialCheck.IsChecked == true;
    }

    private void ApplyPerTorrentLimit_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is null) return;

        if (!TryParseNonNegativeInt(SelectedDlLimitBox.Text, out int dl) ||
            !TryParseNonNegativeInt(SelectedUlLimitBox.Text, out int ul))
        {
            System.Windows.MessageBox.Show("DL/UL 上限は 0 以上の整数 (KB/s) で入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _engine.SetPerTorrentLimits(s.InfoHashHex, dl, ul, saveToDisk: true);
        SelectedDlLimitBox.Text = dl.ToString();
        SelectedUlLimitBox.Text = ul.ToString();
        RefreshUi();
    }

    private static bool TryParseNonNegativeInt(string raw, out int value)
    {
        var normalized = NormalizeDigits(raw);
        if (int.TryParse(normalized, out int v) && v >= 0)
        {
            value = Math.Min(v, 1_000_000);
            return true;
        }
        value = 0;
        return false;
    }

    private static string NormalizeDigits(string input)
    {
        var sb = new System.Text.StringBuilder(input.Length);
        foreach (char c in input.Trim())
        {
            if (c >= '０' && c <= '９') sb.Append((char)(c - '０' + '0'));
            else if (c is ',' or ' ' or '　') continue;
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private void CopyMagnet_Click(object sender, RoutedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is null) return;
        var uri = s.Metadata?.ToMagnetUri() ?? $"magnet:?xt=urn:btih:{s.InfoHashHex}";
        System.Windows.Clipboard.SetText(uri);
    }

    private void FilePriority_Changed(object sender, SelectionChangedEventArgs e)
    {
        var s = GetSelectedSession();
        if (s is null) return;
        if (sender is System.Windows.Controls.ComboBox cb && cb.DataContext is FileDetailRow row)
            s.SetFilePriority(row.Index, row.Priority);
    }

    private void ForceReannounce_Click(object sender, RoutedEventArgs e) =>
        GetSelectedSession()?.ForceReannounce();

    private void OpenHelp_Click(object sender, RoutedEventArgs e) => OpenHelp();

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F1)
        {
            OpenHelp();
            e.Handled = true;
        }
    }

    private void OpenHelp()
    {
        var helpPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "help.html");
        if (!File.Exists(helpPath))
        {
            System.Windows.MessageBox.Show($"ヘルプファイルが見つかりません:\n{helpPath}", "ヘルプ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(helpPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"ヘルプを開けませんでした:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string? GetSelectedFileFullPath()
    {
        var s = GetSelectedSession();
        if (s is null || s.Metadata is null || FilesDetailGrid.SelectedItem is not FileDetailRow row)
            return null;

        var rootDir = s.Metadata.IsMultiFile ? System.IO.Path.Combine(s.SavePath, s.Metadata.Name) : s.SavePath;
        return System.IO.Path.Combine(rootDir, row.RelativePath);
    }

    private void OpenSelectedFile_Click(object sender, RoutedEventArgs e)
    {
        var full = GetSelectedFileFullPath();
        if (string.IsNullOrWhiteSpace(full) || !File.Exists(full))
        {
            System.Windows.MessageBox.Show("ファイルがまだディスク上に存在しません。", "情報", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
    }

    private void RevealSelectedFile_Click(object sender, RoutedEventArgs e)
    {
        var full = GetSelectedFileFullPath();
        if (string.IsNullOrWhiteSpace(full)) return;
        if (File.Exists(full))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
        else
        {
            var dir = System.IO.Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
    }

    private void CopySelectedFilePath_Click(object sender, RoutedEventArgs e)
    {
        var full = GetSelectedFileFullPath();
        if (!string.IsNullOrWhiteSpace(full))
            System.Windows.Clipboard.SetText(full);
    }

    private void ClearAuditLog_Click(object sender, RoutedEventArgs e)
    {
        _engine.Audit.Clear();
        _auditEntries.Clear();
    }

    private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    public void ReceiveExternalArguments(string[] args)
    {
        RestoreFromTray();
        if (Topmost)
        {
            Activate();
        }
        else
        {
            Topmost = true;
            Activate();
            Topmost = false;
        }

        var targets = args.Where(a => !string.Equals(a, SingleInstanceManager.ActivateCommand, StringComparison.Ordinal)).ToArray();
        if (targets.Length > 0)
            HandleCommandLineTargets(targets);
    }

    public void HandleCommandLineTargets(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith("--", StringComparison.Ordinal))
                continue;
            if (arg.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                if (MagnetLink.TryParse(arg, out var mag) && mag is not null)
                {
                    if (_engine.ContainsTorrent(mag.InfoHashHex))
                    {
                        _selectedInfoHash = mag.InfoHashHex;
                        _engine.Audit.Info(AuditCategory.Engine, $"既に登録・通信中のため追加をスキップしました: {mag.DisplayName}");
                    }
                    else
                    {
                        _engine.AddMagnet(mag);
                        _selectedInfoHash = mag.InfoHashHex;
                    }
                    RefreshUi();
                }
            }
            else if (File.Exists(arg) && arg.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                HandleAddTorrentFile(arg);
            }
        }
    }

    private void Window_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            foreach (var f in files.Where(x => x.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)))
                HandleAddTorrentFile(f);
        }
    }
}
