using System.Buffers;
using System.Globalization;
using System.Text;

namespace Torrent.Core.Bencode;

/// <summary>
/// BitTorrent 仕様（BEP 3）の Bencode 値の基底クラス。
/// デコード元のバイト配列上の開始位置（RawOffset）と長さ（RawLength）を保持し、
/// .torrent の info 辞書から再エンコード誤差なしで厳密な SHA-1 InfoHash を算出できるようにする。
/// </summary>
public abstract class BValue
{
    public int RawOffset { get; internal set; } = -1;
    public int RawLength { get; internal set; }
}

public sealed class BInt : BValue
{
    public long Value { get; }
    public BInt(long value) => Value = value;
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

public sealed class BBytes : BValue
{
    public byte[] Value { get; }
    public BBytes(byte[] value) => Value = value;
    public BBytes(string utf8) => Value = Encoding.UTF8.GetBytes(utf8);
    public string AsUtf8() => Encoding.UTF8.GetString(Value);
    public override string ToString() => AsUtf8();
}

public sealed class BList : BValue
{
    public List<BValue> Items { get; }
    public BList() => Items = new List<BValue>();
    public BList(IEnumerable<BValue> items) => Items = new List<BValue>(items);
    public void Add(BValue value) => Items.Add(value);
    public int Count => Items.Count;
    public BValue this[int index] => Items[index];
}

public sealed class ByteArrayComparer : IComparer<byte[]>
{
    public static readonly ByteArrayComparer Instance = new();

    public int Compare(byte[]? x, byte[]? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        return x.AsSpan().SequenceCompareTo(y.AsSpan());
    }
}

public sealed class BDict : BValue
{
    public SortedDictionary<byte[], BValue> Entries { get; } = new(ByteArrayComparer.Instance);

    public BValue? this[string key]
    {
        get => Entries.TryGetValue(Encoding.UTF8.GetBytes(key), out var val) ? val : null;
        set
        {
            var keyBytes = Encoding.UTF8.GetBytes(key);
            if (value is null)
                Entries.Remove(keyBytes);
            else
                Entries[keyBytes] = value;
        }
    }

    public bool ContainsKey(string key) => Entries.ContainsKey(Encoding.UTF8.GetBytes(key));

    public bool TryGetValue(string key, out BValue value) =>
        Entries.TryGetValue(Encoding.UTF8.GetBytes(key), out value!);

    public bool TryGetInt(string key, out long result)
    {
        if (TryGetValue(key, out var val) && val is BInt bi)
        {
            result = bi.Value;
            return true;
        }
        result = 0;
        return false;
    }

    public bool TryGetBytes(string key, out byte[] result)
    {
        if (TryGetValue(key, out var val) && val is BBytes bb)
        {
            result = bb.Value;
            return true;
        }
        result = Array.Empty<byte>();
        return false;
    }

    public bool TryGetString(string key, out string result)
    {
        if (TryGetBytes(key, out var bytes))
        {
            result = Encoding.UTF8.GetString(bytes);
            return true;
        }
        result = string.Empty;
        return false;
    }

    public bool TryGetDict(string key, out BDict result)
    {
        if (TryGetValue(key, out var val) && val is BDict bd)
        {
            result = bd;
            return true;
        }
        result = null!;
        return false;
    }

    public bool TryGetList(string key, out BList result)
    {
        if (TryGetValue(key, out var val) && val is BList bl)
        {
            result = bl;
            return true;
        }
        result = null!;
        return false;
    }

    public void Set(string key, long value) => this[key] = new BInt(value);
    public void Set(string key, string value) => this[key] = new BBytes(value);
    public void Set(string key, byte[] value) => this[key] = new BBytes(value);
}

public static class BencodeCodec
{
    public static BValue Decode(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        return DecodeNext(data, ref offset);
    }

    public static BValue Decode(ReadOnlySpan<byte> data, out int bytesConsumed)
    {
        int offset = 0;
        var value = DecodeNext(data, ref offset);
        bytesConsumed = offset;
        return value;
    }

    private static BValue DecodeNext(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset >= data.Length)
            throw new FormatException("Unexpected end of Bencode data.");

        int start = offset;
        byte prefix = data[offset];

        BValue value;
        if (prefix == (byte)'i')
        {
            offset++;
            int endIdx = data[offset..].IndexOf((byte)'e');
            if (endIdx < 0)
                throw new FormatException("Unterminated Bencode integer.");

            var numStr = Encoding.ASCII.GetString(data.Slice(offset, endIdx));
            if (!long.TryParse(numStr, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsed))
                throw new FormatException($"Invalid Bencode integer: '{numStr}'.");

            offset += endIdx + 1;
            value = new BInt(parsed);
        }
        else if (prefix == (byte)'l')
        {
            offset++;
            var list = new BList();
            while (offset < data.Length && data[offset] != (byte)'e')
            {
                list.Add(DecodeNext(data, ref offset));
            }
            if (offset >= data.Length)
                throw new FormatException("Unterminated Bencode list.");
            offset++;
            value = list;
        }
        else if (prefix == (byte)'d')
        {
            offset++;
            var dict = new BDict();
            while (offset < data.Length && data[offset] != (byte)'e')
            {
                var keyVal = DecodeNext(data, ref offset);
                if (keyVal is not BBytes keyBytes)
                    throw new FormatException("Bencode dictionary key must be a byte string.");
                var entryVal = DecodeNext(data, ref offset);
                dict.Entries[keyBytes.Value] = entryVal;
            }
            if (offset >= data.Length)
                throw new FormatException("Unterminated Bencode dictionary.");
            offset++;
            value = dict;
        }
        else if (prefix >= (byte)'0' && prefix <= (byte)'9')
        {
            int colonIdx = data[offset..].IndexOf((byte)':');
            if (colonIdx < 0)
                throw new FormatException("Invalid Bencode byte string (missing ':').");

            var lenStr = Encoding.ASCII.GetString(data.Slice(offset, colonIdx));
            if (!int.TryParse(lenStr, NumberStyles.None, CultureInfo.InvariantCulture, out int length) || length < 0)
                throw new FormatException($"Invalid Bencode byte string length: '{lenStr}'.");

            offset += colonIdx + 1;
            if (offset + length > data.Length)
                throw new FormatException("Bencode byte string exceeds buffer length.");

            var bytes = data.Slice(offset, length).ToArray();
            offset += length;
            value = new BBytes(bytes);
        }
        else
        {
            throw new FormatException($"Unexpected Bencode token 0x{prefix:X2} at offset {offset}.");
        }

        value.RawOffset = start;
        value.RawLength = offset - start;
        return value;
    }

    public static byte[] Encode(BValue value)
    {
        using var ms = new MemoryStream(256);
        EncodeTo(value, ms);
        return ms.ToArray();
    }

    public static void EncodeTo(BValue value, Stream stream)
    {
        switch (value)
        {
            case BInt bi:
            {
                var text = $"i{bi.Value.ToString(CultureInfo.InvariantCulture)}e";
                stream.Write(Encoding.ASCII.GetBytes(text));
                break;
            }
            case BBytes bb:
            {
                var prefix = Encoding.ASCII.GetBytes($"{bb.Value.Length.ToString(CultureInfo.InvariantCulture)}:");
                stream.Write(prefix);
                stream.Write(bb.Value);
                break;
            }
            case BList bl:
            {
                stream.WriteByte((byte)'l');
                foreach (var item in bl.Items)
                    EncodeTo(item, stream);
                stream.WriteByte((byte)'e');
                break;
            }
            case BDict bd:
            {
                stream.WriteByte((byte)'d');
                foreach (var kv in bd.Entries)
                {
                    var keyPrefix = Encoding.ASCII.GetBytes($"{kv.Key.Length.ToString(CultureInfo.InvariantCulture)}:");
                    stream.Write(keyPrefix);
                    stream.Write(kv.Key);
                    EncodeTo(kv.Value, stream);
                }
                stream.WriteByte((byte)'e');
                break;
            }
            default:
                throw new NotSupportedException($"Unsupported BValue type: {value.GetType().Name}");
        }
    }
}
