using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Torrent.Core.Audit;
using Torrent.Core.Config;
using Torrent.Core.Discovery;
using Torrent.Core.Network;
using Torrent.Core.Protocol;

namespace Torrent.Core.Engine;

/// <summary>
/// 個々のトレントの稼働状態。
/// </summary>
public enum TorrentState
{
    /// <summary>Magnet リンクのメタデータ（info 辞書）をピアから取得中。</summary>
    FetchingMetadata,
    /// <summary>既存ファイルの SHA-1 ハッシュを検証中。</summary>
    Checking,
    /// <summary>順次ダウンロードキューで順番待ち中。</summary>
    Queued,
    /// <summary>ダウンロード実行中。</summary>
    Downloading,
    /// <summary>ダウンロード完了・シード（アップロード提供）中。</summary>
    Seeding,
    /// <summary>ユーザーにより一時停止中。</summary>
    Paused,
    /// <summary>VPN Kill-Switch 作動により強制停止中。</summary>
    StoppedByKillSwitch,
    /// <summary>エラー発生により停止。</summary>
    Error
}

/// <summary>UI 表示用のトラッカー状態スナップショット。</summary>
public sealed record TrackerStatusSnapshot(
    string Url,
    string Status,
    int PeersFound,
    int Seeders,
    int Leechers,
    DateTime? NextAnnounceAt);

/// <summary>UI 表示用のファイル単位進捗スナップショット。</summary>
public sealed record FileProgressSnapshot(
    int Index,
    string RelativePath,
    long Length,
    double ProgressPercent,
    FilePriority Priority);

/// <summary>UI 表示用のトレント全体スナップショット。</summary>
public sealed record TorrentSnapshot(
    string InfoHashHex,
    string Name,
    TorrentState State,
    int QueueOrder,
    long TotalLength,
    double ProgressPercent,
    int ConnectedPeers,
    int KnownPeers,
    double DownloadSpeedBps,
    double UploadSpeedBps,
    long TotalDownloaded,
    long TotalUploaded,
    double Ratio,
    TimeSpan? Eta,
    string SavePath,
    bool SequentialDownload,
    int DownloadLimitKBps,
    int UploadLimitKBps,
    int PieceCount,
    int HavePieces,
    bool[]? PieceMap,
    List<FileProgressSnapshot> Files,
    List<PeerSnapshot> Peers,
    List<TrackerStatusSnapshot> Trackers,
    string? ErrorMessage);

/// <summary>
/// 単一トレントのライフサイクル全体（ピア接続、トラッカー、DHT、ピース取得、ディスク保存、シード）を管理するセッション。
/// </summary>
public sealed class TorrentSession : IDisposable
{
    private readonly TorrentEngine _engine;
    private readonly AuditLog _audit;
    private readonly TokenBucket _dlBucket = new();
    private readonly TokenBucket _ulBucket = new();
    private readonly ConcurrentDictionary<string, PeerConnection> _peers = new();
    private readonly ConcurrentDictionary<string, IPEndPoint> _knownPeers = new();
    private readonly ConcurrentDictionary<string, TrackerStatusSnapshot> _trackerStatuses = new();
    private readonly ConcurrentDictionary<int, byte[]> _metadataPieces = new();
    private readonly object _sync = new();

    private CancellationTokenSource? _cts;
    private Task? _mainLoopTask;
    private StorageManager? _storage;
    private PiecePicker? _picker;
    private int _expectedMetadataSize;
    private bool _disposed;

    /// <summary>SHA-1 InfoHash（20バイト）。</summary>
    public byte[] InfoHash { get; }

    /// <summary>InfoHash の 40文字 16進小文字表現。</summary>
    public string InfoHashHex => Convert.ToHexString(InfoHash).ToLowerInvariant();

    /// <summary>トレント表示名。</summary>
    public string Name { get; private set; }

    /// <summary>ダウンロード保存先フォルダ。</summary>
    public string SavePath { get; private set; }

    /// <summary>追加元の .torrent ファイルパス（Magnet 追加時は null）。シード時削除オプションで利用。</summary>
    public string? SourceTorrentFilePath { get; set; }

    /// <summary>順次ダウンロードキューにおける順番（1始まり）。</summary>
    public int QueueOrder { get; set; } = 1;

    /// <summary>最後にダウンロード進行（ブロック受信またはメタデータ取得）があった UTC 時刻。</summary>
    public DateTime LastProgressUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>ユーザーにより明示的に一時停止されているか（キュー自動開始の対象外）。</summary>
    public bool IsUserPaused { get; private set; }

    /// <summary>アプリ再起動時に自動で通信を再開（レジューム）すべきか。</summary>
    public bool AutoResume { get; private set; }

    /// <summary>解析済みトレントメタデータ（Magnet のメタデータ取得前は null）。</summary>
    public TorrentMetadata? Metadata { get; private set; }

    /// <summary>現在の稼働状態。</summary>
    public TorrentState State { get; private set; }

    /// <summary>1トレント内の先頭ピースから順次取得するシーケンシャルモード。</summary>
    public bool SequentialDownload
    {
        get => _picker?.SequentialDownload ?? _sequentialPending;
        set
        {
            if (_sequentialPending == value && (_picker is null || _picker.SequentialDownload == value))
                return;
            _sequentialPending = value;
            if (_picker is not null) _picker.SequentialDownload = value;
            OnStateChanged?.Invoke(this);
        }
    }
    private bool _sequentialPending;

    /// <summary>個別ダウンロード速度上限（KB/s、0=無制限）。</summary>
    public int DownloadLimitKBps { get; set; }

    /// <summary>個別アップロード速度上限（KB/s、0=無制限）。</summary>
    public int UploadLimitKBps { get; set; }

    /// <summary>累計ダウンロードバイト数。</summary>
    public long TotalDownloaded => Interlocked.Read(ref _totalDownloaded);

    /// <summary>累計アップロードバイト数。</summary>
    public long TotalUploaded => Interlocked.Read(ref _totalUploaded);

    /// <summary>直近エラーメッセージ。</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>ダウンロードが完了しシード状態へ遷移した直後に発火するコールバック。</summary>
    public Func<TorrentSession, Task>? OnCompletedToSeeding;

    /// <summary>開始・一時停止・メタデータ取得・優先度変更など永続化対象の状態変化時に発火するコールバック。</summary>
    public Action<TorrentSession>? OnStateChanged;

    private long _totalDownloaded;
    private long _totalUploaded;
    private readonly List<string> _trackers;

    /// <summary>このセッションに登録されているトラッカー URL 一覧。</summary>
    public IReadOnlyList<string> Trackers => _trackers;

    /// <summary>.torrent メタデータからセッションを作成する。</summary>
    public TorrentSession(
        TorrentEngine engine,
        TorrentMetadata metadata,
        string savePath,
        bool sequential,
        string? sourceTorrentFilePath = null)
    {
        _engine = engine;
        _audit = engine.Audit;
        Metadata = metadata;
        InfoHash = metadata.InfoHash;
        Name = metadata.Name;
        SavePath = savePath;
        SourceTorrentFilePath = sourceTorrentFilePath;
        _sequentialPending = sequential;
        _trackers = new List<string>(metadata.Trackers);
        InitializeMetadataComponents(metadata);
        State = TorrentState.Paused;
    }

    /// <summary>Magnet リンクからセッションを作成する（メタデータはピアから BEP 9 で取得）。</summary>
    public TorrentSession(
        TorrentEngine engine,
        MagnetLink magnet,
        string savePath,
        bool sequential)
    {
        _engine = engine;
        _audit = engine.Audit;
        InfoHash = magnet.InfoHash;
        Name = magnet.DisplayName;
        SavePath = savePath;
        _sequentialPending = sequential;
        _trackers = new List<string>(magnet.Trackers);
        State = TorrentState.Paused;
    }

    private void InitializeMetadataComponents(TorrentMetadata meta)
    {
        _storage?.Dispose();
        _storage = new StorageManager(meta, SavePath, _engine.DiskCache, _engine.Settings.PreallocateFiles);
        _picker = new PiecePicker(meta, _sequentialPending);
        Name = meta.Name;
        foreach (var tr in meta.Trackers)
        {
            if (!_trackers.Contains(tr, StringComparer.OrdinalIgnoreCase))
                _trackers.Add(tr);
            _trackerStatuses.TryAdd(tr, new TrackerStatusSnapshot(tr, "待機中", 0, 0, 0, null));
        }
    }

    /// <summary>永続化された累計転送量と一時停止/自動再開状態を復元する。</summary>
    internal void RestorePersistedState(long totalDownloaded, long totalUploaded, bool isUserPaused, bool autoResume)
    {
        Interlocked.Exchange(ref _totalDownloaded, Math.Max(0, totalDownloaded));
        Interlocked.Exchange(ref _totalUploaded, Math.Max(0, totalUploaded));
        IsUserPaused = isUserPaused;
        AutoResume = autoResume;
    }

    /// <summary>ダウンロード/シードを開始する。</summary>
    public void Start()
    {
        if (_disposed) return;
        IsUserPaused = false;
        AutoResume = true;
        LastProgressUtc = DateTime.UtcNow;

        if (_engine.NetworkGuard.IsKillSwitchTripped)
        {
            State = TorrentState.StoppedByKillSwitch;
            OnStateChanged?.Invoke(this);
            return;
        }

        bool started = false;
        lock (_sync)
        {
            if (_cts is not null && !_cts.IsCancellationRequested)
                return;
            _cts = new CancellationTokenSource();
            State = Metadata is null ? TorrentState.FetchingMetadata : TorrentState.Checking;
            _mainLoopTask = Task.Run(() => RunAsync(_cts.Token));
            started = true;
        }

        if (started)
            OnStateChanged?.Invoke(this);
    }

    /// <summary>順次ダウンロードキューにより待機状態（順番待ち）へ移行する。</summary>
    public async Task SetQueuedAsync()
    {
        AutoResume = true;
        await StopInternalAsync(userInitiated: false, targetState: TorrentState.Queued).ConfigureAwait(false);
    }

    /// <summary>ユーザー操作により一時停止し、キャッシュをフラッシュしてファイルハンドルを解放する。</summary>
    public async Task PauseAsync()
    {
        AutoResume = false;
        await StopInternalAsync(userInitiated: true, targetState: TorrentState.Paused).ConfigureAwait(false);
        OnStateChanged?.Invoke(this);
    }

    /// <summary>アプリ終了時にユーザー一時停止フラグを変更せず安全に通信停止・キャッシュフラッシュを行う。</summary>
    internal Task StopForShutdownAsync() =>
        StopInternalAsync(userInitiated: false, targetState: TorrentState.Paused);

    private async Task StopInternalAsync(bool userInitiated, TorrentState targetState)
    {
        if (userInitiated)
            IsUserPaused = true;

        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _cts;
            _cts = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        DisconnectAllPeers();
        if (_storage is not null)
        {
            await _storage.FlushAsync().ConfigureAwait(false);
            _storage.CloseHandles();
        }

        State = _engine.NetworkGuard.IsKillSwitchTripped ? TorrentState.StoppedByKillSwitch : targetState;
    }

    /// <summary>テストや停滞検知用に最終進行時刻を明示設定する（内部利用）。</summary>
    internal void SetLastProgressUtcForTest(DateTime utc) => LastProgressUtc = utc;

    /// <summary>保存済みファイルの全ピースを SHA-1 で強制再検証する。</summary>
    public async Task ForceRecheckAsync()
    {
        bool wasRunning = State is TorrentState.Downloading or TorrentState.Seeding;
        await PauseAsync().ConfigureAwait(false);
        if (_storage is not null && _picker is not null)
        {
            State = TorrentState.Checking;
            var verified = await _storage.VerifyExistingPiecesAsync(null, CancellationToken.None).ConfigureAwait(false);
            _picker.SetInitialHavePieces(verified);
            _audit.Info(AuditCategory.Storage, $"強制再チェック完了 ({Name}): {_picker.HaveCount}/{_picker.PieceCount} ピース有効");
        }
        if (wasRunning) Start();
        else State = TorrentState.Paused;
    }

    /// <summary>指定ファイルのダウンロード優先度を変更し、ピース優先度を再計算する。</summary>
    public void SetFilePriority(int fileIndex, FilePriority priority)
    {
        if (Metadata is null || fileIndex < 0 || fileIndex >= Metadata.Files.Count) return;
        if (Metadata.Files[fileIndex].Priority == priority) return;
        Metadata.Files[fileIndex].Priority = priority;
        _picker?.RecalculatePiecePriorities();
        OnStateChanged?.Invoke(this);
    }

    /// <summary>トラッカー・DHT・PEX で発見したピア候補を登録する。</summary>
    public void AddDiscoveredPeer(IPEndPoint ep)
    {
        if (ep.Port <= 0) return;
        _knownPeers.TryAdd(ep.ToString(), ep);
    }

    /// <summary>リスナーで受け付けたインバウンドピア接続をこのセッションへ紐づける。</summary>
    public async Task AttachInboundPeerAsync(PeerConnection conn)
    {
        if (State is TorrentState.Paused or TorrentState.Queued or TorrentState.StoppedByKillSwitch or TorrentState.Error)
        {
            conn.Dispose();
            return;
        }

        if (_peers.Count >= _engine.Settings.MaxConnectionsPerTorrent)
        {
            conn.Dispose();
            return;
        }

        var key = conn.RemoteEndPoint.ToString();
        if (!_peers.TryAdd(key, conn))
        {
            conn.Dispose();
            return;
        }

        WirePeerCallbacks(conn);
        if (Metadata is not null)
            conn.InitializeBitfieldSize(Metadata.PieceCount);

        await SendPostHandshakeMessagesAsync(conn, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        conn.StartReceiveLoop();
    }

    /// <summary>登録済み全トラッカーへ手動で再アナウンスを実行する。</summary>
    public void ForceReannounce()
    {
        if (_cts is { IsCancellationRequested: false })
            _ = Task.Run(() => AnnounceAllTrackersAsync("started", _cts.Token));
    }

    /// <summary>エクスプローラーで開く際の基準ディレクトリパスを返す。</summary>
    public string GetPrimaryOpenPath() => _storage?.GetPrimaryOpenPath() ?? SavePath;

    /// <summary>トレントが未完了（ダウンロード待ち/実行中）か。</summary>
    public bool IsIncomplete => Metadata is null || (_picker is not null && !_picker.IsComplete);

    /// <summary>セッションのメイン非同期ループ。</summary>
    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (_storage is not null && _picker is not null)
            {
                State = TorrentState.Checking;
                var verified = await _storage.VerifyExistingPiecesAsync(null, ct).ConfigureAwait(false);
                _picker.SetInitialHavePieces(verified);
                State = _picker.IsComplete ? TorrentState.Seeding : TorrentState.Downloading;
                LastProgressUtc = DateTime.UtcNow;
            }
            else
            {
                State = TorrentState.FetchingMetadata;
                LastProgressUtc = DateTime.UtcNow;
            }

            DateTime lastTrackerAnnounce = DateTime.MinValue;
            DateTime lastDhtLookup = DateTime.MinValue;

            while (!ct.IsCancellationRequested)
            {
                if (_engine.NetworkGuard.IsKillSwitchTripped)
                {
                    DisconnectAllPeers();
                    State = TorrentState.StoppedByKillSwitch;
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }

                if (_engine.Bandwidth.IsPausedBySchedule())
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }

                // 定期的なトラッカーアナウンス（3分間隔）
                if ((DateTime.UtcNow - lastTrackerAnnounce) > TimeSpan.FromMinutes(3) && _trackers.Count > 0)
                {
                    lastTrackerAnnounce = DateTime.UtcNow;
                    _ = Task.Run(() => AnnounceAllTrackersAsync(string.Empty, ct), ct);
                }

                // 定期的な DHT ピア探索（45秒間隔、Private トレントは除外）
                if (_engine.Settings.EnableDht && Metadata?.IsPrivate != true &&
                    (DateTime.UtcNow - lastDhtLookup) > TimeSpan.FromSeconds(45))
                {
                    lastDhtLookup = DateTime.UtcNow;
                    _ = Task.Run(() => _engine.Dht.LookupPeersAsync(InfoHash, AddDiscoveredPeer, ct), ct);
                }

                // ピア接続数の補充
                await ConnectMorePeersAsync(ct).ConfigureAwait(false);

                // 各ピアへのブロック要求・チョーク制御・速度更新
                await TickPeersAsync(ct).ConfigureAwait(false);

                // ダウンロード完了判定 → シード状態へ遷移
                if (Metadata is not null && _picker is not null)
                {
                    if (_picker.IsComplete && State == TorrentState.Downloading)
                    {
                        State = TorrentState.Seeding;
                        if (_storage is not null)
                            await _storage.FlushAsync().ConfigureAwait(false);
                        _audit.Info(AuditCategory.Engine, $"ダウンロード完了（シード開始）: {Name}");

                        // シード開始時自動削除や次キュー起動をエンジンへ通知
                        if (OnCompletedToSeeding is not null)
                            await OnCompletedToSeeding(this).ConfigureAwait(false);
                    }
                    else if (!_picker.IsComplete && State == TorrentState.Seeding)
                    {
                        State = TorrentState.Downloading;
                    }
                }

                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常な一時停止・終了
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            State = TorrentState.Error;
            _audit.Error(AuditCategory.Engine, $"トレントエラー ({Name}): {ex.Message}");
        }
    }

    private async Task AnnounceAllTrackersAsync(string ev, CancellationToken ct)
    {
        foreach (var tr in _trackers.ToList())
        {
            if (ct.IsCancellationRequested || _engine.NetworkGuard.IsKillSwitchTripped) break;
            var req = new TrackerAnnounceRequest(
                tr,
                InfoHash,
                _engine.LocalPeerId,
                _engine.ListenPort,
                TotalUploaded,
                TotalDownloaded,
                _picker?.GetRemainingWantedBytes() ?? 1,
                ev);

            var resp = await _engine.TrackerClient.AnnounceAsync(req, ct).ConfigureAwait(false);
            _trackerStatuses[tr] = new TrackerStatusSnapshot(
                tr,
                resp.StatusMessage,
                resp.Peers.Count,
                resp.Seeders,
                resp.Leechers,
                DateTime.Now.AddSeconds(resp.IntervalSeconds));

            foreach (var p in resp.Peers)
                AddDiscoveredPeer(p);
        }
    }

    private async Task ConnectMorePeersAsync(CancellationToken ct)
    {
        int maxPerTorrent = Math.Max(4, _engine.Settings.MaxConnectionsPerTorrent);
        if (_peers.Count >= maxPerTorrent || _engine.TotalConnectedPeers >= _engine.Settings.MaxGlobalConnections)
            return;

        var candidates = _knownPeers.Values
            .Where(ep => !_peers.ContainsKey(ep.ToString()))
            .Take(Math.Min(8, maxPerTorrent - _peers.Count))
            .ToList();

        foreach (var ep in candidates)
        {
            if (ct.IsCancellationRequested) break;
            var key = ep.ToString();
            _ = Task.Run(async () =>
            {
                try
                {
                    var conn = await PeerConnection.ConnectOutboundAsync(
                        ep, InfoHash, _engine.LocalPeerId, _engine.NetworkGuard, _engine.Settings, _audit, ct)
                        .ConfigureAwait(false);

                    if (!_peers.TryAdd(key, conn))
                    {
                        conn.Dispose();
                        return;
                    }

                    WirePeerCallbacks(conn);
                    if (Metadata is not null)
                        conn.InitializeBitfieldSize(Metadata.PieceCount);

                    await SendPostHandshakeMessagesAsync(conn, ct).ConfigureAwait(false);
                    conn.StartReceiveLoop();
                }
                catch
                {
                    _knownPeers.TryRemove(key, out _);
                }
            }, ct);
        }
    }

    private async Task SendPostHandshakeMessagesAsync(PeerConnection conn, CancellationToken ct)
    {
        await conn.SendExtendedHandshakeAsync(
            _engine.Settings.AnonymousMode,
            _engine.Settings.EnablePex && Metadata?.IsPrivate != true,
            Metadata?.RawInfoBytes.Length ?? 0,
            ct).ConfigureAwait(false);

        if (_picker is not null && _picker.HaveCount > 0)
            await conn.SendBitfieldAsync(_picker.BuildBitfieldBytes(), ct).ConfigureAwait(false);
    }

    private void WirePeerCallbacks(PeerConnection conn)
    {
        conn.OnBitfieldReceived = (p, bf) => _picker?.AddPeerBitfield(bf);
        conn.OnHaveReceived = (p, idx) => _picker?.IncrementAvailability(idx);
        conn.OnPexPeersReceived = (p, peers) =>
        {
            if (!_engine.Settings.EnablePex || Metadata?.IsPrivate == true) return;
            foreach (var ep in peers) AddDiscoveredPeer(ep);
        };
        conn.OnMetadataPieceReceived = HandleMetadataPiece;
        conn.OnMetadataPieceRequested = idx =>
        {
            if (Metadata is null) return null;
            int offset = idx * 16384;
            if (offset >= Metadata.RawInfoBytes.Length) return null;
            int len = Math.Min(16384, Metadata.RawInfoBytes.Length - offset);
            return Metadata.RawInfoBytes.AsSpan(offset, len).ToArray();
        };
        conn.OnBlockReceived = HandleBlockReceivedAsync;
        conn.OnBlockRequested = HandleBlockRequestedAsync;
        conn.OnDisconnected = p =>
        {
            if (_peers.TryRemove(p.RemoteEndPoint.ToString(), out _))
                _picker?.RemovePeerBitfield(p.PeerBitfield);
        };
    }

    private void HandleMetadataPiece(PeerConnection peer, int pieceIdx, int totalSize, byte[] data)
    {
        if (Metadata is not null || totalSize <= 0 || totalSize > 32 * 1024 * 1024) return;
        _expectedMetadataSize = totalSize;
        _metadataPieces[pieceIdx] = data;
        LastProgressUtc = DateTime.UtcNow;

        int pieceCount = (totalSize + 16383) / 16384;
        if (_metadataPieces.Count < pieceCount) return;

        var rawInfo = new byte[totalSize];
        for (int i = 0; i < pieceCount; i++)
        {
            if (!_metadataPieces.TryGetValue(i, out var part)) return;
            Buffer.BlockCopy(part, 0, rawInfo, i * 16384, Math.Min(part.Length, totalSize - i * 16384));
        }

        var actualHash = SHA1.HashData(rawInfo);
        if (!actualHash.AsSpan().SequenceEqual(InfoHash))
        {
            _metadataPieces.Clear();
            return;
        }

        var meta = TorrentMetadata.FromRawInfoBytes(rawInfo, _trackers);
        Metadata = meta;
        InitializeMetadataComponents(meta);
        foreach (var p in _peers.Values)
            p.InitializeBitfieldSize(meta.PieceCount);
        State = TorrentState.Downloading;
        LastProgressUtc = DateTime.UtcNow;
        _audit.Info(AuditCategory.Engine, $"Magnet メタデータ取得完了: {meta.Name} ({meta.Files.Count} ファイル)");
        OnStateChanged?.Invoke(this);
    }

    private async Task HandleBlockReceivedAsync(PeerConnection peer, int pieceIdx, int offset, byte[] data)
    {
        if (_picker is null || _storage is null) return;

        var ct = _cts?.Token ?? CancellationToken.None;
        await _engine.Bandwidth.ConsumeDownloadAsync(data.Length, _dlBucket, DownloadLimitKBps, ct).ConfigureAwait(false);
        Interlocked.Add(ref _totalDownloaded, data.Length);
        LastProgressUtc = DateTime.UtcNow;

        var (completed, hashValid, fullPiece) = _picker.ReceiveBlock(pieceIdx, offset, data);
        if (completed)
        {
            if (hashValid && fullPiece is not null)
            {
                await _storage.WritePieceAsync(pieceIdx, fullPiece, ct).ConfigureAwait(false);
                foreach (var p in _peers.Values)
                    _ = p.SendHaveAsync(pieceIdx, ct);
            }
            else
            {
                peer.HashFailStrikes++;
                _audit.Warn(AuditCategory.Security, $"ピース #{pieceIdx} の SHA-1 ハッシュ不一致 ({peer.RemoteEndPoint}) - ストライク {peer.HashFailStrikes}");
                if (peer.HashFailStrikes >= 3)
                    peer.Dispose();
            }
        }
    }

    private async Task HandleBlockRequestedAsync(PeerConnection peer, int pieceIdx, int offset, int length)
    {
        if (_picker is null || _storage is null || !_picker.HasPiece(pieceIdx)) return;

        var ct = _cts?.Token ?? CancellationToken.None;
        var block = await _storage.ReadBlockAsync(pieceIdx, offset, length, ct).ConfigureAwait(false);
        if (block is null) return;

        await _engine.Bandwidth.ConsumeUploadAsync(block.Length, _ulBucket, UploadLimitKBps, ct).ConfigureAwait(false);
        await peer.SendPieceAsync(pieceIdx, offset, block, ct).ConfigureAwait(false);
        Interlocked.Add(ref _totalUploaded, block.Length);
    }

    private async Task TickPeersAsync(CancellationToken ct)
    {
        int queueDepth = Math.Clamp(_engine.Settings.RequestQueueDepth, 4, 128);
        int uploadSlots = Math.Max(1, _engine.Settings.MaxUploadSlots);
        int unchokedCount = 0;

        foreach (var peer in _peers.Values)
        {
            if (ct.IsCancellationRequested) break;
            peer.UpdateSpeedWindow();

            // Magnet メタデータ取得中
            if (Metadata is null && peer.RemoteMetadataExtId > 0 && peer.RemoteMetadataSize > 0)
            {
                int totalPieces = (peer.RemoteMetadataSize + 16383) / 16384;
                for (int i = 0; i < totalPieces && i < 16; i++)
                {
                    if (!_metadataPieces.ContainsKey(i))
                        await peer.RequestMetadataPieceAsync(i, ct).ConfigureAwait(false);
                }
                continue;
            }

            if (_picker is null) continue;

            // アップロードスロット割り当て（Unchoke / Choke）
            if (peer.PeerInterestedInUs && unchokedCount < uploadSlots)
            {
                await peer.SendChokeAsync(false, ct).ConfigureAwait(false);
                unchokedCount++;
            }
            else if (!peer.PeerInterestedInUs && !peer.AmChokingPeer)
            {
                await peer.SendChokeAsync(true, ct).ConfigureAwait(false);
            }

            // ダウンロード関心通知 & パイプライン要求
            bool wanted = _picker.PeerHasWantedPiece(peer.PeerBitfield);
            await peer.SendInterestedAsync(wanted, ct).ConfigureAwait(false);

            if (wanted && !peer.PeerChokingUs)
            {
                int availableSlots = queueDepth - peer.InFlightCount;
                if (availableSlots > 0)
                {
                    var picks = _picker.PickBlocks(peer.PeerBitfield, availableSlots, peer.SnapshotInFlight());
                    foreach (var req in picks)
                        await peer.SendRequestAsync(req, ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>接続中のすべてのピアソケットを即座に切断する（Kill-Switch・一時停止用）。</summary>
    public void DisconnectAllPeers()
    {
        foreach (var kv in _peers.ToArray())
        {
            if (_peers.TryRemove(kv.Key, out var conn))
                conn.Dispose();
        }
    }

    /// <summary>UI 描画用の不変スナップショットを生成する。</summary>
    public TorrentSnapshot GetSnapshot(bool includeDetails = false)
    {
        double dlBps = 0, ulBps = 0;
        var peerList = includeDetails ? new List<PeerSnapshot>() : null;
        foreach (var p in _peers.Values)
        {
            dlBps += p.DownloadSpeedBps;
            ulBps += p.UploadSpeedBps;
            if (peerList is not null)
                peerList.Add(p.GetSnapshot());
        }

        double progress = _picker?.GetProgressPercent() ?? 0.0;
        long totalLen = Metadata?.TotalLength ?? 0;
        long remBytes = _picker?.GetRemainingWantedBytes() ?? 0;
        TimeSpan? eta = dlBps > 10 && remBytes > 0 ? TimeSpan.FromSeconds(remBytes / dlBps) : null;
        long dl = TotalDownloaded;
        long ul = TotalUploaded;
        double ratio = dl > 0 ? (double)ul / dl : 0.0;

        var files = new List<FileProgressSnapshot>();
        if (includeDetails && Metadata is not null && _picker is not null)
        {
            foreach (var f in Metadata.Files)
            {
                files.Add(new FileProgressSnapshot(
                    f.Index, f.RelativePath, f.Length, _picker.GetFileProgressPercent(f), f.Priority));
            }
        }

        return new TorrentSnapshot(
            InfoHashHex,
            Name,
            State,
            QueueOrder,
            totalLen,
            progress,
            _peers.Count,
            _knownPeers.Count,
            dlBps,
            ulBps,
            dl,
            ul,
            ratio,
            eta,
            SavePath,
            SequentialDownload,
            DownloadLimitKBps,
            UploadLimitKBps,
            _picker?.PieceCount ?? 0,
            _picker?.HaveCount ?? 0,
            includeDetails ? _picker?.SnapshotHavePieces() : null,
            files,
            peerList ?? new List<PeerSnapshot>(),
            includeDetails ? _trackerStatuses.Values.ToList() : new List<TrackerStatusSnapshot>(),
            ErrorMessage);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        DisconnectAllPeers();
        try { _storage?.FlushAsync().GetAwaiter().GetResult(); } catch { }
        _storage?.Dispose();
        _cts?.Dispose();
    }
}
