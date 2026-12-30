using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Trrent.Core.Audit;
using Trrent.Core.Config;
using Trrent.Core.Crypto;
using Trrent.Core.Discovery;
using Trrent.Core.Network;
using Trrent.Core.Protocol;

namespace Trrent.Core.Engine;

public sealed class TorrentEngine : IDisposable
{
    private readonly ConcurrentDictionary<string, TorrentSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _listenerLock = new();

    private Socket? _listenerSocket;
    private CancellationTokenSource? _listenerCts;
    private bool _disposed;

    public AppSettings Settings { get; private set; }
    public AuditLog Audit { get; }
    public NetworkGuard NetworkGuard { get; }
    public DhtNode Dht { get; }
    public TrackerClient TrackerClient { get; }
    public BandwidthController Bandwidth { get; }
    public DiskCache DiskCache { get; }
    public byte[] LocalPeerId { get; private set; }
    public int ListenPort { get; private set; }

    public int TotalConnectedPeers => _sessions.Values.Sum(s => s.GetSnapshot().ConnectedPeers);

    public TorrentEngine(AppSettings settings)
    {
        Settings = settings;
        Audit = new AuditLog(Math.Clamp(settings.AlertQueueSize / 20, 500, 10000));
        NetworkGuard = new NetworkGuard(Audit);
        Dht = new DhtNode(NetworkGuard, Audit, settings.Dht);
        TrackerClient = new TrackerClient(NetworkGuard, Audit);
        Bandwidth = new BandwidthController(settings);
        DiskCache = new DiskCache(settings.DiskCacheSizeMb);
        LocalPeerId = GeneratePeerId(settings);

        NetworkGuard.KillSwitchStateChanged += OnKillSwitchStateChanged;
        NetworkGuard.Configure(settings.BoundInterfaceId, settings.BoundInterfaceName, settings.KillSwitchEnabled);
    }

    public void Start()
    {
        Audit.Info(AuditCategory.Engine, $"Trrent コアエンジン起動 (暗号化={Settings.EncryptionMode}, 匿名モード={Settings.AnonymousMode}, キャッシュ={Settings.DiskCacheSizeMb}MB)");
        StartListener();
        if (Settings.EnableDht && !NetworkGuard.IsKillSwitchTripped)
            Dht.Start(Settings.ListenPort, Settings.DhtBootstrapNodes);
    }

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

        Audit.Info(AuditCategory.Engine,
            $"設定を適用しました (DL上限={newSettings.GlobalDownloadLimitKBps} KB/s, UL上限={newSettings.GlobalUploadLimitKBps} KB/s, 低速DL={newSettings.AltDownloadLimitKBps} KB/s, 低速UL={newSettings.AltUploadLimitKBps} KB/s)");
    }

    public bool ContainsTorrent(string infoHashHex) =>
        _sessions.ContainsKey(infoHashHex);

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

        Audit.Info(AuditCategory.Engine, $"個別帯域制限を保存しました ({infoHashHex[..Math.Min(8, infoHashHex.Length)]}...): DL={downloadLimitKBps} KB/s, UL={uploadLimitKBps} KB/s");
    }

    public TorrentSession AddTorrent(TorrentMetadata metadata, string? savePath = null, bool? sequential = null, bool autoStart = true)
    {
        if (_sessions.TryGetValue(metadata.InfoHashHex, out var existing))
            return existing;

        var session = new TorrentSession(
            this,
            metadata,
            string.IsNullOrWhiteSpace(savePath) ? Settings.SavePath : savePath,
            sequential ?? Settings.SequentialByDefault);

        if (Settings.PerTorrentLimits.TryGetValue(metadata.InfoHashHex, out var savedLimit))
        {
            session.DownloadLimitKBps = savedLimit.DownloadLimitKBps;
            session.UploadLimitKBps = savedLimit.UploadLimitKBps;
        }

        if (_sessions.TryAdd(metadata.InfoHashHex, session))
        {
            Audit.Info(AuditCategory.Engine, $"トレント追加: {metadata.Name} ({metadata.InfoHashHex[..8]}...)");
            if (autoStart) session.Start();
        }
        return session;
    }

    public TorrentSession AddMagnet(MagnetLink magnet, string? savePath = null, bool? sequential = null, bool autoStart = true)
    {
        if (_sessions.TryGetValue(magnet.InfoHashHex, out var existing))
            return existing;

        var session = new TorrentSession(
            this,
            magnet,
            string.IsNullOrWhiteSpace(savePath) ? Settings.SavePath : savePath,
            sequential ?? Settings.SequentialByDefault);

        if (Settings.PerTorrentLimits.TryGetValue(magnet.InfoHashHex, out var savedLimit))
        {
            session.DownloadLimitKBps = savedLimit.DownloadLimitKBps;
            session.UploadLimitKBps = savedLimit.UploadLimitKBps;
        }

        if (_sessions.TryAdd(magnet.InfoHashHex, session))
        {
            Audit.Info(AuditCategory.Engine, $"Magnet 追加: {magnet.DisplayName} ({magnet.InfoHashHex[..8]}...)");
            if (autoStart) session.Start();
        }
        return session;
    }

    public TorrentSession? GetSession(string infoHashHex) =>
        _sessions.TryGetValue(infoHashHex, out var s) ? s : null;

    public async Task RemoveTorrentAsync(string infoHashHex)
    {
        if (_sessions.TryRemove(infoHashHex, out var session))
        {
            await session.PauseAsync().ConfigureAwait(false);
            session.Dispose();
            Audit.Info(AuditCategory.Engine, $"トレント削除: {session.Name}");
        }
    }

    public List<TorrentSnapshot> GetAllSnapshots(string? detailedInfoHash = null)
    {
        return _sessions.Values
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

    public async Task ShutdownAsync()
    {
        StopListener();
        Dht.Stop();
        foreach (var s in _sessions.Values)
            await s.PauseAsync().ConfigureAwait(false);
        await DiskCache.FlushAllAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkGuard.KillSwitchStateChanged -= OnKillSwitchStateChanged;
        StopListener();
        Dht.Dispose();
        foreach (var s in _sessions.Values)
            s.Dispose();
        _sessions.Clear();
        NetworkGuard.Dispose();
    }
}
