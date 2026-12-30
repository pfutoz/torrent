using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Trrent.Core.Audit;
using Trrent.Core.Config;
using Trrent.Core.Discovery;
using Trrent.Core.Network;
using Trrent.Core.Protocol;

namespace Trrent.Core.Engine;

public enum TorrentState
{
    FetchingMetadata,
    Checking,
    Downloading,
    Seeding,
    Paused,
    StoppedByKillSwitch,
    Error
}

public sealed record TrackerStatusSnapshot(
    string Url,
    string Status,
    int PeersFound,
    int Seeders,
    int Leechers,
    DateTime? NextAnnounceAt);

public sealed record FileProgressSnapshot(
    int Index,
    string RelativePath,
    long Length,
    double ProgressPercent,
    FilePriority Priority);

public sealed record TorrentSnapshot(
    string InfoHashHex,
    string Name,
    TorrentState State,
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

    public byte[] InfoHash { get; }
    public string InfoHashHex => Convert.ToHexString(InfoHash).ToLowerInvariant();
    public string Name { get; private set; }
    public string SavePath { get; private set; }
    public TorrentMetadata? Metadata { get; private set; }
    public TorrentState State { get; private set; }
    public bool SequentialDownload
    {
        get => _picker?.SequentialDownload ?? _sequentialPending;
        set
        {
            _sequentialPending = value;
            if (_picker is not null) _picker.SequentialDownload = value;
        }
    }
    private bool _sequentialPending;

    public int DownloadLimitKBps { get; set; }
    public int UploadLimitKBps { get; set; }
    public long TotalDownloaded => Interlocked.Read(ref _totalDownloaded);
    public long TotalUploaded => Interlocked.Read(ref _totalUploaded);
    public string? ErrorMessage { get; private set; }

    private long _totalDownloaded;
    private long _totalUploaded;
    private readonly List<string> _trackers;

    public TorrentSession(
        TorrentEngine engine,
        TorrentMetadata metadata,
        string savePath,
        bool sequential)
    {
        _engine = engine;
        _audit = engine.Audit;
        Metadata = metadata;
        InfoHash = metadata.InfoHash;
        Name = metadata.Name;
        SavePath = savePath;
        _sequentialPending = sequential;
        _trackers = new List<string>(metadata.Trackers);
        InitializeMetadataComponents(metadata);
        State = TorrentState.Paused;
    }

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

    public void Start()
    {
        if (_disposed) return;
        if (_engine.NetworkGuard.IsKillSwitchTripped)
        {
            State = TorrentState.StoppedByKillSwitch;
            return;
        }

        lock (_sync)
        {
            if (_cts is not null && !_cts.IsCancellationRequested)
                return;
            _cts = new CancellationTokenSource();
            State = Metadata is null ? TorrentState.FetchingMetadata : TorrentState.Checking;
            _mainLoopTask = Task.Run(() => RunAsync(_cts.Token));
        }
    }

    public async Task PauseAsync()
    {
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

        State = _engine.NetworkGuard.IsKillSwitchTripped ? TorrentState.StoppedByKillSwitch : TorrentState.Paused;
    }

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

    public void SetFilePriority(int fileIndex, FilePriority priority)
    {
        if (Metadata is null || fileIndex < 0 || fileIndex >= Metadata.Files.Count) return;
        Metadata.Files[fileIndex].Priority = priority;
        _picker?.RecalculatePiecePriorities();
    }

    public void AddDiscoveredPeer(IPEndPoint ep)
    {
        if (ep.Port <= 0) return;
        _knownPeers.TryAdd(ep.ToString(), ep);
    }

    public async Task AttachInboundPeerAsync(PeerConnection conn)
    {
        if (State is TorrentState.Paused or TorrentState.StoppedByKillSwitch or TorrentState.Error)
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

    public void ForceReannounce()
    {
        if (_cts is { IsCancellationRequested: false })
            _ = Task.Run(() => AnnounceAllTrackersAsync("started", _cts.Token));
    }

    public string GetPrimaryOpenPath() => _storage?.GetPrimaryOpenPath() ?? SavePath;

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
            }
            else
            {
                State = TorrentState.FetchingMetadata;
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

                // Periodic tracker announce
                if ((DateTime.UtcNow - lastTrackerAnnounce) > TimeSpan.FromMinutes(3) && _trackers.Count > 0)
                {
                    lastTrackerAnnounce = DateTime.UtcNow;
                    _ = Task.Run(() => AnnounceAllTrackersAsync(string.Empty, ct), ct);
                }

                // Periodic DHT peer lookup
                if (_engine.Settings.EnableDht && Metadata?.IsPrivate != true &&
                    (DateTime.UtcNow - lastDhtLookup) > TimeSpan.FromSeconds(45))
                {
                    lastDhtLookup = DateTime.UtcNow;
                    _ = Task.Run(() => _engine.Dht.LookupPeersAsync(InfoHash, AddDiscoveredPeer, ct), ct);
                }

                // Connect to discovered peers up to MaxConnectionsPerTorrent
                await ConnectMorePeersAsync(ct).ConfigureAwait(false);

                // Drive peer requests, choking, and speed stats
                await TickPeersAsync(ct).ConfigureAwait(false);

                if (Metadata is not null && _picker is not null)
                {
                    if (_picker.IsComplete && State == TorrentState.Downloading)
                    {
                        State = TorrentState.Seeding;
                        if (_storage is not null)
                            await _storage.FlushAsync().ConfigureAwait(false);
                        _audit.Info(AuditCategory.Engine, $"ダウンロード完了: {Name}");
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
            // Normal pause/stop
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
        _audit.Info(AuditCategory.Engine, $"Magnet メタデータ取得完了: {meta.Name} ({meta.Files.Count} ファイル)");
    }

    private async Task HandleBlockReceivedAsync(PeerConnection peer, int pieceIdx, int offset, byte[] data)
    {
        if (_picker is null || _storage is null) return;

        var ct = _cts?.Token ?? CancellationToken.None;
        await _engine.Bandwidth.ConsumeDownloadAsync(data.Length, _dlBucket, DownloadLimitKBps, ct).ConfigureAwait(false);
        Interlocked.Add(ref _totalDownloaded, data.Length);

        var (completed, hashValid, fullPiece) = _picker.ReceiveBlock(pieceIdx, offset, data);
        if (completed)
        {
            if (hashValid && fullPiece is not null)
            {
                await _storage.WritePieceAsync(pieceIdx, fullPiece, ct).ConfigureAwait(false);
                // Broadcast Have to connected peers
                foreach (var p in _peers.Values)
                {
                    _ = p.SendHaveAsync(pieceIdx, ct);
                }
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

            // Magnet metadata fetching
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

            // Upload choking policy (Simple slot allocation)
            if (peer.PeerInterestedInUs && unchokedCount < uploadSlots)
            {
                await peer.SendChokeAsync(false, ct).ConfigureAwait(false);
                unchokedCount++;
            }
            else if (!peer.PeerInterestedInUs && !peer.AmChokingPeer)
            {
                await peer.SendChokeAsync(true, ct).ConfigureAwait(false);
            }

            // Download interest & pipelined block requests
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

    public void DisconnectAllPeers()
    {
        foreach (var kv in _peers.ToArray())
        {
            if (_peers.TryRemove(kv.Key, out var conn))
                conn.Dispose();
        }
    }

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
