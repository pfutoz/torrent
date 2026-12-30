using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Trrent.Core.Config;
using Trrent.Core.Network;

namespace Trrent.App.Dialogs;

public partial class SettingsDialog : Window
{
    private readonly AppSettings _editing;
    private readonly List<NicOption> _nicOptions = new();
    private readonly System.Windows.Controls.Button[,] _scheduleButtons = new System.Windows.Controls.Button[7, 24];

    private sealed record NicOption(string Id, string Name, string Display)
    {
        public override string ToString() => Display;
    }

    public AppSettings ResultSettings => _editing;

    public SettingsDialog(AppSettings current)
    {
        InitializeComponent();
        _editing = current.Clone();

        EncryptionCombo.ItemsSource = new[]
        {
            new KeyValuePair<EncryptionMode, string>(EncryptionMode.Forced, "MSE 強制（平文ピアを完全に拒否・最高セキュリティ）"),
            new KeyValuePair<EncryptionMode, string>(EncryptionMode.Preferred, "MSE 優先（暗号化優先、非対応ピアのみ平文）"),
            new KeyValuePair<EncryptionMode, string>(EncryptionMode.Plaintext, "平文許可（暗号化なし）")
        };
        EncryptionCombo.DisplayMemberPath = "Value";
        EncryptionCombo.SelectedValuePath = "Key";

        PopulateAdapters();
        BuildScheduleGrid();
        LoadValuesToUi();
    }

    private void PopulateAdapters()
    {
        _nicOptions.Clear();
        _nicOptions.Add(new NicOption(string.Empty, string.Empty, "（自動 / すべてのネットワークインターフェース）"));
        foreach (var nic in NetworkGuard.GetAvailableAdapters())
            _nicOptions.Add(new NicOption(nic.Id, nic.Name, nic.DisplayName));

        NicCombo.ItemsSource = null;
        NicCombo.ItemsSource = _nicOptions;

        var selected = _nicOptions.FirstOrDefault(o => string.Equals(o.Id, _editing.BoundInterfaceId, StringComparison.OrdinalIgnoreCase))
                       ?? _nicOptions[0];
        NicCombo.SelectedItem = selected;
    }

    private void BuildScheduleGrid()
    {
        ScheduleGridContainer.Children.Clear();
        ScheduleGridContainer.RowDefinitions.Clear();
        ScheduleGridContainer.ColumnDefinitions.Clear();

        ScheduleGridContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        for (int h = 0; h < 24; h++)
            ScheduleGridContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });

        ScheduleGridContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        for (int d = 0; d < 7; d++)
            ScheduleGridContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });

        for (int h = 0; h < 24; h++)
        {
            var tb = new TextBlock
            {
                Text = h.ToString("D2"),
                FontSize = 10,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184))
            };
            Grid.SetRow(tb, 0);
            Grid.SetColumn(tb, h + 1);
            ScheduleGridContainer.Children.Add(tb);
        }

        string[] days = { "日", "月", "火", "水", "木", "金", "土" };
        for (int d = 0; d < 7; d++)
        {
            var dayLbl = new TextBlock
            {
                Text = days[d],
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            Grid.SetRow(dayLbl, d + 1);
            Grid.SetColumn(dayLbl, 0);
            ScheduleGridContainer.Children.Add(dayLbl);

            for (int h = 0; h < 24; h++)
            {
                int day = d, hour = h;
                var btn = new System.Windows.Controls.Button
                {
                    Margin = new Thickness(1),
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    ToolTip = $"{days[d]}曜 {h:D2}:00"
                };
                btn.Click += (_, _) =>
                {
                    int cur = _editing.ScheduleGrid[day][hour];
                    _editing.ScheduleGrid[day][hour] = (cur + 1) % 3;
                    UpdateScheduleCellColor(day, hour);
                };
                _scheduleButtons[d, h] = btn;
                UpdateScheduleCellColor(d, h);
                Grid.SetRow(btn, d + 1);
                Grid.SetColumn(btn, h + 1);
                ScheduleGridContainer.Children.Add(btn);
            }
        }
    }

    private void UpdateScheduleCellColor(int d, int h)
    {
        int mode = _editing.ScheduleGrid[d][h];
        _scheduleButtons[d, h].Background = mode switch
        {
            1 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11)), // Alt
            2 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68)),  // Paused
            _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 197, 94))   // Normal
        };
    }

    private void LoadValuesToUi()
    {
        SavePathBox.Text = _editing.SavePath;
        AutoStartCheck.IsChecked = _editing.AutoStartWithWindows;
        ShowAddDialogCheck.IsChecked = _editing.ShowAddTorrentDialog;
        MinimizeToTrayCheck.IsChecked = _editing.MinimizeToTray;
        MaxActiveDlBox.Text = _editing.MaxActiveDownloads.ToString();
        MaxActiveSeedBox.Text = _editing.MaxActiveSeeding.ToString();

        ListenPortBox.Text = _editing.ListenPort.ToString();
        MaxGlobalConnBox.Text = _editing.MaxGlobalConnections.ToString();
        MaxPerTorrentConnBox.Text = _editing.MaxConnectionsPerTorrent.ToString();
        MaxUploadSlotsBox.Text = _editing.MaxUploadSlots.ToString();
        RequestQueueDepthBox.Text = _editing.RequestQueueDepth.ToString();
        DiskCacheMbBox.Text = _editing.DiskCacheSizeMb.ToString();
        PreallocateCheck.IsChecked = _editing.PreallocateFiles;
        SequentialDefaultCheck.IsChecked = _editing.SequentialByDefault;

        GlobalDlBox.Text = _editing.GlobalDownloadLimitKBps.ToString();
        GlobalUlBox.Text = _editing.GlobalUploadLimitKBps.ToString();
        AltDlBox.Text = _editing.AltDownloadLimitKBps.ToString();
        AltUlBox.Text = _editing.AltUploadLimitKBps.ToString();
        ScheduleEnabledCheck.IsChecked = _editing.ScheduleEnabled;

        KillSwitchCheck.IsChecked = _editing.KillSwitchEnabled;
        EncryptionCombo.SelectedValue = _editing.EncryptionMode;
        PeerIdPrefixBox.Text = _editing.CustomPeerIdPrefix;
        AnonymousModeCheck.IsChecked = _editing.AnonymousMode;
        EnableDhtCheck.IsChecked = _editing.EnableDht;
        EnablePexCheck.IsChecked = _editing.EnablePex;

        var dht = _editing.Dht;
        DhtAggressiveCheck.IsChecked = dht.AggressiveLookups;
        DhtEnforceNodeIdCheck.IsChecked = dht.EnforceNodeId;
        DhtExtendedRtCheck.IsChecked = dht.ExtendedRoutingTable;
        DhtIgnoreDarkCheck.IsChecked = dht.IgnoreDarkInternet;
        DhtPrivacyCheck.IsChecked = dht.PrivacyLookups;
        DhtReadOnlyCheck.IsChecked = dht.ReadOnly;
        DhtRestrictRtCheck.IsChecked = dht.RestrictRoutingIps;
        DhtRestrictSearchCheck.IsChecked = dht.RestrictSearchIps;

        DhtBranchingBox.Text = dht.SearchBranching.ToString();
        DhtMaxPeersBox.Text = dht.MaxPeers.ToString();
        DhtMaxPeersReplyBox.Text = dht.MaxPeersReply.ToString();
        DhtMaxTorrentsBox.Text = dht.MaxTorrents.ToString();
        DhtMaxItemsBox.Text = dht.MaxDhtItems.ToString();
        DhtMaxFailBox.Text = dht.MaxFailCount.ToString();
        DhtBlockRateBox.Text = dht.BlockRatelimit.ToString();
        DhtBlockTimeoutBox.Text = dht.BlockTimeout.ToString();
        DhtItemLifeBox.Text = dht.ItemLifetime.ToString();
        DhtMaxSearchReplyBox.Text = dht.MaxTorrentSearchReply.ToString();
    }

    private void BrowseSavePath_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = SavePathBox.Text };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            SavePathBox.Text = dlg.SelectedPath;
    }

    private void RefreshNic_Click(object sender, RoutedEventArgs e) => PopulateAdapters();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _editing.SavePath = SavePathBox.Text.Trim();
        _editing.AutoStartWithWindows = AutoStartCheck.IsChecked == true;
        _editing.ShowAddTorrentDialog = ShowAddDialogCheck.IsChecked == true;
        _editing.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _editing.MaxActiveDownloads = ParseInt(MaxActiveDlBox.Text, _editing.MaxActiveDownloads, 1, 500);
        _editing.MaxActiveSeeding = ParseInt(MaxActiveSeedBox.Text, _editing.MaxActiveSeeding, 1, 500);

        _editing.ListenPort = ParseInt(ListenPortBox.Text, _editing.ListenPort, 1024, 65535);
        _editing.MaxGlobalConnections = ParseInt(MaxGlobalConnBox.Text, _editing.MaxGlobalConnections, 10, 5000);
        _editing.MaxConnectionsPerTorrent = ParseInt(MaxPerTorrentConnBox.Text, _editing.MaxConnectionsPerTorrent, 4, 1000);
        _editing.MaxUploadSlots = ParseInt(MaxUploadSlotsBox.Text, _editing.MaxUploadSlots, 1, 200);
        _editing.RequestQueueDepth = ParseInt(RequestQueueDepthBox.Text, _editing.RequestQueueDepth, 4, 128);
        _editing.DiskCacheSizeMb = ParseInt(DiskCacheMbBox.Text, _editing.DiskCacheSizeMb, 8, 4096);
        _editing.PreallocateFiles = PreallocateCheck.IsChecked == true;
        _editing.SequentialByDefault = SequentialDefaultCheck.IsChecked == true;

        _editing.GlobalDownloadLimitKBps = ParseInt(GlobalDlBox.Text, _editing.GlobalDownloadLimitKBps, 0, 1_000_000);
        _editing.GlobalUploadLimitKBps = ParseInt(GlobalUlBox.Text, _editing.GlobalUploadLimitKBps, 0, 1_000_000);
        _editing.AltDownloadLimitKBps = ParseInt(AltDlBox.Text, _editing.AltDownloadLimitKBps, 1, 1_000_000);
        _editing.AltUploadLimitKBps = ParseInt(AltUlBox.Text, _editing.AltUploadLimitKBps, 1, 1_000_000);
        _editing.ScheduleEnabled = ScheduleEnabledCheck.IsChecked == true;

        if (NicCombo.SelectedItem is NicOption nic)
        {
            _editing.BoundInterfaceId = nic.Id;
            _editing.BoundInterfaceName = nic.Name;
        }
        _editing.KillSwitchEnabled = KillSwitchCheck.IsChecked == true;
        if (EncryptionCombo.SelectedValue is EncryptionMode em)
            _editing.EncryptionMode = em;
        _editing.CustomPeerIdPrefix = PeerIdPrefixBox.Text.Trim();
        _editing.AnonymousMode = AnonymousModeCheck.IsChecked == true;
        _editing.EnableDht = EnableDhtCheck.IsChecked == true;
        _editing.EnablePex = EnablePexCheck.IsChecked == true;

        var dht = _editing.Dht;
        dht.AggressiveLookups = DhtAggressiveCheck.IsChecked == true;
        dht.EnforceNodeId = DhtEnforceNodeIdCheck.IsChecked == true;
        dht.ExtendedRoutingTable = DhtExtendedRtCheck.IsChecked == true;
        dht.IgnoreDarkInternet = DhtIgnoreDarkCheck.IsChecked == true;
        dht.PrivacyLookups = DhtPrivacyCheck.IsChecked == true;
        dht.ReadOnly = DhtReadOnlyCheck.IsChecked == true;
        dht.RestrictRoutingIps = DhtRestrictRtCheck.IsChecked == true;
        dht.RestrictSearchIps = DhtRestrictSearchCheck.IsChecked == true;

        dht.SearchBranching = ParseInt(DhtBranchingBox.Text, dht.SearchBranching, 1, 32);
        dht.MaxPeers = ParseInt(DhtMaxPeersBox.Text, dht.MaxPeers, 32, 5000);
        dht.MaxPeersReply = ParseInt(DhtMaxPeersReplyBox.Text, dht.MaxPeersReply, 10, 500);
        dht.MaxTorrents = ParseInt(DhtMaxTorrentsBox.Text, dht.MaxTorrents, 100, 10000);
        dht.MaxDhtItems = ParseInt(DhtMaxItemsBox.Text, dht.MaxDhtItems, 50, 5000);
        dht.MaxFailCount = ParseInt(DhtMaxFailBox.Text, dht.MaxFailCount, 1, 100);
        dht.BlockRatelimit = ParseInt(DhtBlockRateBox.Text, dht.BlockRatelimit, 1, 100);
        dht.BlockTimeout = ParseInt(DhtBlockTimeoutBox.Text, dht.BlockTimeout, 10, 3600);
        dht.ItemLifetime = ParseInt(DhtItemLifeBox.Text, dht.ItemLifetime, 0, 86400);
        dht.MaxTorrentSearchReply = ParseInt(DhtMaxSearchReplyBox.Text, dht.MaxTorrentSearchReply, 1, 200);

        DialogResult = true;
        Close();
    }

    private static int ParseInt(string text, int fallback, int min, int max) =>
        int.TryParse(text.Trim(), out int v) ? Math.Clamp(v, min, max) : fallback;

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
