using System.Text;

namespace Torrent.Core.Protocol;

/// <summary>
/// Magnet URI（magnet:?xt=urn:btih:...）のパーサー。
/// 40文字 16進形式および 32文字 Base32 形式の InfoHash、表示名（dn）、複数トラッカー（tr）を解析する。
/// </summary>
public sealed class MagnetLink
{
    public byte[] InfoHash { get; init; } = Array.Empty<byte>();
    public string InfoHashHex => Convert.ToHexString(InfoHash).ToLowerInvariant();
    public string DisplayName { get; init; } = string.Empty;
    public List<string> Trackers { get; init; } = new();

    public static bool TryParse(string uri, out MagnetLink? magnet)
    {
        magnet = null;
        if (string.IsNullOrWhiteSpace(uri))
            return false;

        var trimmed = uri.Trim();
        if (!trimmed.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            return false;

        var query = trimmed["magnet:?".Length..];
        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries);

        byte[]? hash = null;
        string displayName = string.Empty;
        var trackers = new List<string>();

        foreach (var part in parts)
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].ToLowerInvariant();
            var val = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));

            if (key == "xt" && val.StartsWith("urn:btih:", StringComparison.OrdinalIgnoreCase))
            {
                var rawHash = val["urn:btih:".Length..].Trim();
                if (rawHash.Length == 40)
                {
                    try { hash = Convert.FromHexString(rawHash); } catch { }
                }
                else if (rawHash.Length == 32)
                {
                    hash = DecodeBase32(rawHash);
                }
            }
            else if (key == "dn")
            {
                displayName = val;
            }
            else if (key == "tr" && !string.IsNullOrWhiteSpace(val))
            {
                if (!trackers.Contains(val, StringComparer.OrdinalIgnoreCase))
                    trackers.Add(val);
            }
        }

        if (hash is null || hash.Length != 20)
            return false;

        magnet = new MagnetLink
        {
            InfoHash = hash,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Convert.ToHexString(hash).ToLowerInvariant() : displayName,
            Trackers = trackers
        };
        return true;
    }

    private static byte[]? DecodeBase32(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var s = input.TrimEnd('=').ToUpperInvariant();
        var output = new List<byte>(20);
        int buffer = 0;
        int bitsLeft = 0;

        foreach (char c in s)
        {
            int val = alphabet.IndexOf(c);
            if (val < 0) return null;
            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }

        return output.Count == 20 ? output.ToArray() : null;
    }
}
