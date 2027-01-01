namespace Torrent.Core.Crypto;

/// <summary>
/// BitTorrent の Message Stream Encryption (MSE/PE) で使用する純粋 C# 実装の RC4 ストリーム暗号。
/// 仕様に従い鍵スケジュール生成後に先頭 1024 バイトを破棄（Discard）して暗号化通信を行う。
/// </summary>
public sealed class Rc4
{
    private readonly byte[] _s = new byte[256];
    private int _i;
    private int _j;

    public Rc4(ReadOnlySpan<byte> key)
    {
        if (key.Length == 0)
            throw new ArgumentException("RC4 key cannot be empty.", nameof(key));

        for (int i = 0; i < 256; i++)
            _s[i] = (byte)i;

        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + _s[i] + key[i % key.Length]) & 0xFF;
            (_s[i], _s[j]) = (_s[j], _s[i]);
        }
    }

    public void Discard(int count)
    {
        for (int n = 0; n < count; n++)
        {
            _i = (_i + 1) & 0xFF;
            _j = (_j + _s[_i]) & 0xFF;
            (_s[_i], _s[_j]) = (_s[_j], _s[_i]);
        }
    }

    public void Transform(ReadOnlySpan<byte> input, Span<byte> output)
    {
        for (int n = 0; n < input.Length; n++)
        {
            _i = (_i + 1) & 0xFF;
            _j = (_j + _s[_i]) & 0xFF;
            (_s[_i], _s[_j]) = (_s[_j], _s[_i]);
            byte k = _s[(_s[_i] + _s[_j]) & 0xFF];
            output[n] = (byte)(input[n] ^ k);
        }
    }

    public void TransformInPlace(Span<byte> buffer) => Transform(buffer, buffer);
}
