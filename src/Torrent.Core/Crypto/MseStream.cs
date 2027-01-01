using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Torrent.Core.Config;

namespace Torrent.Core.Crypto;

public sealed record MseHandshakeResult(
    Stream TransportStream,
    bool IsEncrypted,
    byte[]? MatchedInfoHash);

/// <summary>
/// BitTorrent Message Stream Encryption (MSE / PE) の完全自前実装。
/// 768-bit Diffie-Hellman 鍵交換（BigInteger.ModPow）＋ SHA-1 鍵導出（req1/req2/req3, keyA/keyB）＋
/// RC4 ストリーム暗号化を双方向（アウトバウンド／インバウンド）で透過的にラップする。
/// EncryptionMode.Forced の場合は平文ピアをハンドシェイク段階で即時拒否する。
/// </summary>
public sealed class MseStream : Stream
{
    private const int DhKeyLength = 96; // 768 bits
    private const uint CryptoPlaintext = 0x01;
    private const uint CryptoRc4 = 0x02;

    private static readonly BigInteger DhPrime = new(
        Convert.FromHexString(
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74" +
            "020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F1437" +
            "4FE1356D6D51C245E485B576625E7EC6F44C42E9A63A36210000000000090563"),
        isUnsigned: true, isBigEndian: true);

    private static readonly BigInteger DhGenerator = new(2);
    private static readonly byte[] BitTorrentProtocolPrefix = Encoding.ASCII.GetBytes("\u0013BitTorrent protocol");

    private readonly Stream _inner;
    private readonly Rc4? _encryptor;
    private readonly Rc4? _decryptor;
    private byte[]? _initialReadBuffer;
    private int _initialReadOffset;

    public bool IsEncrypted => _encryptor is not null;

    public MseStream(Stream inner, Rc4? encryptor, Rc4? decryptor, byte[]? initialPlainBuffer = null)
    {
        _inner = inner;
        _encryptor = encryptor;
        _decryptor = decryptor;
        if (initialPlainBuffer is { Length: > 0 })
            _initialReadBuffer = initialPlainBuffer;
    }

    public static async Task<MseHandshakeResult> PerformOutboundHandshakeAsync(
        Stream inner,
        byte[] infoHash,
        EncryptionMode mode,
        CancellationToken ct)
    {
        if (mode == EncryptionMode.Plaintext)
            return new MseHandshakeResult(inner, false, infoHash);

        // 1. Generate 160-bit private key Xa and 768-bit public key Ya = 2^Xa mod P
        var xaBytes = RandomNumberGenerator.GetBytes(20);
        var xa = new BigInteger(xaBytes, isUnsigned: true, isBigEndian: true);
        var ya = BigInteger.ModPow(DhGenerator, xa, DhPrime);
        var yaBytes = ToFixedBigEndian(ya, DhKeyLength);

        int padALen = RandomNumberGenerator.GetInt32(0, 128);
        var msg1 = new byte[DhKeyLength + padALen];
        yaBytes.CopyTo(msg1, 0);
        if (padALen > 0)
            RandomNumberGenerator.Fill(msg1.AsSpan(DhKeyLength, padALen));

        await inner.WriteAsync(msg1, ct).ConfigureAwait(false);
        await inner.FlushAsync(ct).ConfigureAwait(false);

        // 2. Read Yb (96 bytes)
        var ybBytes = new byte[DhKeyLength];
        await ReadExactAsync(inner, ybBytes, ct).ConfigureAwait(false);

        var yb = new BigInteger(ybBytes, isUnsigned: true, isBigEndian: true);
        var secret = BigInteger.ModPow(yb, xa, DhPrime);
        var sBytes = ToFixedBigEndian(secret, DhKeyLength);

        // 3. Derive keys
        var req1Hash = Sha1Concat("req1"u8, sBytes);
        var req2Hash = Sha1Concat("req2"u8, infoHash);
        var req3Hash = Sha1Concat("req3"u8, sBytes);
        var xorHash = new byte[20];
        for (int i = 0; i < 20; i++)
            xorHash[i] = (byte)(req2Hash[i] ^ req3Hash[i]);

        var keyA = Sha1Concat("keyA"u8, sBytes, infoHash);
        var keyB = Sha1Concat("keyB"u8, sBytes, infoHash);

        var encOut = new Rc4(keyA);
        encOut.Discard(1024);
        var decIn = new Rc4(keyB);
        decIn.Discard(1024);

        // 4. Send req1Hash + xorHash + ENCRYPT(VC[8] + crypto_provide[4] + len(PadC)[2] + PadC + len(IA)[2])
        int padCLen = RandomNumberGenerator.GetInt32(0, 64);
        var plainPayload = new byte[8 + 4 + 2 + padCLen + 2];
        uint cryptoProvide = mode == EncryptionMode.Forced ? CryptoRc4 : (CryptoRc4 | CryptoPlaintext);
        BinaryPrimitives.WriteUInt32BigEndian(plainPayload.AsSpan(8, 4), cryptoProvide);
        BinaryPrimitives.WriteUInt16BigEndian(plainPayload.AsSpan(12, 2), (ushort)padCLen);
        if (padCLen > 0)
            RandomNumberGenerator.Fill(plainPayload.AsSpan(14, padCLen));
        // len(IA) = 0

        encOut.TransformInPlace(plainPayload);

        var msg3 = new byte[20 + 20 + plainPayload.Length];
        req1Hash.CopyTo(msg3, 0);
        xorHash.CopyTo(msg3, 20);
        plainPayload.CopyTo(msg3, 40);
        await inner.WriteAsync(msg3, ct).ConfigureAwait(false);
        await inner.FlushAsync(ct).ConfigureAwait(false);

        // 5. Synchronize on ENCRYPT_B(VC = 8 zero bytes)
        var expectedVc = new byte[8];
        var vcProbe = new Rc4(keyB);
        vcProbe.Discard(1024);
        vcProbe.TransformInPlace(expectedVc);

        var syncBuf = new List<byte>(640);
        var oneByte = new byte[1];
        bool synced = false;
        while (syncBuf.Count < 620)
        {
            int n = await inner.ReadAsync(oneByte, ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("Peer closed connection during MSE sync.");
            syncBuf.Add(oneByte[0]);

            if (syncBuf.Count >= 8)
            {
                bool match = true;
                int baseIdx = syncBuf.Count - 8;
                for (int i = 0; i < 8; i++)
                {
                    if (syncBuf[baseIdx + i] != expectedVc[i])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    synced = true;
                    break;
                }
            }
        }

        if (!synced)
            throw new IOException("MSE handshake synchronization failed.");

        // Advance decIn past the 8 VC bytes
        var dummyVc = new byte[8];
        decIn.TransformInPlace(dummyVc);

        // Read crypto_select[4] + len(PadD)[2]
        var selectHeader = new byte[6];
        await ReadExactAsync(inner, selectHeader, ct).ConfigureAwait(false);
        decIn.TransformInPlace(selectHeader);

        uint cryptoSelect = BinaryPrimitives.ReadUInt32BigEndian(selectHeader.AsSpan(0, 4));
        ushort padDLen = BinaryPrimitives.ReadUInt16BigEndian(selectHeader.AsSpan(4, 2));
        if (padDLen > 512)
            throw new IOException("Invalid MSE PadD length.");

        if (padDLen > 0)
        {
            var padD = new byte[padDLen];
            await ReadExactAsync(inner, padD, ct).ConfigureAwait(false);
            decIn.TransformInPlace(padD);
        }

        if ((cryptoSelect & CryptoRc4) != 0)
        {
            return new MseHandshakeResult(new MseStream(inner, encOut, decIn), true, infoHash);
        }

        if ((cryptoSelect & CryptoPlaintext) != 0 && mode != EncryptionMode.Forced)
        {
            return new MseHandshakeResult(inner, false, infoHash);
        }

        throw new IOException("Peer refused required RC4 encryption.");
    }

    public static async Task<MseHandshakeResult> PerformInboundHandshakeAsync(
        Stream inner,
        Func<byte[], byte[]?> findInfoHashByReq2Xor,
        EncryptionMode mode,
        CancellationToken ct)
    {
        // Peek first 20 bytes to detect plaintext BitTorrent handshake vs MSE DH public key Ya
        var first20 = new byte[20];
        await ReadExactAsync(inner, first20, ct).ConfigureAwait(false);

        if (first20.AsSpan().SequenceEqual(BitTorrentProtocolPrefix))
        {
            if (mode == EncryptionMode.Forced)
                throw new IOException("Plaintext peer rejected by Forced MSE encryption policy.");

            return new MseHandshakeResult(new MseStream(inner, null, null, first20), false, null);
        }

        // MSE Inbound: read remaining 76 bytes of Ya
        var yaBytes = new byte[DhKeyLength];
        first20.CopyTo(yaBytes, 0);
        await ReadExactAsync(inner, yaBytes.AsMemory(20, DhKeyLength - 20), ct).ConfigureAwait(false);

        var xbBytes = RandomNumberGenerator.GetBytes(20);
        var xb = new BigInteger(xbBytes, isUnsigned: true, isBigEndian: true);
        var yb = BigInteger.ModPow(DhGenerator, xb, DhPrime);
        var ybBytes = ToFixedBigEndian(yb, DhKeyLength);

        int padBLen = RandomNumberGenerator.GetInt32(0, 128);
        var msg2 = new byte[DhKeyLength + padBLen];
        ybBytes.CopyTo(msg2, 0);
        if (padBLen > 0)
            RandomNumberGenerator.Fill(msg2.AsSpan(DhKeyLength, padBLen));

        await inner.WriteAsync(msg2, ct).ConfigureAwait(false);
        await inner.FlushAsync(ct).ConfigureAwait(false);

        var ya = new BigInteger(yaBytes, isUnsigned: true, isBigEndian: true);
        var secret = BigInteger.ModPow(ya, xb, DhPrime);
        var sBytes = ToFixedBigEndian(secret, DhKeyLength);

        var expectedReq1 = Sha1Concat("req1"u8, sBytes);
        var req3Hash = Sha1Concat("req3"u8, sBytes);

        // Scan for req1Hash (up to 512 bytes PadA + 20 bytes req1Hash)
        var scanBuf = new List<byte>(600);
        var one = new byte[1];
        bool foundReq1 = false;
        while (scanBuf.Count < 600)
        {
            int n = await inner.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("Peer closed connection before MSE req1.");
            scanBuf.Add(one[0]);

            if (scanBuf.Count >= 20)
            {
                bool match = true;
                int baseIdx = scanBuf.Count - 20;
                for (int i = 0; i < 20; i++)
                {
                    if (scanBuf[baseIdx + i] != expectedReq1[i])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    foundReq1 = true;
                    break;
                }
            }
        }

        if (!foundReq1)
            throw new IOException("Inbound MSE req1 synchronization failed.");

        var xorHash = new byte[20];
        await ReadExactAsync(inner, xorHash, ct).ConfigureAwait(false);

        // Recover req2Hash = xorHash ^ req3Hash
        var req2Hash = new byte[20];
        for (int i = 0; i < 20; i++)
            req2Hash[i] = (byte)(xorHash[i] ^ req3Hash[i]);

        var matchedInfoHash = findInfoHashByReq2Xor(req2Hash);
        if (matchedInfoHash is null)
            throw new IOException("Inbound MSE SKEY (info_hash) did not match any active torrent.");

        var keyA = Sha1Concat("keyA"u8, sBytes, matchedInfoHash);
        var keyB = Sha1Concat("keyB"u8, sBytes, matchedInfoHash);

        var decIn = new Rc4(keyA);
        decIn.Discard(1024);
        var encOut = new Rc4(keyB);
        encOut.Discard(1024);

        // Read VC[8] + crypto_provide[4] + len(PadC)[2]
        var hdr = new byte[14];
        await ReadExactAsync(inner, hdr, ct).ConfigureAwait(false);
        decIn.TransformInPlace(hdr);

        for (int i = 0; i < 8; i++)
        {
            if (hdr[i] != 0)
                throw new IOException("Inbound MSE VC verification failed.");
        }

        uint cryptoProvide = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(8, 4));
        ushort padCLen = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(12, 2));
        if (padCLen > 512)
            throw new IOException("Invalid inbound MSE PadC length.");

        if (padCLen > 0)
        {
            var padC = new byte[padCLen];
            await ReadExactAsync(inner, padC, ct).ConfigureAwait(false);
            decIn.TransformInPlace(padC);
        }

        var iaLenBuf = new byte[2];
        await ReadExactAsync(inner, iaLenBuf, ct).ConfigureAwait(false);
        decIn.TransformInPlace(iaLenBuf);
        ushort iaLen = BinaryPrimitives.ReadUInt16BigEndian(iaLenBuf);

        byte[]? initialPayload = null;
        if (iaLen > 0)
        {
            initialPayload = new byte[iaLen];
            await ReadExactAsync(inner, initialPayload, ct).ConfigureAwait(false);
            decIn.TransformInPlace(initialPayload);
        }

        bool useRc4 = (cryptoProvide & CryptoRc4) != 0;
        if (!useRc4 && mode == EncryptionMode.Forced)
            throw new IOException("Inbound MSE peer did not offer RC4 encryption.");

        uint selected = useRc4 ? CryptoRc4 : CryptoPlaintext;
        int padDLen = RandomNumberGenerator.GetInt32(0, 64);
        var reply = new byte[8 + 4 + 2 + padDLen];
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(8, 4), selected);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(12, 2), (ushort)padDLen);
        if (padDLen > 0)
            RandomNumberGenerator.Fill(reply.AsSpan(14, padDLen));

        encOut.TransformInPlace(reply);
        await inner.WriteAsync(reply, ct).ConfigureAwait(false);
        await inner.FlushAsync(ct).ConfigureAwait(false);

        if (useRc4)
            return new MseHandshakeResult(new MseStream(inner, encOut, decIn, initialPayload), true, matchedInfoHash);

        return new MseHandshakeResult(new MseStream(inner, null, null, initialPayload), false, matchedInfoHash);
    }

    public static byte[] ComputeReq2Hash(byte[] infoHash) => Sha1Concat("req2"u8, infoHash);

    private static byte[] Sha1Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c = default)
    {
        var buf = new byte[a.Length + b.Length + c.Length];
        a.CopyTo(buf);
        b.CopyTo(buf.AsSpan(a.Length));
        if (!c.IsEmpty)
            c.CopyTo(buf.AsSpan(a.Length + b.Length));
        return SHA1.HashData(buf);
    }

    private static byte[] ToFixedBigEndian(BigInteger value, int length)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length == length) return bytes;
        var padded = new byte[length];
        if (bytes.Length < length)
            Buffer.BlockCopy(bytes, 0, padded, length - bytes.Length, bytes.Length);
        else
            Buffer.BlockCopy(bytes, bytes.Length - length, padded, 0, length);
        return padded;
    }

    private static async Task ReadExactAsync(Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("Connection closed unexpectedly during MSE handshake.");
            read += n;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_initialReadBuffer is not null)
        {
            int remaining = _initialReadBuffer.Length - _initialReadOffset;
            int toCopy = Math.Min(remaining, buffer.Length);
            _initialReadBuffer.AsSpan(_initialReadOffset, toCopy).CopyTo(buffer.Span);
            _initialReadOffset += toCopy;
            if (_initialReadOffset >= _initialReadBuffer.Length)
                _initialReadBuffer = null;
            return toCopy;
        }

        int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (n > 0 && _decryptor is not null)
            _decryptor.TransformInPlace(buffer.Span[..n]);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_encryptor is null)
        {
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }

        var temp = new byte[buffer.Length];
        _encryptor.Transform(buffer.Span, temp);
        await _inner.WriteAsync(temp, cancellationToken).ConfigureAwait(false);
    }

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}
