using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Torrent.Core.Audit;
using Torrent.Core.Config;
using Torrent.Core.Crypto;
using Torrent.Core.Discovery;
using Torrent.Core.Network;
using Torrent.Core.Protocol;
using Torrent.Core.Update;

namespace Torrent.Core.Engine;

/// <summary>
/// 順次ダウンロードキューにおける順番移動方向。
/// </summary>
public enum QueueMoveDirection
{
    Top,
    Up,
    Down,
    Bottom
}

/// <summary>
/// Torrent の中核オーケストレータ。
/// 全トレントセッション、TCP リスナー、Mainline DHT、NetworkGuard（NIC固定/Kill-Switch）、
/// 帯域制御、LRU キャッシュ、順次ダウンロードキュー（停滞時自動後回し含む）、自動アップデータを統合管理する。
/// </summary>
public sealed class TorrentEngine : IDisposable
{
    private readonly ConcurrentDictionary<string, TorrentSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _listenerLock = new();
    private readonly object _queueLock = new();
    private readonly object _persistLock = new();
    private readonly Timer _queueWatchdog;
    private readonly string? _sessionStatePath;

    private Socket? _listenerSocket;
    private CancellationTokenSource? _listenerCts;
    private bool _sessionsRestored;
    private DateTime _lastPeriodicSaveUtc = DateTime.UtcNow;
    private bool _disposed;

    public AppSettings Settings { get; private set; }
    public AuditLog Audit { get; }
    public NetworkGuard NetworkGuard { get; }
    public DhtNode Dht { get; }
    public TrackerClient TrackerClient { get; }
    public BandwidthController Bandwidth { get; }
    public DiskCache DiskCache { get; }
    public AutoUpdater Updater { get; }
    public byte[] LocalPeerId { get; private set; }
    public int ListenPort { get; private set; }

    public int TotalConnectedPeers => _sessions.Values.Sum(s => s.GetSnapshot().ConnectedPeers);

    public TorrentEngine(AppSettings settings, string? sessionStatePath = null)
    {
        Settings = settings;
        _sessionStatePath = sessionStatePath;
        Audit = new AuditLog(Math.Clamp(settings.AlertQueueSize / 20, 500, 10000));
        NetworkGuard = new NetworkGuard(Audit);
        Dht = new DhtNode(NetworkGuard, Audit, settings.Dht);
        TrackerClient = new TrackerClient(NetworkGuard, Audit);
        Bandwidth = new BandwidthController(settings);
        DiskCache = new DiskCache(settings.DiskCacheSizeMb);
        Updater = new AutoUpdater(NetworkGuard, Audit);
        LocalPeerId = GeneratePeerId(settings);

        NetworkGuard.KillSwitchStateChanged += OnKillSwitchStateChanged;
        NetworkGuard.Configure(settings.BoundInterfaceId, settings.BoundInterfaceName, settings.KillSwitchEnabled);

        // 5秒ごとに順次ダウンロードキューおよび停滞トレント自動後回しを評価する
        _queueWatchdog = new Timer(_ => _ = EvaluateStalledAndQueueAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>TCP リスナー・DHT を起動し、保存済みセッションがあれば自動復元・レジュームする。</summary>
    public void Start()
    {
        Audit.Info(AuditCategory.Engine, $"Torrent コアエンジン起動 (暗号化={Settings.EncryptionMode}, 匿名モード={Settings.AnonymousMode}, キャッシュ={Settings.DiskCacheSizeMb}MB)");
        StartListener();
        if (Settings.EnableDht && !NetworkGuard.IsKillSwitchTripped)
            Dht.Start(Settings.ListenPort, Settings.DhtBootstrapNodes);

        if (!_sessionsRestored && !string.IsNullOrWhiteSpace(_sessionStatePath))
            RestoreSessions();
    }

    /// <summary>永続化されたトレントセッションを復元し、前回終了時に通信中だったものを自動レジュームする。</summary>
    public int RestoreSessions()
    {
        _sessionsRestored = true;
        if (string.IsNullOrWhiteSpace(_sessionStatePath))
            return 0;

        var state = SessionStateStore.Load(_sessionStatePath);
        if (state.Sessions.Count == 0)
            return 0;

        int restoredCount = 0;
        var sessionsToResume = new List<TorrentSession>();

        foreach (var item in state.Sessions.OrderBy(s => s.QueueOrder))
        {
            if (string.IsNullOrWhiteSpace(item.InfoHashHex) || _sessions.ContainsKey(item.InfoHashHex))
                continue;

            try
            {
                TorrentSession session;
                var savePath = string.IsNullOrWhiteSpace(item.SavePath) ? Settings.SavePath : item.SavePath;

                if (!string.IsNullOrWhiteSpace(item.RawInfoBytesBase64))
                {
                    var rawInfo = Convert.FromBase64String(item.RawInfoBytesBase64);
                    var meta = TorrentMetadata.FromRawInfoBytes(rawInfo, item.Trackers);
                    if (item.FilePriorities is not null)
                    {
                        for (int i = 0; i < Math.Min(item.FilePriorities.Count, meta.Files.Count); i++)
                            meta.Files[i].Priority = item.FilePriorities[i];
                    }
                    session = new TorrentSession(this, meta, savePath, item.SequentialDownload, item.SourceTorrentFilePath);
                }
                else
                {
                    byte[] hashBytes = Convert.FromHexString(item.InfoHashHex);
                    if (hashBytes.Length != 20)
                        continue;
                    var magnet = new MagnetLink
                    {
                        InfoHash = hashBytes,
                        DisplayName = string.IsNullOrWhiteSpace(item.Name) ? item.InfoHashHex : item.Name,
                        Trackers = item.Trackers ?? new List<string>()
                    };
                    session = new TorrentSession(this, magnet, savePath, item.SequentialDownload);
                }

                session.QueueOrder = item.QueueOrder > 0 ? item.QueueOrder : restoredCount + 1;
                session.DownloadLimitKBps = item.DownloadLimitKBps;
                session.UploadLimitKBps = item.UploadLimitKBps;
                if (Settings.PerTorrentLimits.TryGetValue(session.InfoHashHex, out var savedLimit))
                {
                    session.DownloadLimitKBps = savedLimit.DownloadLimitKBps;
                    session.UploadLimitKBps = savedLimit.UploadLimitKBps;
                }
                session.RestorePersistedState(item.TotalDownloaded, item.TotalUploaded, item.IsUserPaused, item.AutoResume);
                session.OnCompletedToSeeding = HandleSessionCompletedAsync;

                if (_sessions.TryAdd(session.InfoHashHex, session))
                {
                    restoredCount++;
                    if (item.AutoResume && !item.IsUserPaused)
                        sessionsToResume.Add(session);
                }
            }
            catch (Exception ex)
            {
                Audit.Warn(AuditCategory.Engine, $"前回セッションの復元に失敗しました ({item.Name}): {ex.Message}");
            }
        }

        if (restoredCount > 0)
        {
            RenumberQueueLocked();
            if (Settings.SequentialQueueEnabled)
            {
                _ = EvaluateQueueAsync();
            }
            else
            {
                foreach (var s in sessionsToResume)
                    s.Start();
            }

            foreach (var s in _sessions.Values)
                s.OnStateChanged = _ => SaveSessionState();

            Audit.Info(AuditCategory.Engine, $"前回セッションから {restoredCount} 件のトレントを復元しました（自動再開: {sessionsToResume.Count} 件）");
        }

        return restoredCount;
    }

    /// <summary>現在の全トレントセッション状態を sessions.json へ原子的に保存する。</summary>
    public void SaveSessionState()
    {
        if (string.IsNullOrWhiteSpace(_sessionStatePath))
            return;

        lock (_persistLock)
        {
            try
            {
                var ordered = _sessions.Values.OrderBy(s => s.QueueOrder).ToList();
                var state = new PersistedSessionState
                {
                    Version = 1,
                    SavedAtUtc = DateTime.UtcNow,
                    Sessions = ordered.Select(s => new PersistedTorrentSession
                    {
                        InfoHashHex = s.InfoHashHex,
                        Name = s.Name,
                        SavePath = s.SavePath,
                        SourceTorrentFilePath = s.SourceTorrentFilePath,
                        QueueOrder = s.QueueOrder,
                        SequentialDownload = s.SequentialDownload,
                        DownloadLimitKBps = s.DownloadLimitKBps,
                        UploadLimitKBps = s.UploadLimitKBps,
                        TotalDownloaded = s.TotalDownloaded,
                        TotalUploaded = s.TotalUploaded,
                        IsUserPaused = s.IsUserPaused,
                        AutoResume = s.AutoResume,
                        Trackers = s.Trackers.ToList(),
                        FilePriorities = s.Metadata?.Files.Select(f => f.Priority).ToList(),
                        RawInfoBytesBase64 = s.Metadata is { RawInfoBytes.Length: > 0 }
                            ? Convert.ToBase64String(s.Metadata.RawInfoBytes)
                            : null
                    }).ToList()
                };

                SessionStateStore.Save(state, _sessionStatePath);
                _lastPeriodicSaveUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                Audit.Warn(AuditCategory.Storage, $"セッション状態の保存に失敗しました: {ex.Message}");
            }
        }
    }

    /// <summary>設定変更をエンジン全体へ即時反映し、必要に応じて config.json へ保存する。</summary>
    public void ApplySettings(AppSettings newSettings, bool saveToDisk = true)
    {
        bool nicChanged = Settings.BoundInterfaceId != newSettings.BoundInterfaceId ||
                          Settings.KillSwitchEnabled != newSettings.KillSwitchEnabled;
        bool portChanged = Settings.ListenPort != newSettings.ListenPort;
        bool dhtChanged = Settings.EnableDht != newSettings.EnableDht;

        Settings = newSettings;
        LocalPeerId = GeneratePeerId(newSettings);
        Bandwidth.UpdateSettings(newSettings);
        DiskCache.UpdateCapacityMb(newSettings.DiskCacheSizeMb);
        Dht.UpdateSettings(newSettings.Dht);

        if (nicChanged)
            NetworkGuard.Configure(newSettings.BoundInterfaceId, newSettings.BoundInterfaceName, newSettings.KillSwitchEnabled);

        if (nicChanged || portChanged)
            StartListener();

        if (nicChanged || portChanged || dhtChanged)
        {
            if (newSettings.EnableDht && !NetworkGuard.IsKillSwitchTripped)
                Dht.Start(newSettings.ListenPort, newSettings.DhtBootstrapNodes);
            else
                Dht.Stop();
        }

        if (saveToDisk)
        {
            SettingsStore.Save(newSettings);
            SettingsStore.ApplyWindowsAutoStart(newSettings.AutoStartWithWindows);
        }

        _ = EvaluateQueueAsync();

        Audit.Info(AuditCategory.Engine,
            $"設定を適用しました (DL上限={newSettings.GlobalDownloadLimitKBps} KB/s, UL上限={newSettings.GlobalUploadLimitKBps} KB/s, 順次キュー={newSettings.SequentialQueueEnabled})");
    }

    /// <summary>指定 InfoHash のトレントが既に登録されているか判定する。</summary>
    public bool ContainsTorrent(string infoHashHex) =>
        _sessions.ContainsKey(infoHashHex);

    /// <summary>トレント個別の速度制限を適用し、config.json へ永続化する。</summary>
    public void SetPerTorrentLimits(string infoHashHex, int downloadLimitKBps, int uploadLimitKBps, bool saveToDisk = true)
    {
        downloadLimitKBps = Math.Max(0, downloadLimitKBps);
        uploadLimitKBps = Math.Max(0, uploadLimitKBps);

        if (_sessions.TryGetValue(infoHashHex, out var session))
        {
            session.DownloadLimitKBps = downloadLimitKBps;
            session.UploadLimitKBps = uploadLimitKBps;
        }

        if (downloadLimitKBps == 0 && uploadLimitKBps == 0)
            Settings.PerTorrentLimits.Remove(infoHashHex);
        else
            Settings.PerTorrentLimits[infoHashHex] = new PerTorrentLimitConfig
            {
                DownloadLimitKBps = downloadLimitKBps,
                UploadLimitKBps = uploadLimitKBps
            };

        if (saveToDisk)
            SettingsStore.Save(Settings);

        SaveSessionState();
        Audit.Info(AuditCategory.Engine, $"個別帯域制限を保存しました ({infoHashHex[..Math.Min(8, infoHashHex.Length)]}...): DL={downloadLimitKBps} KB/s, UL={uploadLimitKBps} KB/s");
    }

    /// <summary>.torrent メタデータからトレントを追加する。</summary>
    public TorrentSession AddTorrent(
        TorrentMetadata metadata,
        string? savePath = null,
        bool? sequential = null,
        bool autoStart = true,
        string? sourceTorrentFilePath = null)
    {
        if (_sessions.TryGetValue(metadata.InfoHashHex, out var existing))
            return existing;

        var session = new TorrentSession(
            this,
            metadata,
            string.IsNullOrWhiteSpace(savePath) ? Settings.SavePath : savePath,
            sequential ?? Settings.SequentialByDefault,
            sourceTorrentFilePath);

        AttachSessionCommon(session, metadata.InfoHashHex, $"トレント追加: {metadata.Name} ({metadata.InfoHashHex[..8]}...)", autoStart);
        return session;
    }

    /// <summary>Magnet リンクからトレントを追加する。</summary>
    public TorrentSession AddMagnet(MagnetLink magnet, string? savePath = null, bool? sequential = null, bool autoStart = true)
    {
        if (_sessions.TryGetValue(magnet.InfoHashHex, out var existing))
            return existing;

        var session = new TorrentSession(
            this,
            magnet,
            string.IsNullOrWhiteSpace(savePath) ? Settings.SavePath : savePath,
            sequential ?? Settings.SequentialByDefault);

        AttachSessionCommon(session, magnet.InfoHashHex, $"Magnet 追加: {magnet.DisplayName} ({magnet.InfoHashHex[..8]}...)", autoStart);
        return session;
    }

    private void AttachSessionCommon(TorrentSession session, string infoHashHex, string logMsg, bool autoStart)
    {
        if (Settings.PerTorrentLimits.TryGetValue(infoHashHex, out var savedLimit))
        {
            session.DownloadLimitKBps = savedLimit.DownloadLimitKBps;
            session.UploadLimitKBps = savedLimit.UploadLimitKBps;
        }

        session.OnCompletedToSeeding = HandleSessionCompletedAsync;
        session.OnStateChanged = _ => SaveSessionState();

        lock (_queueLock)
        {
            int nextOrder = _sessions.IsEmpty ? 1 : _sessions.Values.Max(s => s.QueueOrder) + 1;
            session.QueueOrder = nextOrder;
        }

        if (_sessions.TryAdd(infoHashHex, session))
        {
            Audit.Info(AuditCategory.Engine, logMsg);
            if (autoStart)
            {
                if (Settings.SequentialQueueEnabled)
                    _ = EvaluateQueueAsync();
                else
                    session.Start();
            }
            SaveSessionState();
        }
    }

    /// <summary>
    /// ダウンロード完了（シード開始）時の後処理。
    /// オプションに応じてリスト自動削除・元 .torrent ファイル削除を行い、次のキューを開始する。
    /// </summary>
    public async Task HandleSessionCompletedAsync(TorrentSession session)
    {
        if (Settings.RemoveOnSeedStart)
        {
            var torrentFile = session.SourceTorrentFilePath;
            await RemoveTorrentAsync(session.InfoHashHex).ConfigureAwait(false);
            Audit.Info(AuditCategory.Engine, $"シード開始によりリストから自動削除しました: {session.Name}");

            if (Settings.DeleteTorrentFileOnSeedRemove &&
                !string.IsNullOrWhiteSpace(torrentFile) &&
                torrentFile.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(torrentFile))
            {
                try
                {
                    File.Delete(torrentFile);
                    Audit.Info(AuditCategory.Storage, $"元の .torrent ファイルを削除しました: {torrentFile}");
                }
                catch (Exception ex)
                {
                    Audit.Warn(AuditCategory.Storage, $".torrent ファイル削除に失敗しました ({torrentFile}): {ex.Message}");
                }
            }
        }

        await EvaluateQueueAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 選択された 1 件または複数件のトレントの順次ダウンロード順を変更し、キューを再評価する。
    /// </summary>
    public void MoveQueueOrder(IEnumerable<string> infoHashHexes, QueueMoveDirection direction)
    {
        var targetSet = new HashSet<string>(infoHashHexes, StringComparer.OrdinalIgnoreCase);
        if (targetSet.Count == 0) return;

        lock (_queueLock)
        {
            var ordered = _sessions.Values.OrderBy(s => s.QueueOrder).ToList();
            if (ordered.Count <= 1) return;

            switch (direction)
            {
                case QueueMoveDirection.Top:
                {
                    var selected = ordered.Where(s => targetSet.Contains(s.InfoHashHex)).ToList();
                    var rest = ordered.Where(s => !targetSet.Contains(s.InfoHashHex)).ToList();
                    ordered = selected.Concat(rest).ToList();
                    break;
                }
                case QueueMoveDirection.Bottom:
                {
                    var selected = ordered.Where(s => targetSet.Contains(s.InfoHashHex)).ToList();
                    var rest = ordered.Where(s => !targetSet.Contains(s.InfoHashHex)).ToList();
                    ordered = rest.Concat(selected).ToList();
                    break;
                }
                case QueueMoveDirection.Up:
                {
                    for (int i = 1; i < ordered.Count; i++)
                    {
                        if (targetSet.Contains(ordered[i].InfoHashHex) && !targetSet.Contains(ordered[i - 1].InfoHashHex))
                            (ordered[i - 1], ordered[i]) = (ordered[i], ordered[i - 1]);
                    }
                    break;
                }
                case QueueMoveDirection.Down:
                {
                    for (int i = ordered.Count - 2; i >= 0; i--)
                    {
                        if (targetSet.Contains(ordered[i].InfoHashHex) && !targetSet.Contains(ordered[i + 1].InfoHashHex))
                            (ordered[i], ordered[i + 1]) = (ordered[i + 1], ordered[i]);
                    }
                    break;
                }
            }

            for (int i = 0; i < ordered.Count; i++)
                ordered[i].QueueOrder = i + 1;
        }

        SaveSessionState();
        _ = EvaluateQueueAsync();
    }

    /// <summary>
    /// 順次ダウンロードキューを評価し、上位 MaxActiveDownloads 件を開始、残りを順番待ち（Queued）にする。
    /// </summary>
    public async Task EvaluateQueueAsync()
    {
        if (!Settings.SequentialQueueEnabled || NetworkGuard.IsKillSwitchTripped)
            return;

        int maxSlots = Math.Max(1, Settings.MaxActiveDownloads);
        List<TorrentSession> incomplete;
        lock (_queueLock)
        {
            incomplete = _sessions.Values
                .Where(s => s.IsIncomplete && !s.IsUserPaused && s.State != TorrentState.Error)
                .OrderBy(s => s.QueueOrder)
                .ToList();
        }

        for (int i = 0; i < incomplete.Count; i++)
        {
            var s = incomplete[i];
            if (i < maxSlots)
            {
                if (s.State is TorrentState.Queued or TorrentState.Paused)
                    s.Start();
            }
            else
            {
                if (s.State is TorrentState.Downloading or TorrentState.FetchingMetadata or TorrentState.Checking)
                    await s.SetQueuedAsync().ConfigureAwait(false);
                else if (s.State == TorrentState.Paused && !s.IsUserPaused)
                    await s.SetQueuedAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 一定時間ダウンロードが進行していない停滞トレントを検知し、キュー最後尾へ後回しにする。
    /// </summary>
    public async Task EvaluateStalledAndQueueAsync(DateTime? nowUtc = null)
    {
        if (_disposed)
            return;

        // クラッシュや強制終了時にもレジュームできるよう、通信中セッションがあれば30秒ごとに定期保存する
        if (!string.IsNullOrWhiteSpace(_sessionStatePath) && !_sessions.IsEmpty &&
            (DateTime.UtcNow - _lastPeriodicSaveUtc) >= TimeSpan.FromSeconds(30))
        {
            SaveSessionState();
        }

        if (!Settings.SequentialQueueEnabled || NetworkGuard.IsKillSwitchTripped)
            return;

        if (Settings.StallDemoteEnabled)
        {
            var now = nowUtc ?? DateTime.UtcNow;
            int timeoutSec = Math.Clamp(Settings.StallDemoteTimeoutSeconds, 30, 3600);

            List<TorrentSession> activeDownloading;
            bool hasWaitingQueued;
            lock (_queueLock)
            {
                var all = _sessions.Values.OrderBy(s => s.QueueOrder).ToList();
                hasWaitingQueued = all.Any(s => s.State == TorrentState.Queued);
                activeDownloading = all
                    .Where(s => s.State is TorrentState.Downloading or TorrentState.FetchingMetadata)
                    .ToList();
            }

            if (hasWaitingQueued)
            {
                foreach (var s in activeDownloading)
                {
                    double stalledSec = (now - s.LastProgressUtc).TotalSeconds;
                    if (stalledSec >= timeoutSec)
                    {
                        Audit.Warn(AuditCategory.Engine,
                            $"ダウンロード停滞（{(int)stalledSec}秒間進行なし）のためキュー最後尾へ後回しにしました: {s.Name}");
                        await s.SetQueuedAsync().ConfigureAwait(false);
                        MoveQueueOrder(new[] { s.InfoHashHex }, QueueMoveDirection.Bottom);
                    }
                }
            }
        }

        await EvaluateQueueAsync().ConfigureAwait(false);
    }

    public TorrentSession? GetSession(string infoHashHex) =>
        _sessions.TryGetValue(infoHashHex, out var s) ? s : null;

    /// <summary>指定 InfoHash のトレントを停止・解放してリストから削除する。</summary>
    public async Task RemoveTorrentAsync(string infoHashHex)
    {
        if (_sessions.TryRemove(infoHashHex, out var session))
        {
            await session.PauseAsync().ConfigureAwait(false);
            session.Dispose();
            RenumberQueueLocked();
            SaveSessionState();
            Audit.Info(AuditCategory.Engine, $"トレント削除: {session.Name}");
            await EvaluateQueueAsync().ConfigureAwait(false);
        }
    }

    private void RenumberQueueLocked()
    {
        lock (_queueLock)
        {
            var ordered = _sessions.Values.OrderBy(s => s.QueueOrder).ToList();
            for (int i = 0; i < ordered.Count; i++)
                ordered[i].QueueOrder = i + 1;
        }
    }

    /// <summary>全トレントのスナップショットをキュー順（QueueOrder 昇順）で返す。</summary>
    public List<TorrentSnapshot> GetAllSnapshots(string? detailedInfoHash = null)
    {
        return _sessions.Values
            .OrderBy(s => s.QueueOrder)
            .Select(s => s.GetSnapshot(includeDetails: string.Equals(s.InfoHashHex, detailedInfoHash, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private void OnKillSwitchStateChanged(bool tripped, string reason)
    {
        if (tripped)
        {
            StopListener();
            Dht.Stop();
            foreach (var s in _sessions.Values)
                s.DisconnectAllPeers();
        }
        else
        {
            StartListener();
            if (Settings.EnableDht)
                Dht.Start(Settings.ListenPort, Settings.DhtBootstrapNodes);
            _ = EvaluateQueueAsync();
        }
    }

    private void StartListener()
    {
        StopListener();
        if (NetworkGuard.IsKillSwitchTripped) return;

        lock (_listenerLock)
        {
            try
            {
                var ep = NetworkGuard.GetBindEndPoint(Settings.ListenPort);
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.Bind(ep);
                sock.Listen(64);

                _listenerSocket = sock;
                ListenPort = ((IPEndPoint)sock.LocalEndPoint!).Port;
                _listenerCts = new CancellationTokenSource();
                _ = Task.Run(() => AcceptLoopAsync(sock, _listenerCts.Token));
                Audit.Info(AuditCategory.Network, $"TCP リスナー開始: {sock.LocalEndPoint}");
            }
            catch (Exception ex)
            {
                Audit.Warn(AuditCategory.Network, $"TCP リスナー起動失敗 (ポート {Settings.ListenPort}): {ex.Message}");
            }
        }
    }

    private void StopListener()
    {
        lock (_listenerLock)
        {
            try { _listenerCts?.Cancel(); } catch { }
            try { _listenerSocket?.Dispose(); } catch { }
            _listenerSocket = null;
            _listenerCts?.Dispose();
            _listenerCts = null;
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                if (NetworkGuard.IsKillSwitchTripped)
                {
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(() => HandleInboundSocketAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleInboundSocketAsync(Socket client, CancellationToken ct)
    {
        var remoteEp = client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(TimeSpan.FromSeconds(10));

            Stream rawStream = new NetworkStream(client, ownsSocket: false);
            var mse = await MseStream.PerformInboundHandshakeAsync(
                rawStream,
                req2Hash => FindInfoHashByReq2(req2Hash),
                Settings.EncryptionMode,
                hsCts.Token).ConfigureAwait(false);

            var conn = new PeerConnection(client, mse.TransportStream, remoteEp, mse.IsEncrypted, isInbound: true);
            var receivedHash = await conn.ReceiveBitTorrentHandshakeAsync(hsCts.Token).ConfigureAwait(false);
            var hex = Convert.ToHexString(receivedHash).ToLowerInvariant();

            if (!_sessions.TryGetValue(hex, out var session))
            {
                conn.Dispose();
                return;
            }

            await conn.SendBitTorrentHandshakeAsync(receivedHash, LocalPeerId, hsCts.Token).ConfigureAwait(false);
            await session.AttachInboundPeerAsync(conn).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Settings.EncryptionMode == EncryptionMode.Forced && ex.Message.Contains("Plaintext", StringComparison.OrdinalIgnoreCase))
                Audit.Blocked(AuditCategory.Encryption, $"平文インバウンド接続をブロック ({remoteEp})");
            client.Dispose();
        }
    }

    private byte[]? FindInfoHashByReq2(byte[] req2Hash)
    {
        foreach (var session in _sessions.Values)
        {
            var expected = MseStream.ComputeReq2Hash(session.InfoHash);
            if (expected.AsSpan().SequenceEqual(req2Hash))
                return session.InfoHash;
        }
        return null;
    }

    private static byte[] GeneratePeerId(AppSettings settings)
    {
        var id = new byte[20];
        RandomNumberGenerator.Fill(id);
        if (!settings.AnonymousMode && !string.IsNullOrEmpty(settings.CustomPeerIdPrefix))
        {
            var prefixBytes = Encoding.ASCII.GetBytes(settings.CustomPeerIdPrefix);
            int len = Math.Min(8, prefixBytes.Length);
            Buffer.BlockCopy(prefixBytes, 0, id, 0, len);
        }
        return id;
    }

    /// <summary>全セッションの状態を保存し、安全に通信停止・RAM ディスクキャッシュの完全フラッシュを行う。</summary>
    public async Task ShutdownAsync()
    {
        SaveSessionState();
        StopListener();
        Dht.Stop();
        foreach (var s in _sessions.Values)
            await s.StopForShutdownAsync().ConfigureAwait(false);
        await DiskCache.FlushAllAsync().ConfigureAwait(false);
        SaveSessionState();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queueWatchdog.Dispose();
        NetworkGuard.KillSwitchStateChanged -= OnKillSwitchStateChanged;
        StopListener();
        Dht.Dispose();
        foreach (var s in _sessions.Values)
            s.Dispose();
        _sessions.Clear();
        NetworkGuard.Dispose();
    }
}
