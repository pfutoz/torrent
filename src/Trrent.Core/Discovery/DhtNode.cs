using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Trrent.Core.Audit;
using Trrent.Core.Bencode;
using Trrent.Core.Config;
using Trrent.Core.Network;

namespace Trrent.Core.Discovery;

public sealed record DhtPeerNode(byte[] NodeId, IPEndPoint EndPoint, DateTime LastSeen);

/// <summary>
/// Self-made Mainline DHT (BEP 5) Kademlia node over UDP.
/// Respects NetworkGuard NIC binding & Kill-Switch, plus all imported uTorrent Web DhtSettings.
/// </summary>
public sealed class DhtNode : IDisposable
{
    private readonly NetworkGuard _networkGuard;
    private readonly AuditLog _audit;
    private readonly byte[] _nodeId;
    private readonly ConcurrentDictionary<string, DhtPeerNode> _routingTable = new();
    private readonly ConcurrentDictionary<string, Action<IPEndPoint>> _activeLookups = new();
    private readonly ConcurrentDictionary<string, byte[]> _pendingTx = new();

    private DhtSettings _settings;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private int _txCounter;

    public int NodeCount => _routingTable.Count;
    public bool IsRunning => _udp is not null && _cts is { IsCancellationRequested: false };

    public DhtNode(NetworkGuard networkGuard, AuditLog audit, DhtSettings settings)
    {
        _networkGuard = networkGuard;
        _audit = audit;
        _settings = settings.Clone();
        _nodeId = RandomNumberGenerator.GetBytes(20);
    }

    public void UpdateSettings(DhtSettings settings) => _settings = settings.Clone();

    public void Start(int listenPort, IEnumerable<string> bootstrapNodes)
    {
        Stop();
        if (_networkGuard.IsKillSwitchTripped)
        {
            _audit.Blocked(AuditCategory.Dht, "Kill-Switch 作動中のため DHT 起動を保留しました。");
            return;
        }

        try
        {
            _udp = _networkGuard.CreateBoundUdpClient(listenPort);
            _cts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
            _audit.Info(AuditCategory.Dht, $"Mainline DHT 開始 (UDP ポート {((IPEndPoint)_udp.Client.LocalEndPoint!).Port}, branching={_settings.SearchBranching})");

            _ = Task.Run(() => BootstrapAsync(bootstrapNodes.ToList(), _cts.Token));
        }
        catch (Exception ex)
        {
            _audit.Warn(AuditCategory.Dht, $"DHT 起動失敗: {ex.Message}");
            Stop();
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        _udp = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async Task LookupPeersAsync(byte[] infoHash, Action<IPEndPoint> onPeerFound, CancellationToken ct)
    {
        if (!IsRunning || _networkGuard.IsKillSwitchTripped)
            return;

        var hex = Convert.ToHexString(infoHash).ToLowerInvariant();
        _activeLookups[hex] = onPeerFound;

        int branching = Math.Clamp(_settings.SearchBranching, 3, 16);
        var closest = GetClosestNodes(infoHash, Math.Max(branching * 3, 16));

        foreach (var node in closest)
        {
            if (ct.IsCancellationRequested || _networkGuard.IsKillSwitchTripped)
                break;
            await SendGetPeersAsync(node.EndPoint, infoHash, ct).ConfigureAwait(false);
        }
    }

    private async Task BootstrapAsync(List<string> bootstrapNodes, CancellationToken ct)
    {
        foreach (var entry in bootstrapNodes)
        {
            if (ct.IsCancellationRequested || _networkGuard.IsKillSwitchTripped)
                break;

            try
            {
                int idx = entry.LastIndexOf(':');
                if (idx <= 0 || !int.TryParse(entry[(idx + 1)..], out int port))
                    continue;
                var host = entry[..idx];

                IPAddress? ip = null;
                if (!IPAddress.TryParse(host, out ip))
                {
                    var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
                    ip = addrs.FirstOrDefault();
                }

                if (ip is not null)
                {
                    await SendFindNodeAsync(new IPEndPoint(ip, port), _nodeId, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore unreachable bootstrap host
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                if (_networkGuard.IsKillSwitchTripped)
                    continue;

                if (BencodeCodec.Decode(result.Buffer) is BDict msg)
                    HandleKrpcMessage(msg, result.RemoteEndPoint);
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
                // Ignore malformed UDP packets
            }
        }
    }

    private void HandleKrpcMessage(BDict msg, IPEndPoint remote)
    {
        if (!msg.TryGetString("y", out var msgType))
            return;

        if (msgType == "r" && msg.TryGetDict("r", out var r))
        {
            if (r.TryGetBytes("id", out var remoteId) && remoteId.Length == 20)
                AddOrUpdateNode(remoteId, remote);

            if (r.TryGetBytes("nodes", out var compactNodes))
            {
                ParseCompactNodes(compactNodes, out var discoveredNodes);
                foreach (var n in discoveredNodes)
                    AddOrUpdateNode(n.NodeId, n.EndPoint);
            }

            if (r.TryGetList("values", out var valuesList) &&
                msg.TryGetBytes("t", out var txBytes) &&
                _pendingTx.TryGetValue(Convert.ToHexString(txBytes), out var targetHash))
            {
                var hex = Convert.ToHexString(targetHash).ToLowerInvariant();
                if (_activeLookups.TryGetValue(hex, out var cb))
                {
                    foreach (var v in valuesList.Items)
                    {
                        if (v is BBytes pb && pb.Value.Length == 6)
                        {
                            var ip = new IPAddress(pb.Value.AsSpan(0, 4));
                            int port = BinaryPrimitives.ReadUInt16BigEndian(pb.Value.AsSpan(4, 2));
                            if (port > 0 && !ip.Equals(IPAddress.Any))
                                cb(new IPEndPoint(ip, port));
                        }
                    }
                }
            }
        }
        else if (msgType == "q" && !_settings.ReadOnly && msg.TryGetString("q", out var query) &&
                 msg.TryGetBytes("t", out var tx) && msg.TryGetDict("a", out var a))
        {
            if (a.TryGetBytes("id", out var qId) && qId.Length == 20)
                AddOrUpdateNode(qId, remote);

            if (query == "ping")
            {
                var reply = new BDict();
                reply.Set("t", tx);
                reply.Set("y", "r");
                var body = new BDict();
                body.Set("id", _nodeId);
                reply["r"] = body;
                _ = SendPacketAsync(reply, remote, CancellationToken.None);
            }
        }
    }

    private async Task SendFindNodeAsync(IPEndPoint ep, byte[] targetId, CancellationToken ct)
    {
        var tx = NextTx();
        var msg = new BDict();
        msg.Set("t", tx);
        msg.Set("y", "q");
        msg.Set("q", "find_node");
        var a = new BDict();
        a.Set("id", _nodeId);
        a.Set("target", targetId);
        msg["a"] = a;
        await SendPacketAsync(msg, ep, ct).ConfigureAwait(false);
    }

    private async Task SendGetPeersAsync(IPEndPoint ep, byte[] infoHash, CancellationToken ct)
    {
        var tx = NextTx();
        _pendingTx[Convert.ToHexString(tx)] = infoHash;
        if (_pendingTx.Count > 2048)
            _pendingTx.Clear();

        var msg = new BDict();
        msg.Set("t", tx);
        msg.Set("y", "q");
        msg.Set("q", "get_peers");
        var a = new BDict();
        a.Set("id", _nodeId);
        a.Set("info_hash", infoHash);
        msg["a"] = a;
        await SendPacketAsync(msg, ep, ct).ConfigureAwait(false);
    }

    private async Task SendPacketAsync(BDict msg, IPEndPoint ep, CancellationToken ct)
    {
        if (_udp is null || _networkGuard.IsKillSwitchTripped) return;
        try
        {
            var bytes = BencodeCodec.Encode(msg);
            await _udp.SendAsync(bytes, ep, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transient UDP send failures
        }
    }

    private void AddOrUpdateNode(byte[] id, IPEndPoint ep)
    {
        if (ep.Port <= 0) return;
        if (_settings.IgnoreDarkInternet && IsPrivateOrLoopback(ep.Address))
            return;

        int maxNodes = Math.Clamp(_settings.MaxPeers, 64, 2000);
        if (_routingTable.Count >= maxNodes && !_routingTable.ContainsKey(ep.ToString()))
            return;

        _routingTable[ep.ToString()] = new DhtPeerNode(id, ep, DateTime.UtcNow);
    }

    private List<DhtPeerNode> GetClosestNodes(byte[] target, int count)
    {
        return _routingTable.Values
            .OrderBy(n => XorLeadingScore(n.NodeId, target))
            .Take(count)
            .ToList();
    }

    private static ulong XorLeadingScore(byte[] a, byte[] b)
    {
        ulong score = 0;
        for (int i = 0; i < 8 && i < a.Length && i < b.Length; i++)
            score = (score << 8) | (byte)(a[i] ^ b[i]);
        return score;
    }

    private static void ParseCompactNodes(byte[] data, out List<DhtPeerNode> nodes)
    {
        nodes = new List<DhtPeerNode>();
        for (int i = 0; i + 26 <= data.Length; i += 26)
        {
            var id = data.AsSpan(i, 20).ToArray();
            var ip = new IPAddress(data.AsSpan(i + 20, 4));
            int port = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 24, 2));
            if (port > 0 && !ip.Equals(IPAddress.Any))
                nodes.Add(new DhtPeerNode(id, new IPEndPoint(ip, port), DateTime.UtcNow));
        }
    }

    private static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    private byte[] NextTx()
    {
        int n = Interlocked.Increment(ref _txCounter);
        return new[] { (byte)((n >> 8) & 0xFF), (byte)(n & 0xFF) };
    }

    public void Dispose() => Stop();
}
