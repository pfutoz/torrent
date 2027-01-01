using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Torrent.Core.Audit;
using Torrent.Core.Bencode;
using Torrent.Core.Network;

namespace Torrent.Core.Discovery;

public sealed record TrackerAnnounceRequest(
    string TrackerUrl,
    byte[] InfoHash,
    byte[] PeerId,
    int ListenPort,
    long Uploaded,
    long Downloaded,
    long Left,
    string Event); // "", "started", "completed", "stopped"

public sealed record TrackerAnnounceResponse(
    bool Success,
    string StatusMessage,
    int IntervalSeconds,
    int Seeders,
    int Leechers,
    List<IPEndPoint> Peers);

/// <summary>
/// HTTP/HTTPS トラッカー（BEP 3）および UDP トラッカー（BEP 15）への Announce 通信クライアント。
/// すべての通信は NetworkGuard でバインド済みのソケットを経由するため、VPN 外への IP リークを防止する。
/// </summary>
public sealed class TrackerClient
{
    private const long UdpProtocolId = 0x41727101980;
    private readonly NetworkGuard _networkGuard;
    private readonly AuditLog _audit;

    public TrackerClient(NetworkGuard networkGuard, AuditLog audit)
    {
        _networkGuard = networkGuard;
        _audit = audit;
    }

    public async Task<TrackerAnnounceResponse> AnnounceAsync(TrackerAnnounceRequest req, CancellationToken ct)
    {
        _networkGuard.EnsureTrafficAllowed();

        if (!Uri.TryCreate(req.TrackerUrl, UriKind.Absolute, out var uri))
            return Fail("無効なトラッカーURL");

        try
        {
            if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                return await AnnounceHttpAsync(uri, req, ct).ConfigureAwait(false);
            }

            if (uri.Scheme.Equals("udp", StringComparison.OrdinalIgnoreCase))
            {
                return await AnnounceUdpAsync(uri, req, ct).ConfigureAwait(false);
            }

            return Fail($"未対応プロトコル: {uri.Scheme}");
        }
        catch (KillSwitchTrippedException ex)
        {
            return Fail(ex.Message);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private async Task<TrackerAnnounceResponse> AnnounceHttpAsync(Uri uri, TrackerAnnounceRequest req, CancellationToken ct)
    {
        var sep = string.IsNullOrEmpty(uri.Query) ? "?" : "&";
        var url = new StringBuilder(uri.AbsoluteUri)
            .Append(sep)
            .Append("info_hash=").Append(PercentEncodeBytes(req.InfoHash))
            .Append("&peer_id=").Append(PercentEncodeBytes(req.PeerId))
            .Append("&port=").Append(req.ListenPort)
            .Append("&uploaded=").Append(req.Uploaded)
            .Append("&downloaded=").Append(req.Downloaded)
            .Append("&left=").Append(req.Left)
            .Append("&compact=1&numwant=80");

        if (!string.IsNullOrEmpty(req.Event))
            url.Append("&event=").Append(req.Event);

        using var http = _networkGuard.CreateBoundHttpClient(TimeSpan.FromSeconds(12));
        using var resp = await http.GetAsync(url.ToString(), ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return Fail($"HTTP {(int)resp.StatusCode}");

        var body = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (BencodeCodec.Decode(body) is not BDict dict)
            return Fail("トラッカー応答のデコード失敗");

        if (dict.TryGetString("failure reason", out var failure))
            return Fail(failure);

        int interval = dict.TryGetInt("interval", out long iv) ? (int)Math.Clamp(iv, 30, 3600) : 900;
        int seeders = dict.TryGetInt("complete", out long comp) ? (int)comp : 0;
        int leechers = dict.TryGetInt("incomplete", out long incomp) ? (int)incomp : 0;

        var peers = new List<IPEndPoint>();
        if (dict.TryGetBytes("peers", out var compactPeers))
        {
            ParseCompactPeers(compactPeers, peers);
        }
        else if (dict.TryGetList("peers", out var peerList))
        {
            foreach (var item in peerList.Items)
            {
                if (item is BDict pd &&
                    pd.TryGetString("ip", out var ipStr) &&
                    pd.TryGetInt("port", out long port) &&
                    IPAddress.TryParse(ipStr, out var ip) && port > 0 && port <= 65535)
                {
                    peers.Add(new IPEndPoint(ip, (int)port));
                }
            }
        }

        _audit.Info(AuditCategory.Tracker, $"HTTP Announce OK: {uri.Host} -> {peers.Count} peers (S:{seeders} L:{leechers})");
        return new TrackerAnnounceResponse(true, "正常", interval, seeders, leechers, peers);
    }

    private async Task<TrackerAnnounceResponse> AnnounceUdpAsync(Uri uri, TrackerAnnounceRequest req, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(uri.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
            return Fail("DNS 解決失敗");

        int port = uri.Port > 0 ? uri.Port : 80;
        var remoteEp = new IPEndPoint(addresses[0], port);

        using var udp = _networkGuard.CreateBoundUdpClient(0);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        // 1. Connect request (16 bytes)
        int txId1 = RandomNumberGenerator.GetInt32(int.MaxValue);
        var connectReq = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(connectReq.AsSpan(0, 8), UdpProtocolId);
        BinaryPrimitives.WriteInt32BigEndian(connectReq.AsSpan(8, 4), 0); // action = connect
        BinaryPrimitives.WriteInt32BigEndian(connectReq.AsSpan(12, 4), txId1);

        await udp.SendAsync(connectReq, remoteEp, timeoutCts.Token).ConfigureAwait(false);
        var connectRes = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
        if (connectRes.Buffer.Length < 16)
            return Fail("UDP Connect 応答が不正");

        int resAction1 = BinaryPrimitives.ReadInt32BigEndian(connectRes.Buffer.AsSpan(0, 4));
        int resTx1 = BinaryPrimitives.ReadInt32BigEndian(connectRes.Buffer.AsSpan(4, 4));
        if (resAction1 != 0 || resTx1 != txId1)
            return Fail("UDP Connect トランザクション不一致");

        long connectionId = BinaryPrimitives.ReadInt64BigEndian(connectRes.Buffer.AsSpan(8, 8));

        // 2. Announce request (98 bytes)
        int txId2 = RandomNumberGenerator.GetInt32(int.MaxValue);
        var annReq = new byte[98];
        BinaryPrimitives.WriteInt64BigEndian(annReq.AsSpan(0, 8), connectionId);
        BinaryPrimitives.WriteInt32BigEndian(annReq.AsSpan(8, 4), 1); // action = announce
        BinaryPrimitives.WriteInt32BigEndian(annReq.AsSpan(12, 4), txId2);
        req.InfoHash.CopyTo(annReq, 16);
        req.PeerId.CopyTo(annReq, 36);
        BinaryPrimitives.WriteInt64BigEndian(annReq.AsSpan(56, 8), req.Downloaded);
        BinaryPrimitives.WriteInt64BigEndian(annReq.AsSpan(64, 8), req.Left);
        BinaryPrimitives.WriteInt64BigEndian(annReq.AsSpan(72, 8), req.Uploaded);
        int evCode = req.Event switch { "completed" => 1, "started" => 2, "stopped" => 3, _ => 0 };
        BinaryPrimitives.WriteInt32BigEndian(annReq.AsSpan(80, 4), evCode);
        BinaryPrimitives.WriteUInt32BigEndian(annReq.AsSpan(84, 4), 0); // IP default
        BinaryPrimitives.WriteInt32BigEndian(annReq.AsSpan(88, 4), RandomNumberGenerator.GetInt32(int.MaxValue)); // key
        BinaryPrimitives.WriteInt32BigEndian(annReq.AsSpan(92, 4), 80); // num_want
        BinaryPrimitives.WriteUInt16BigEndian(annReq.AsSpan(96, 2), (ushort)req.ListenPort);

        await udp.SendAsync(annReq, remoteEp, timeoutCts.Token).ConfigureAwait(false);
        var annRes = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
        if (annRes.Buffer.Length < 20)
            return Fail("UDP Announce 応答が不正");

        int resAction2 = BinaryPrimitives.ReadInt32BigEndian(annRes.Buffer.AsSpan(0, 4));
        int resTx2 = BinaryPrimitives.ReadInt32BigEndian(annRes.Buffer.AsSpan(4, 4));
        if (resAction2 == 3)
        {
            var errMsg = Encoding.UTF8.GetString(annRes.Buffer.AsSpan(8));
            return Fail($"UDP Tracker Error: {errMsg}");
        }
        if (resAction2 != 1 || resTx2 != txId2)
            return Fail("UDP Announce トランザクション不一致");

        int interval = Math.Clamp(BinaryPrimitives.ReadInt32BigEndian(annRes.Buffer.AsSpan(8, 4)), 30, 3600);
        int leechers = BinaryPrimitives.ReadInt32BigEndian(annRes.Buffer.AsSpan(12, 4));
        int seeders = BinaryPrimitives.ReadInt32BigEndian(annRes.Buffer.AsSpan(16, 4));

        var peers = new List<IPEndPoint>();
        ParseCompactPeers(annRes.Buffer.AsSpan(20), peers);

        _audit.Info(AuditCategory.Tracker, $"UDP Announce OK: {uri.Host} -> {peers.Count} peers (S:{seeders} L:{leechers})");
        return new TrackerAnnounceResponse(true, "正常", interval, seeders, leechers, peers);
    }

    public static void ParseCompactPeers(ReadOnlySpan<byte> data, List<IPEndPoint> peers)
    {
        for (int i = 0; i + 6 <= data.Length; i += 6)
        {
            var ip = new IPAddress(data.Slice(i, 4));
            int port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 4, 2));
            if (port > 0 && !ip.Equals(IPAddress.Any))
                peers.Add(new IPEndPoint(ip, port));
        }
    }

    private static string PercentEncodeBytes(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            if ((b >= '0' && b <= '9') || (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') ||
                b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2"));
            }
        }
        return sb.ToString();
    }

    private static TrackerAnnounceResponse Fail(string msg) =>
        new(false, msg, 300, 0, 0, new List<IPEndPoint>());
}
