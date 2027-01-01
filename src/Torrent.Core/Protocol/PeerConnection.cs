using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Torrent.Core.Audit;
using Torrent.Core.Bencode;
using Torrent.Core.Config;
using Torrent.Core.Crypto;
using Torrent.Core.Discovery;
using Torrent.Core.Engine;
using Torrent.Core.Network;

namespace Torrent.Core.Protocol;

public sealed record PeerSnapshot(
    string EndPoint,
    string ClientName,
    bool IsEncrypted,
    string Flags,
    double DownloadSpeedBps,
    double UploadSpeedBps,
    double ProgressPercent,
    int InFlightRequests);

/// <summary>
/// 単一ピアとの TCP 通信を管理するクラス。
/// MSE/PE 暗号化ハンドシェイク、BEP 3 コアメッセージ、BEP 6 Fast、BEP 9 (ut_metadata)、BEP 10 拡張、
/// BEP 11 (ut_pex)、匿名モード、ArrayPool による低アロケーション受信ループをすべて自前実装している。
/// </summary>
public sealed class PeerConnection : IDisposable
{
    private const byte MsgChoke = 0;
    private const byte MsgUnchoke = 1;
    private const byte MsgInterested = 2;
    private const byte MsgNotInterested = 3;
    private const byte MsgHave = 4;
    private const byte MsgBitfield = 5;
    private const byte MsgRequest = 6;
    private const byte MsgPiece = 7;
    private const byte MsgCancel = 8;
    private const byte MsgHaveAll = 14;
    private const byte MsgHaveNone = 15;
    private const byte MsgRejectRequest = 16;
    private const byte MsgExtended = 20;

    private const byte LocalExtMetadataId = 1;
    private const byte LocalExtPexId = 2;
    private const int MetadataPieceSize = 16384;

    private static readonly byte[] ProtocolName = Encoding.ASCII.GetBytes("BitTorrent protocol");

    private readonly Socket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<BlockRequest> _inFlight = new();
    private readonly object _stateLock = new();

    private Stream _stream;
    private bool _disposed;

    // Peer state
    public IPEndPoint RemoteEndPoint { get; }
    public bool IsEncrypted { get; private set; }
    public bool IsInbound { get; }
    public string ClientName { get; private set; } = "Unknown";
    public byte[] RemotePeerId { get; private set; } = new byte[20];
    public bool SupportsExtensions { get; private set; }
    public bool SupportsFast { get; private set; }
    public bool PeerChokingUs { get; private set; } = true;
    public bool PeerInterestedInUs { get; private set; }
    public bool AmChokingPeer { get; private set; } = true;
    public bool AmInterestedInPeer { get; private set; }
    public bool[] PeerBitfield { get; private set; } = Array.Empty<bool>();
    public int RemoteMetadataExtId { get; private set; }
    public int RemotePexExtId { get; private set; }
    public int RemoteMetadataSize { get; private set; }
    public int HashFailStrikes { get; set; }

    // Speed measurement
    private long _downloadedBytesWindow;
    private long _uploadedBytesWindow;
    private long _lastSpeedTickMs = Environment.TickCount64;
    public double DownloadSpeedBps { get; private set; }
    public double UploadSpeedBps { get; private set; }

    // Callbacks
    public Func<PeerConnection, int, int, byte[], Task>? OnBlockReceived;
    public Func<PeerConnection, int, int, int, Task>? OnBlockRequested;
    public Action<PeerConnection, int>? OnHaveReceived;
    public Action<PeerConnection, bool[]>? OnBitfieldReceived;
    public Action<PeerConnection, List<IPEndPoint>>? OnPexPeersReceived;
    public Action<PeerConnection, int, int, byte[]>? OnMetadataPieceReceived;
    public Func<int, byte[]?>? OnMetadataPieceRequested;
    public Action<PeerConnection>? OnDisconnected;

    public PeerConnection(Socket socket, Stream stream, IPEndPoint remoteEndPoint, bool isEncrypted, bool isInbound)
    {
        _socket = socket;
        _stream = stream;
        RemoteEndPoint = remoteEndPoint;
        IsEncrypted = isEncrypted;
        IsInbound = isInbound;
    }

    public static async Task<PeerConnection> ConnectOutboundAsync(
        IPEndPoint ep,
        byte[] infoHash,
        byte[] localPeerId,
        NetworkGuard guard,
        AppSettings settings,
        AuditLog audit,
        CancellationToken ct)
    {
        var socket = guard.CreateBoundTcpSocket();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(ep, connectCts.Token).ConfigureAwait(false);

            Stream baseStream = new NetworkStream(socket, ownsSocket: false);
            bool isEncrypted = false;

            if (settings.EncryptionMode != EncryptionMode.Plaintext)
            {
                try
                {
                    var mse = await MseStream.PerformOutboundHandshakeAsync(
                        baseStream, infoHash, settings.EncryptionMode, connectCts.Token).ConfigureAwait(false);
                    baseStream = mse.TransportStream;
                    isEncrypted = mse.IsEncrypted;
                }
                catch (Exception ex) when (settings.EncryptionMode == EncryptionMode.Preferred)
                {
                    // Fallback to plaintext on Preferred mode by reconnecting cleanly
                    audit.Info(AuditCategory.Encryption, $"MSE 失敗 ({ep})、Preferred モードのため平文フォールバック: {ex.Message}");
                    socket.Dispose();
                    socket = guard.CreateBoundTcpSocket();
                    await socket.ConnectAsync(ep, connectCts.Token).ConfigureAwait(false);
                    baseStream = new NetworkStream(socket, ownsSocket: false);
                    isEncrypted = false;
                }
                catch (Exception ex)
                {
                    audit.Blocked(AuditCategory.Encryption, $"MSE 強制モードにより接続拒否 ({ep}): {ex.Message}");
                    throw;
                }
            }

            var conn = new PeerConnection(socket, baseStream, ep, isEncrypted, isInbound: false);
            await conn.SendBitTorrentHandshakeAsync(infoHash, localPeerId, connectCts.Token).ConfigureAwait(false);
            var receivedHash = await conn.ReceiveBitTorrentHandshakeAsync(connectCts.Token).ConfigureAwait(false);
            if (!receivedHash.AsSpan().SequenceEqual(infoHash))
                throw new IOException("Peer info_hash mismatch.");

            return conn;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task CompleteInboundHandshakeAsync(byte[] expectedInfoHash, byte[] localPeerId, CancellationToken ct)
    {
        var receivedHash = await ReceiveBitTorrentHandshakeAsync(ct).ConfigureAwait(false);
        if (!receivedHash.AsSpan().SequenceEqual(expectedInfoHash))
            throw new IOException("Inbound peer info_hash mismatch.");
        await SendBitTorrentHandshakeAsync(expectedInfoHash, localPeerId, ct).ConfigureAwait(false);
    }

    public async Task<byte[]> ReceiveBitTorrentHandshakeAsync(CancellationToken ct)
    {
        var buf = new byte[68];
        await ReadExactAsync(buf, ct).ConfigureAwait(false);
        if (buf[0] != 19 || !buf.AsSpan(1, 19).SequenceEqual(ProtocolName))
            throw new IOException("Invalid BitTorrent handshake header.");

        // Reserved bytes: [5] & 0x10 = BEP 10 Extended, [7] & 0x04 = BEP 6 Fast
        SupportsExtensions = (buf[25] & 0x10) != 0;
        SupportsFast = (buf[27] & 0x04) != 0;

        var infoHash = buf.AsSpan(28, 20).ToArray();
        RemotePeerId = buf.AsSpan(48, 20).ToArray();
        ClientName = DecodeClientName(RemotePeerId);
        return infoHash;
    }

    public async Task SendBitTorrentHandshakeAsync(byte[] infoHash, byte[] localPeerId, CancellationToken ct)
    {
        var buf = new byte[68];
        buf[0] = 19;
        ProtocolName.CopyTo(buf, 1);
        buf[25] = 0x10; // BEP 10 Extension Protocol
        buf[27] = 0x04; // BEP 6 Fast Extension
        infoHash.CopyTo(buf, 28);
        localPeerId.CopyTo(buf, 48);

        await WriteRawAsync(buf, ct).ConfigureAwait(false);
    }

    public void InitializeBitfieldSize(int pieceCount)
    {
        lock (_stateLock)
        {
            if (PeerBitfield.Length != pieceCount)
                PeerBitfield = new bool[pieceCount];
        }
    }

    public async Task SendExtendedHandshakeAsync(bool anonymousMode, bool enablePex, int metadataSize, CancellationToken ct)
    {
        if (!SupportsExtensions) return;

        var dict = new BDict();
        var m = new BDict();
        m.Set("ut_metadata", LocalExtMetadataId);
        if (enablePex)
            m.Set("ut_pex", LocalExtPexId);
        dict["m"] = m;
        if (!anonymousMode)
            dict.Set("v", "Torrent 1.0");
        if (metadataSize > 0)
            dict.Set("metadata_size", metadataSize);
        dict.Set("reqq", 64);

        var payload = BencodeCodec.Encode(dict);
        var msg = new byte[2 + payload.Length];
        msg[0] = MsgExtended;
        msg[1] = 0; // Handshake
        payload.CopyTo(msg, 2);
        await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
    }

    public async Task SendBitfieldAsync(byte[] bitfield, CancellationToken ct)
    {
        var msg = new byte[1 + bitfield.Length];
        msg[0] = MsgBitfield;
        bitfield.CopyTo(msg, 1);
        await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
    }

    public Task SendHaveAsync(int pieceIndex, CancellationToken ct)
    {
        var msg = new byte[5];
        msg[0] = MsgHave;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(1, 4), pieceIndex);
        return SendFramedMessageAsync(msg, ct);
    }

    public async Task SendInterestedAsync(bool interested, CancellationToken ct)
    {
        if (AmInterestedInPeer == interested) return;
        AmInterestedInPeer = interested;
        await SendFramedMessageAsync(new[] { interested ? MsgInterested : MsgNotInterested }, ct).ConfigureAwait(false);
    }

    public async Task SendChokeAsync(bool choke, CancellationToken ct)
    {
        if (AmChokingPeer == choke) return;
        AmChokingPeer = choke;
        await SendFramedMessageAsync(new[] { choke ? MsgChoke : MsgUnchoke }, ct).ConfigureAwait(false);
    }

    public async Task SendRequestAsync(BlockRequest req, CancellationToken ct)
    {
        lock (_stateLock)
            _inFlight.Add(req);

        var msg = new byte[13];
        msg[0] = MsgRequest;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(1, 4), req.PieceIndex);
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(5, 4), req.Offset);
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(9, 4), req.Length);
        await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
    }

    public async Task SendCancelAsync(BlockRequest req, CancellationToken ct)
    {
        bool removed;
        lock (_stateLock)
            removed = _inFlight.Remove(req);
        if (!removed) return;

        var msg = new byte[13];
        msg[0] = MsgCancel;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(1, 4), req.PieceIndex);
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(5, 4), req.Offset);
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(9, 4), req.Length);
        await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
    }

    public async Task SendPieceAsync(int pieceIndex, int offset, byte[] blockData, CancellationToken ct)
    {
        var msg = new byte[9 + blockData.Length];
        msg[0] = MsgPiece;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(1, 4), pieceIndex);
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(5, 4), offset);
        blockData.CopyTo(msg, 9);
        await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
        Interlocked.Add(ref _uploadedBytesWindow, blockData.Length);
    }

    public async Task RequestMetadataPieceAsync(int pieceIndex, CancellationToken ct)
    {
        if (RemoteMetadataExtId <= 0) return;
        var dict = new BDict();
        dict.Set("msg_type", 0); // request
        dict.Set("piece", pieceIndex);
        var encoded = BencodeCodec.Encode(dict);

        var msg = new byte[2 + encoded.Length];
        msg[0] = MsgExtended;
        msg[1] = (byte)RemoteMetadataExtId;
        encoded.CopyTo(msg, 2);
        await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
    }

    public HashSet<BlockRequest> SnapshotInFlight()
    {
        lock (_stateLock)
            return new HashSet<BlockRequest>(_inFlight);
    }

    public int InFlightCount
    {
        get { lock (_stateLock) return _inFlight.Count; }
    }

    public void UpdateSpeedWindow()
    {
        long now = Environment.TickCount64;
        long elapsedMs = now - _lastSpeedTickMs;
        if (elapsedMs < 500) return;

        long dl = Interlocked.Exchange(ref _downloadedBytesWindow, 0);
        long ul = Interlocked.Exchange(ref _uploadedBytesWindow, 0);
        _lastSpeedTickMs = now;

        double sec = elapsedMs / 1000.0;
        DownloadSpeedBps = dl / sec;
        UploadSpeedBps = ul / sec;
    }

    public PeerSnapshot GetSnapshot()
    {
        double pct = 0;
        int inflight;
        lock (_stateLock)
        {
            inflight = _inFlight.Count;
            if (PeerBitfield.Length > 0)
            {
                int count = 0;
                for (int i = 0; i < PeerBitfield.Length; i++)
                    if (PeerBitfield[i]) count++;
                pct = (count * 100.0) / PeerBitfield.Length;
            }
        }

        var flags = new List<string>(4);
        if (IsEncrypted) flags.Add("E");
        if (!PeerChokingUs && AmInterestedInPeer) flags.Add("D");
        if (!AmChokingPeer && PeerInterestedInUs) flags.Add("U");
        if (IsInbound) flags.Add("I");

        return new PeerSnapshot(
            RemoteEndPoint.ToString(),
            ClientName,
            IsEncrypted,
            string.Join(" ", flags),
            DownloadSpeedBps,
            UploadSpeedBps,
            pct,
            inflight);
    }

    public void StartReceiveLoop()
    {
        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                await ReadExactAsync(lenBuf, ct).ConfigureAwait(false);
                int msgLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                if (msgLen == 0) continue; // Keep-alive
                if (msgLen < 0 || msgLen > 2 * 1024 * 1024)
                    throw new IOException($"Invalid message length: {msgLen}");

                var payload = ArrayPool<byte>.Shared.Rent(msgLen);
                try
                {
                    await ReadExactAsync(payload.AsMemory(0, msgLen), ct).ConfigureAwait(false);
                    await HandleMessageAsync(payload, msgLen, ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(payload);
                }
            }
        }
        catch
        {
            // Connection closed or errored
        }
        finally
        {
            Dispose();
            OnDisconnected?.Invoke(this);
        }
    }

    private async Task HandleMessageAsync(byte[] payload, int length, CancellationToken ct)
    {
        byte id = payload[0];
        switch (id)
        {
            case MsgChoke:
                PeerChokingUs = true;
                lock (_stateLock) _inFlight.Clear();
                break;

            case MsgUnchoke:
                PeerChokingUs = false;
                break;

            case MsgInterested:
                PeerInterestedInUs = true;
                break;

            case MsgNotInterested:
                PeerInterestedInUs = false;
                break;

            case MsgHave when length >= 5:
            {
                int idx = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4));
                lock (_stateLock)
                {
                    if (idx >= 0 && idx < PeerBitfield.Length)
                        PeerBitfield[idx] = true;
                }
                OnHaveReceived?.Invoke(this, idx);
                break;
            }

            case MsgBitfield:
            {
                bool[] bf;
                lock (_stateLock)
                {
                    int pieceCount = PeerBitfield.Length > 0 ? PeerBitfield.Length : (length - 1) * 8;
                    bf = new bool[pieceCount];
                    for (int i = 0; i < pieceCount; i++)
                    {
                        int byteIdx = 1 + (i >> 3);
                        if (byteIdx < length && (payload[byteIdx] & (0x80 >> (i & 7))) != 0)
                            bf[i] = true;
                    }
                    PeerBitfield = bf;
                }
                OnBitfieldReceived?.Invoke(this, bf);
                break;
            }

            case MsgHaveAll:
            {
                bool[] bf;
                lock (_stateLock)
                {
                    bf = new bool[PeerBitfield.Length];
                    Array.Fill(bf, true);
                    PeerBitfield = bf;
                }
                OnBitfieldReceived?.Invoke(this, bf);
                break;
            }

            case MsgHaveNone:
            {
                bool[] bf;
                lock (_stateLock)
                {
                    bf = new bool[PeerBitfield.Length];
                    PeerBitfield = bf;
                }
                OnBitfieldReceived?.Invoke(this, bf);
                break;
            }

            case MsgRequest when length >= 13:
            {
                int p = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4));
                int off = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5, 4));
                int len = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4));
                if (!AmChokingPeer && len > 0 && len <= 65536 && OnBlockRequested is not null)
                    await OnBlockRequested(this, p, off, len).ConfigureAwait(false);
                break;
            }

            case MsgPiece when length >= 9:
            {
                int p = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4));
                int off = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5, 4));
                int blockLen = length - 9;
                var block = payload.AsSpan(9, blockLen).ToArray();
                lock (_stateLock)
                    _inFlight.Remove(new BlockRequest(p, off, blockLen));
                Interlocked.Add(ref _downloadedBytesWindow, blockLen);

                if (OnBlockReceived is not null)
                    await OnBlockReceived(this, p, off, block).ConfigureAwait(false);
                break;
            }

            case MsgRejectRequest when length >= 13:
            {
                int p = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4));
                int off = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5, 4));
                int len = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4));
                lock (_stateLock)
                    _inFlight.Remove(new BlockRequest(p, off, len));
                break;
            }

            case MsgExtended when length >= 2:
                await HandleExtendedMessageAsync(payload[1], payload.AsSpan(2, length - 2).ToArray(), ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleExtendedMessageAsync(byte extId, byte[] body, CancellationToken ct)
    {
        if (extId == 0)
        {
            if (BencodeCodec.Decode(body) is not BDict dict) return;
            if (dict.TryGetString("v", out var clientVer) && !string.IsNullOrWhiteSpace(clientVer))
                ClientName = clientVer;
            if (dict.TryGetInt("metadata_size", out long metaSize) && metaSize > 0)
                RemoteMetadataSize = (int)metaSize;
            if (dict.TryGetDict("m", out var m))
            {
                if (m.TryGetInt("ut_metadata", out long mid)) RemoteMetadataExtId = (int)mid;
                if (m.TryGetInt("ut_pex", out long pid)) RemotePexExtId = (int)pid;
            }
            return;
        }

        if (extId == LocalExtPexId)
        {
            if (BencodeCodec.Decode(body) is BDict pex && pex.TryGetBytes("added", out var added))
            {
                var peers = new List<IPEndPoint>();
                TrackerClient.ParseCompactPeers(added, peers);
                if (peers.Count > 0)
                    OnPexPeersReceived?.Invoke(this, peers);
            }
            return;
        }

        if (extId == LocalExtMetadataId)
        {
            if (BencodeCodec.Decode(body, out int consumed) is not BDict metaDict) return;
            if (!metaDict.TryGetInt("msg_type", out long msgType) || !metaDict.TryGetInt("piece", out long pieceIdx))
                return;

            if (msgType == 1) // data
            {
                int totalSize = metaDict.TryGetInt("total_size", out long ts) ? (int)ts : RemoteMetadataSize;
                var pieceData = body.AsSpan(consumed).ToArray();
                OnMetadataPieceReceived?.Invoke(this, (int)pieceIdx, totalSize, pieceData);
            }
            else if (msgType == 0 && OnMetadataPieceRequested is not null && RemoteMetadataExtId > 0)
            {
                var rawPiece = OnMetadataPieceRequested((int)pieceIdx);
                var replyDict = new BDict();
                replyDict.Set("piece", pieceIdx);
                if (rawPiece is not null)
                {
                    replyDict.Set("msg_type", 1);
                    replyDict.Set("total_size", rawPiece.Length); // caller handles full size if needed
                    var hdr = BencodeCodec.Encode(replyDict);
                    var msg = new byte[2 + hdr.Length + rawPiece.Length];
                    msg[0] = MsgExtended;
                    msg[1] = (byte)RemoteMetadataExtId;
                    hdr.CopyTo(msg, 2);
                    rawPiece.CopyTo(msg, 2 + hdr.Length);
                    await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
                }
                else
                {
                    replyDict.Set("msg_type", 2); // reject
                    var hdr = BencodeCodec.Encode(replyDict);
                    var msg = new byte[2 + hdr.Length];
                    msg[0] = MsgExtended;
                    msg[1] = (byte)RemoteMetadataExtId;
                    hdr.CopyTo(msg, 2);
                    await SendFramedMessageAsync(msg, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task SendFramedMessageAsync(byte[] payload, CancellationToken ct)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), payload.Length);
        payload.CopyTo(frame, 4);
        await WriteRawAsync(frame, ct).ConfigureAwait(false);
    }

    private async Task WriteRawAsync(byte[] data, CancellationToken ct)
    {
        if (_disposed) return;
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await _stream.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException();
            read += n;
        }
    }

    private static string DecodeClientName(byte[] peerId)
    {
        if (peerId.Length >= 8 && peerId[0] == (byte)'-' && peerId[7] == (byte)'-')
        {
            var code = Encoding.ASCII.GetString(peerId, 1, 2);
            var ver = Encoding.ASCII.GetString(peerId, 3, 4);
            var name = code switch
            {
                "qB" => "qBittorrent",
                "TR" => "Torrent/Transmission",
                "UT" => "uTorrent",
                "UW" => "uTorrent Web",
                "DE" => "Deluge",
                "LT" => "libtorrent",
                "AZ" => "BiglyBT/Azureus",
                _ => code
            };
            return $"{name} {ver}";
        }
        return "Anonymous / Other";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _socket.Dispose(); } catch { }
        _cts.Dispose();
        _sendLock.Dispose();
    }
}
