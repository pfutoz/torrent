using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace Torrent.Core.Config;

/// <summary>
/// BitTorrent ピア間通信の暗号化（MSE/PE）ポリシー。
/// </summary>
public enum EncryptionMode
{
    /// <summary>暗号化を強制し、平文ピアを完全に拒否する（最高セキュリティ）。</summary>
    Forced = 0,
    /// <summary>暗号化を優先し、非対応ピアのみ平文へフォールバックする。</summary>
    Preferred = 1,
    /// <summary>暗号化を行わず平文で通信する。</summary>
    Plaintext = 2
}

/// <summary>
/// 時間帯別帯域スケジューラの各時間枠の動作モード。
/// </summary>
public enum ScheduleSlotMode
{
    /// <summary>通常速度上限を適用。</summary>
    Normal = 0,
    /// <summary>低速（代替）速度上限を適用。</summary>
    Alt = 1,
    /// <summary>スケジュールにより通信を一時停止。</summary>
    Paused = 2
}

/// <summary>
/// トレント個別のダウンロード・アップロード速度上限（KB/s）。
/// </summary>
public sealed class PerTorrentLimitConfig
{
    /// <summary>個別ダウンロード上限（KB/s、0 は無制限）。</summary>
    public int DownloadLimitKBps { get; set; }

    /// <summary>個別アップロード上限（KB/s、0 は無制限）。</summary>
    public int UploadLimitKBps { get; set; }
}

/// <summary>
/// Mainline DHT（BEP 5）の詳細チューニングパラメータ。
/// uTorrent Web（libtorrent）の dht 辞書 18 項目と 1 対 1 で対応する。
/// </summary>
public sealed class DhtSettings
{
    public bool AggressiveLookups { get; set; } = true;
    public int BlockRatelimit { get; set; } = 5;
    public int BlockTimeout { get; set; } = 300;
    public bool EnforceNodeId { get; set; } = false;
    public bool ExtendedRoutingTable { get; set; } = true;
    public bool IgnoreDarkInternet { get; set; } = true;
    public int ItemLifetime { get; set; } = 0;
    public int MaxDhtItems { get; set; } = 700;
    public int MaxFailCount { get; set; } = 20;
    public int MaxPeers { get; set; } = 500;
    public int MaxPeersReply { get; set; } = 100;
    public int MaxTorrentSearchReply { get; set; } = 20;
    public int MaxTorrents { get; set; } = 2000;
    public bool PrivacyLookups { get; set; } = false;
    public bool ReadOnly { get; set; } = false;
    public bool RestrictRoutingIps { get; set; } = true;
    public bool RestrictSearchIps { get; set; } = true;
    public int SearchBranching { get; set; } = 5;

    /// <summary>設定の浅いコピーを作成する。</summary>
    public DhtSettings Clone() => (DhtSettings)MemberwiseClone();
}

/// <summary>
/// Torrent アプリケーション全体の設定モデル。
/// %APPDATA%\Torrent\config.json に UTF-8 JSON として永続化される。
/// </summary>
public sealed class AppSettings
{
    // === 一般設定 ===

    /// <summary>既定のダウンロード保存先フォルダ。</summary>
    public string SavePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>未完了ファイルの一時保存フォルダ（空の場合は SavePath と同一）。</summary>
    public string IncompletePath { get; set; } = string.Empty;

    /// <summary>Windows ログイン時にトレイ最小化で自動起動するか。</summary>
    public bool AutoStartWithWindows { get; set; } = false;

    /// <summary>.torrent 追加時にファイル選択ダイアログを表示するか。</summary>
    public bool ShowAddTorrentDialog { get; set; } = true;

    /// <summary>ウィンドウの閉じるボタン押下時にシステムトレイへ格納するか。</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>同時ダウンロードの最大件数（順次ダウンロードキュー有効時の同時実行数）。</summary>
    public int MaxActiveDownloads { get; set; } = 3;

    /// <summary>同時シードの最大件数。</summary>
    public int MaxActiveSeeding { get; set; } = 5;

    // === 順次ダウンロードキュー & 自動後処理 ===

    /// <summary>複数トレントをキュー順（上から順）に順次ダウンロードするモードを有効化するか。</summary>
    public bool SequentialQueueEnabled { get; set; } = false;

    /// <summary>順次ダウンロード中、一定時間進行がないトレントを自動で最後尾へ後回しにするか。</summary>
    public bool StallDemoteEnabled { get; set; } = true;

    /// <summary>停滞と判定して後回しにするまでの無進行時間（秒、30〜3600）。</summary>
    public int StallDemoteTimeoutSeconds { get; set; } = 180;

    /// <summary>ダウンロード完了（シード開始）の瞬間にトレント一覧から自動削除するか。</summary>
    public bool RemoveOnSeedStart { get; set; } = false;

    /// <summary>シード開始時の自動削除に併せて、元の .torrent ファイルも削除するか（本体データは絶対に削除しない）。</summary>
    public bool DeleteTorrentFileOnSeedRemove { get; set; } = false;

    /// <summary>起動時に公式 GitHub Releases へ新バージョンの有無を確認するか。</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    // === 接続・パフォーマンス設定 ===

    /// <summary>TCP ピア待受および UDP DHT で使用するポート番号。</summary>
    public int ListenPort { get; set; } = 51413;

    /// <summary>アプリ全体での最大同時ピア接続数。</summary>
    public int MaxGlobalConnections { get; set; } = 300;

    /// <summary>1 トレントあたりの最大同時ピア接続数。</summary>
    public int MaxConnectionsPerTorrent { get; set; } = 80;

    /// <summary>同時にアップロードを許可（Unchoke）するピア数。</summary>
    public int MaxUploadSlots { get; set; } = 16;

    /// <summary>ピア 1 台あたりにパイプライン送信する 16KB ブロック要求の最大同時数。</summary>
    public int RequestQueueDepth { get; set; } = 32;

    /// <summary>LRU ディスク書き込み/読み込みキャッシュ容量（MB）。</summary>
    public int DiskCacheSizeMb { get; set; } = 64;

    /// <summary>ファイル作成時に最終サイズを事前確保して断片化を防ぐか。</summary>
    public bool PreallocateFiles { get; set; } = false;

    /// <summary>新規トレントで先頭ピースからの順次取得（シーケンシャルピース DL）を既定有効にするか。</summary>
    public bool SequentialByDefault { get; set; } = false;

    /// <summary>イベント/監査ログのキューサイズ上限。</summary>
    public int AlertQueueSize { get; set; } = 100000;

    // === トータル帯域・スケジューラ設定 ===

    /// <summary>トータル最大ダウンロード速度（KB/s、0 は無制限）。</summary>
    public int GlobalDownloadLimitKBps { get; set; } = 0;

    /// <summary>トータル最大アップロード速度（KB/s、0 は無制限）。</summary>
    public int GlobalUploadLimitKBps { get; set; } = 0;

    /// <summary>低速モード時の最大ダウンロード速度（KB/s、0 は無制限）。</summary>
    public int AltDownloadLimitKBps { get; set; } = 500;

    /// <summary>低速モード時の最大アップロード速度（KB/s、0 は無制限）。</summary>
    public int AltUploadLimitKBps { get; set; } = 100;

    /// <summary>手動で低速モードを有効にしているか。</summary>
    public bool UseAltSpeeds { get; set; } = false;

    /// <summary>7曜日×24時間の帯域スケジューラを有効にするか。</summary>
    public bool ScheduleEnabled { get; set; } = false;

    /// <summary>7曜日×24時間の帯域モード配列（0=通常, 1=低速, 2=一時停止）。</summary>
    public int[][] ScheduleGrid { get; set; } = CreateDefaultScheduleGrid();

    /// <summary>トレント個別の速度制限マップ（キーは InfoHash 16進小文字）。</summary>
    public Dictionary<string, PerTorrentLimitConfig> PerTorrentLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // === セキュリティ・VPN・プライバシー設定 ===

    /// <summary>バインド対象のネットワークインターフェース ID（空文字＝自動）。</summary>
    public string BoundInterfaceId { get; set; } = string.Empty;

    /// <summary>バインド対象のネットワークインターフェース表示名。</summary>
    public string BoundInterfaceName { get; set; } = string.Empty;

    /// <summary>バインド中 NIC が切断された際に全通信を即座に遮断する VPN Kill-Switch を有効にするか。</summary>
    public bool KillSwitchEnabled { get; set; } = false;

    /// <summary>ピア暗号化（MSE/PE）ポリシー。</summary>
    public EncryptionMode EncryptionMode { get; set; } = EncryptionMode.Forced;

    /// <summary>匿名モード（Peer ID ランダム化・BEP 10 クライアント名非送信）。</summary>
    public bool AnonymousMode { get; set; } = true;

    /// <summary>匿名モード OFF 時に使用する Peer ID 先頭 8 文字。</summary>
    public string CustomPeerIdPrefix { get; set; } = "-TR0120-";

    /// <summary>Mainline DHT (BEP 5) を有効にするか。</summary>
    public bool EnableDht { get; set; } = true;

    /// <summary>Peer Exchange (BEP 11 / ut_pex) を有効にするか。</summary>
    public bool EnablePex { get; set; } = true;

    /// <summary>DHT 詳細パラメータ 18 項目。</summary>
    public DhtSettings Dht { get; set; } = new();

    /// <summary>DHT ブートストラップノード一覧（host:port 形式）。</summary>
    public List<string> DhtBootstrapNodes { get; set; } = new()
    {
        "router.bittorrent.com:6881",
        "dht.transmissionbt.com:6881",
        "router.utorrent.com:6881",
        "dht.aelitis.com:6881"
    };

    /// <summary>すべて「通常」で初期化された 7×24 スケジュールグリッドを生成する。</summary>
    public static int[][] CreateDefaultScheduleGrid()
    {
        var grid = new int[7][];
        for (int d = 0; d < 7; d++)
            grid[d] = new int[24];
        return grid;
    }

    /// <summary>指定日時に該当するスケジュール枠の帯域モードを返す。</summary>
    public ScheduleSlotMode GetScheduleMode(DateTime dt)
    {
        int day = (int)dt.DayOfWeek;
        int hour = dt.Hour;
        if (ScheduleGrid is null || ScheduleGrid.Length != 7 || ScheduleGrid[day] is null || ScheduleGrid[day].Length != 24)
            return ScheduleSlotMode.Normal;
        return (ScheduleSlotMode)Math.Clamp(ScheduleGrid[day][hour], 0, 2);
    }

    /// <summary>JSON ラウンドトリップにより設定のディープコピーを作成する。</summary>
    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, SettingsStore.JsonOptions);
        var cloned = JsonSerializer.Deserialize<AppSettings>(json, SettingsStore.JsonOptions) ?? new AppSettings();
        cloned.PerTorrentLimits = cloned.PerTorrentLimits is null
            ? new Dictionary<string, PerTorrentLimitConfig>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, PerTorrentLimitConfig>(cloned.PerTorrentLimits, StringComparer.OrdinalIgnoreCase);
        return cloned;
    }
}

/// <summary>
/// AppSettings の原子的（アトミック）な読み書きおよび Windows 自動起動レジストリ管理を行う。
/// </summary>
public static class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Torrent");

    public static string DefaultConfigPath => Path.Combine(DefaultConfigDir, "config.json");

    /// <summary>設定ファイルを読み込む。存在しないか破損している場合は既定設定を返す。</summary>
    public static AppSettings Load(string? path = null)
    {
        var target = path ?? DefaultConfigPath;
        if (!File.Exists(target))
            return new AppSettings();

        try
        {
            var json = File.ReadAllText(target);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            if (settings.ScheduleGrid is null || settings.ScheduleGrid.Length != 7)
                settings.ScheduleGrid = AppSettings.CreateDefaultScheduleGrid();
            settings.Dht ??= new DhtSettings();
            settings.DhtBootstrapNodes ??= new List<string>();
            settings.PerTorrentLimits = settings.PerTorrentLimits is null
                ? new Dictionary<string, PerTorrentLimitConfig>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, PerTorrentLimitConfig>(settings.PerTorrentLimits, StringComparer.OrdinalIgnoreCase);
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>一時ファイルへ書き出した後、リネーム置換で安全に設定を保存する。</summary>
    public static void Save(AppSettings settings, string? path = null)
    {
        var target = path ?? DefaultConfigPath;
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = target + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, target, overwrite: true);
    }

    /// <summary>HKCU\...\Run に Windows 起動時の自動起動エントリを登録/削除する。</summary>
    public static void ApplyWindowsAutoStart(bool enabled, string? executablePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return;

            const string appName = "Torrent";
            if (enabled)
            {
                var exe = executablePath ?? Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(appName, $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue(appName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 権限不足等の環境では安全に無視する
        }
    }
}
