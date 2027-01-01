using System.Net;
using System.Text;
using Torrent.Core.Bencode;
using Torrent.Core.Config;

namespace Torrent.Core.Migration;

public sealed record MigratedItem(string Category, string Key, string OldValue, string NewValue);
public sealed record SkippedItem(string Key, string Reason);

public sealed class MigrationReport
{
    public string SourceDirectory { get; init; } = string.Empty;
    public bool FoundSettingsDat { get; set; }
    public bool FoundSesState { get; set; }
    public List<MigratedItem> ImportedItems { get; } = new();
    public List<SkippedItem> SkippedItems { get; } = new();
    public List<string> ImportedDhtNodes { get; } = new();
    public AppSettings PreviewSettings { get; set; } = new();
}

/// <summary>
/// uTorrent Web の settings.dat および .ses_state を「読み取り専用」で解析し、
/// 広告・アナリティクス・暗号資産ウォレット等の不要キーを安全に除外しつつ設定を移行するインポーター。
/// </summary>
public static class UtorrentWebImporter
{
    private static readonly string[] TelemetryPrefixes =
    {
        "bg_install_", "bg_task_", "prev_", "count_", "deleted_torrents_",
        "total_deleted_", "stats_timestamp", "reset_", "update_"
    };

    public static string DefaultUtorrentWebDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "uTorrent Web");

    public static MigrationReport Inspect(AppSettings currentSettings, string? utWebDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(utWebDir) ? DefaultUtorrentWebDir : utWebDir;
        var preview = currentSettings.Clone();
        var report = new MigrationReport
        {
            SourceDirectory = dir,
            PreviewSettings = preview
        };

        var settingsPath = Path.Combine(dir, "settings.dat");
        if (File.Exists(settingsPath))
        {
            report.FoundSettingsDat = true;
            byte[] raw;
            using (var fs = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                raw = new byte[fs.Length];
                fs.ReadExactly(raw);
            }

            if (BencodeCodec.Decode(raw) is BDict root)
            {
                ParseRootSettings(root, currentSettings, preview, report);
            }
        }

        var sesStatePath = Path.Combine(dir, ".ses_state");
        if (File.Exists(sesStatePath))
        {
            report.FoundSesState = true;
            try
            {
                byte[] raw;
                using (var fs = new FileStream(sesStatePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    raw = new byte[fs.Length];
                    fs.ReadExactly(raw);
                }

                if (BencodeCodec.Decode(raw) is BDict sesRoot &&
                    sesRoot.TryGetDict("dht state", out var dhtState) &&
                    dhtState.TryGetBytes("nodes", out var nodesBlob))
                {
                    ExtractCompactDhtNodes(nodesBlob, report.ImportedDhtNodes);
                    if (report.ImportedDhtNodes.Count > 0)
                    {
                        report.ImportedItems.Add(new MigratedItem(
                            "DHT",
                            ".ses_state / dht nodes",
                            $"{currentSettings.DhtBootstrapNodes.Count} nodes",
                            $"+{report.ImportedDhtNodes.Count} warm-start nodes"));
                        foreach (var node in report.ImportedDhtNodes.Take(32))
                        {
                            if (!preview.DhtBootstrapNodes.Contains(node))
                                preview.DhtBootstrapNodes.Add(node);
                        }
                    }
                }
            }
            catch
            {
                // Ignore corrupt or unreadable .ses_state
            }
        }

        return report;
    }

    private static void ParseRootSettings(BDict root, AppSettings current, AppSettings target, MigrationReport report)
    {
        foreach (var kv in root.Entries)
        {
            var key = Encoding.UTF8.GetString(kv.Key);
            if (TelemetryPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                report.SkippedItems.Add(new SkippedItem(key, "テレメトリ / 統計 / バックグラウンド更新（安全のため除外）"));
                continue;
            }

            switch (key)
            {
                case "save_path" when kv.Value is BBytes bb:
                {
                    var savePath = bb.AsUtf8();
                    if (!string.IsNullOrWhiteSpace(savePath))
                    {
                        report.ImportedItems.Add(new MigratedItem("一般", "保存先フォルダ (save_path)", current.SavePath, savePath));
                        target.SavePath = savePath;
                    }
                    break;
                }
                case "autostart" when kv.Value is BInt bi:
                {
                    bool auto = bi.Value != 0;
                    report.ImportedItems.Add(new MigratedItem("一般", "Windows起動時に自動起動 (autostart)", current.AutoStartWithWindows.ToString(), auto.ToString()));
                    target.AutoStartWithWindows = auto;
                    break;
                }
                case "gui.show_add_torrent_dialog" when kv.Value is BInt bi:
                {
                    bool show = bi.Value != 0;
                    report.ImportedItems.Add(new MigratedItem("一般", "トレント追加ダイアログ表示", current.ShowAddTorrentDialog.ToString(), show.ToString()));
                    target.ShowAddTorrentDialog = show;
                    break;
                }
                case "active_seeding_torrents" when kv.Value is BInt bi && bi.Value > 0:
                {
                    int val = (int)Math.Clamp(bi.Value, 1, 500);
                    report.ImportedItems.Add(new MigratedItem("一般", "最大同時シード数", current.MaxActiveSeeding.ToString(), val.ToString()));
                    target.MaxActiveSeeding = val;
                    break;
                }
                case "settings" when kv.Value is BDict libSettings:
                {
                    ParseLibtorrentSettingsPack(libSettings, current, target, report);
                    break;
                }
                case "dht" when kv.Value is BDict dhtDict:
                {
                    ParseDhtSettings(dhtDict, current.Dht, target.Dht, report);
                    break;
                }
                case "dht state" when kv.Value is BDict dhtStateDict:
                {
                    if (dhtStateDict.TryGetBytes("nodes", out var nodesBlob))
                    {
                        ExtractCompactDhtNodes(nodesBlob, report.ImportedDhtNodes);
                    }
                    break;
                }
            }
        }
    }

    private static void ParseLibtorrentSettingsPack(BDict pack, AppSettings current, AppSettings target, MigrationReport report)
    {
        if (pack.TryGetInt("cache_size", out long cacheBlocks) && cacheBlocks > 0)
        {
            // libtorrent cache_size is in 16 KiB blocks
            int mb = (int)Math.Clamp((cacheBlocks * 16) / 1024, 16, 2048);
            report.ImportedItems.Add(new MigratedItem("パフォーマンス", "ディスクキャッシュ (cache_size)", $"{current.DiskCacheSizeMb} MB", $"{mb} MB ({cacheBlocks} blocks)"));
            target.DiskCacheSizeMb = mb;
        }

        if (pack.TryGetInt("alert_queue_size", out long alertQueue) && alertQueue > 0)
        {
            int val = (int)Math.Clamp(alertQueue, 1000, 1_000_000);
            report.ImportedItems.Add(new MigratedItem("パフォーマンス", "イベントキューサイズ (alert_queue_size)", current.AlertQueueSize.ToString(), val.ToString()));
            target.AlertQueueSize = val;
        }

        if (pack.TryGetInt("download_rate_limit", out long dlLimit) && dlLimit >= 0)
        {
            int kbps = (int)(dlLimit / 1024);
            report.ImportedItems.Add(new MigratedItem("帯域", "最大ダウンロード速度", $"{current.GlobalDownloadLimitKBps} KB/s", $"{kbps} KB/s"));
            target.GlobalDownloadLimitKBps = kbps;
        }

        if (pack.TryGetInt("upload_rate_limit", out long ulLimit) && ulLimit >= 0)
        {
            int kbps = (int)(ulLimit / 1024);
            report.ImportedItems.Add(new MigratedItem("帯域", "最大アップロード速度", $"{current.GlobalUploadLimitKBps} KB/s", $"{kbps} KB/s"));
            target.GlobalUploadLimitKBps = kbps;
        }

        if (pack.TryGetInt("connections_limit", out long connLimit) && connLimit > 0)
        {
            int val = (int)Math.Clamp(connLimit, 10, 5000);
            report.ImportedItems.Add(new MigratedItem("接続", "グローバル最大接続数", current.MaxGlobalConnections.ToString(), val.ToString()));
            target.MaxGlobalConnections = val;
        }

        if (pack.TryGetInt("unchoke_slots_limit", out long uploadSlots) && uploadSlots > 0)
        {
            int val = (int)Math.Clamp(uploadSlots, 1, 200);
            report.ImportedItems.Add(new MigratedItem("接続", "最大アップロードスロット数", current.MaxUploadSlots.ToString(), val.ToString()));
            target.MaxUploadSlots = val;
        }

        if (pack.TryGetInt("active_downloads", out long activeDl) && activeDl > 0)
        {
            int val = (int)Math.Clamp(activeDl, 1, 500);
            report.ImportedItems.Add(new MigratedItem("一般", "最大同時ダウンロード数", current.MaxActiveDownloads.ToString(), val.ToString()));
            target.MaxActiveDownloads = val;
        }

        if (pack.TryGetInt("out_enc_policy", out long encPolicy))
        {
            // libtorrent: 0 = forced, 1 = enabled (preferred), 2 = disabled
            var mode = encPolicy switch
            {
                0 => EncryptionMode.Forced,
                1 => EncryptionMode.Preferred,
                _ => EncryptionMode.Plaintext
            };
            report.ImportedItems.Add(new MigratedItem("セキュリティ", "暗号化ポリシー (out_enc_policy)", current.EncryptionMode.ToString(), mode.ToString()));
            target.EncryptionMode = mode;
        }

        if (pack.TryGetString("peer_fingerprint", out var fp) && !string.IsNullOrWhiteSpace(fp))
        {
            report.SkippedItems.Add(new SkippedItem($"settings.peer_fingerprint ({fp})", "uTorrent識別子のためプライバシー保護上スキップ（匿名モード維持）"));
        }

        if (pack.TryGetInt("enable_dht", out long enableDht))
        {
            bool b = enableDht != 0;
            report.ImportedItems.Add(new MigratedItem("DHT", "DHT 有効化", current.EnableDht.ToString(), b.ToString()));
            target.EnableDht = b;
        }
    }

    private static void ParseDhtSettings(BDict dht, DhtSettings current, DhtSettings target, MigrationReport report)
    {
        void MapBool(string key, Func<DhtSettings, bool> getter, Action<DhtSettings, bool> setter)
        {
            if (dht.TryGetInt(key, out long v))
            {
                bool b = v != 0;
                report.ImportedItems.Add(new MigratedItem("DHT詳細", key, getter(current).ToString(), b.ToString()));
                setter(target, b);
            }
        }

        void MapInt(string key, Func<DhtSettings, int> getter, Action<DhtSettings, int> setter)
        {
            if (dht.TryGetInt(key, out long v))
            {
                int iv = (int)Math.Clamp(v, 0, int.MaxValue);
                report.ImportedItems.Add(new MigratedItem("DHT詳細", key, getter(current).ToString(), iv.ToString()));
                setter(target, iv);
            }
        }

        MapBool("aggressive_lookups", d => d.AggressiveLookups, (d, v) => d.AggressiveLookups = v);
        MapInt("block_ratelimit", d => d.BlockRatelimit, (d, v) => d.BlockRatelimit = v);
        MapInt("block_timeout", d => d.BlockTimeout, (d, v) => d.BlockTimeout = v);
        MapBool("enforce_node_id", d => d.EnforceNodeId, (d, v) => d.EnforceNodeId = v);
        MapBool("extended_routing_table", d => d.ExtendedRoutingTable, (d, v) => d.ExtendedRoutingTable = v);
        MapBool("ignore_dark_internet", d => d.IgnoreDarkInternet, (d, v) => d.IgnoreDarkInternet = v);
        MapInt("item_lifetime", d => d.ItemLifetime, (d, v) => d.ItemLifetime = v);
        MapInt("max_dht_items", d => d.MaxDhtItems, (d, v) => d.MaxDhtItems = v);
        MapInt("max_fail_count", d => d.MaxFailCount, (d, v) => d.MaxFailCount = v);
        MapInt("max_peers", d => d.MaxPeers, (d, v) => d.MaxPeers = v);
        MapInt("max_peers_reply", d => d.MaxPeersReply, (d, v) => d.MaxPeersReply = v);
        MapInt("max_torrent_search_reply", d => d.MaxTorrentSearchReply, (d, v) => d.MaxTorrentSearchReply = v);
        MapInt("max_torrents", d => d.MaxTorrents, (d, v) => d.MaxTorrents = v);
        MapBool("privacy_lookups", d => d.PrivacyLookups, (d, v) => d.PrivacyLookups = v);
        MapBool("read_only", d => d.ReadOnly, (d, v) => d.ReadOnly = v);
        MapBool("restrict_routing_ips", d => d.RestrictRoutingIps, (d, v) => d.RestrictRoutingIps = v);
        MapBool("restrict_search_ips", d => d.RestrictSearchIps, (d, v) => d.RestrictSearchIps = v);
        MapInt("search_branching", d => d.SearchBranching, (d, v) => d.SearchBranching = v);
    }

    private static void ExtractCompactDhtNodes(byte[] blob, List<string> target)
    {
        // Compact node info: 20-byte NodeID + 4-byte IPv4 + 2-byte Port = 26 bytes
        for (int i = 0; i + 26 <= blob.Length && target.Count < 64; i += 26)
        {
            var ip = new IPAddress(blob.AsSpan(i + 20, 4));
            int port = (blob[i + 24] << 8) | blob[i + 25];
            if (port > 0 && !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any))
            {
                var ep = $"{ip}:{port}";
                if (!target.Contains(ep))
                    target.Add(ep);
            }
        }
    }
}
