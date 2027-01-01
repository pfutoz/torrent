using System.Security.Cryptography;
using System.Text;
using Torrent.Core.Bencode;

namespace Torrent.Core.Protocol;

public enum FilePriority
{
    Skip = 0,
    Low = 1,
    Normal = 2,
    High = 3
}

public sealed class TorrentFileEntry
{
    public int Index { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public long Length { get; init; }
    public long Offset { get; init; }
    public FilePriority Priority { get; set; } = FilePriority.Normal;
}

/// <summary>
/// .torrent ファイル（BEP 3）のメタデータ解析および生成を行うモデル。
/// 単一ファイル・マルチファイル構成の両方に対応し、ファイル単位優先度と厳密な InfoHash を管理する。
/// </summary>
public sealed class TorrentMetadata
{
    public byte[] InfoHash { get; init; } = Array.Empty<byte>();
    public string InfoHashHex => Convert.ToHexString(InfoHash).ToLowerInvariant();
    public string Name { get; init; } = string.Empty;
    public int PieceLength { get; init; }
    public long TotalLength { get; init; }
    public byte[] PieceHashes { get; init; } = Array.Empty<byte>();
    public int PieceCount => PieceHashes.Length / 20;
    public bool IsPrivate { get; init; }
    public bool IsMultiFile { get; init; }
    public List<TorrentFileEntry> Files { get; init; } = new();
    public List<string> Trackers { get; init; } = new();
    public byte[] RawInfoBytes { get; init; } = Array.Empty<byte>();

    public int GetPieceSize(int pieceIndex)
    {
        if (pieceIndex < 0 || pieceIndex >= PieceCount)
            throw new ArgumentOutOfRangeException(nameof(pieceIndex));
        if (pieceIndex < PieceCount - 1)
            return PieceLength;
        long rem = TotalLength - (long)pieceIndex * PieceLength;
        return (int)rem;
    }

    public ReadOnlySpan<byte> GetExpectedPieceHash(int pieceIndex) =>
        PieceHashes.AsSpan(pieceIndex * 20, 20);

    public string ToMagnetUri()
    {
        var sb = new StringBuilder($"magnet:?xt=urn:btih:{InfoHashHex}");
        if (!string.IsNullOrWhiteSpace(Name))
            sb.Append("&dn=").Append(Uri.EscapeDataString(Name));
        foreach (var tr in Trackers.Take(10))
            sb.Append("&tr=").Append(Uri.EscapeDataString(tr));
        return sb.ToString();
    }

    public static TorrentMetadata FromFile(string path) => FromBytes(File.ReadAllBytes(path));

    public static TorrentMetadata FromBytes(byte[] rawTorrent)
    {
        if (BencodeCodec.Decode(rawTorrent) is not BDict root)
            throw new FormatException("Invalid .torrent file: root is not a dictionary.");

        if (!root.TryGetDict("info", out var info))
            throw new FormatException("Invalid .torrent file: missing 'info' dictionary.");

        byte[] rawInfo = info.RawOffset >= 0 && info.RawLength > 0
            ? rawTorrent.AsSpan(info.RawOffset, info.RawLength).ToArray()
            : BencodeCodec.Encode(info);

        var trackers = new List<string>();
        if (root.TryGetString("announce", out var announce) && !string.IsNullOrWhiteSpace(announce))
            trackers.Add(announce.Trim());

        if (root.TryGetList("announce-list", out var tiers))
        {
            foreach (var tierVal in tiers.Items)
            {
                if (tierVal is BList tier)
                {
                    foreach (var urlVal in tier.Items)
                    {
                        if (urlVal is BBytes bb)
                        {
                            var url = bb.AsUtf8().Trim();
                            if (!string.IsNullOrWhiteSpace(url) && !trackers.Contains(url, StringComparer.OrdinalIgnoreCase))
                                trackers.Add(url);
                        }
                    }
                }
            }
        }

        return FromRawInfoBytes(rawInfo, trackers);
    }

    public static TorrentMetadata FromRawInfoBytes(byte[] rawInfo, IEnumerable<string>? trackers = null)
    {
        if (BencodeCodec.Decode(rawInfo) is not BDict info)
            throw new FormatException("Invalid torrent 'info' dictionary.");

        var infoHash = SHA1.HashData(rawInfo);
        var name = info.TryGetString("name.utf-8", out var utf8Name)
            ? utf8Name
            : (info.TryGetString("name", out var plainName) ? plainName : Convert.ToHexString(infoHash).ToLowerInvariant());

        if (!info.TryGetInt("piece length", out long pieceLen) || pieceLen <= 0)
            throw new FormatException("Invalid or missing 'piece length'.");

        if (!info.TryGetBytes("pieces", out var pieces) || pieces.Length % 20 != 0 || pieces.Length == 0)
            throw new FormatException("Invalid or missing 'pieces' hash list.");

        bool isPrivate = info.TryGetInt("private", out long priv) && priv == 1;

        var files = new List<TorrentFileEntry>();
        long totalLength = 0;
        bool isMultiFile = false;

        if (info.TryGetList("files", out var fileList))
        {
            isMultiFile = true;
            int idx = 0;
            foreach (var item in fileList.Items)
            {
                if (item is not BDict fdict) continue;
                if (!fdict.TryGetInt("length", out long flen) || flen < 0) continue;

                var pathParts = new List<string>();
                if (fdict.TryGetList("path.utf-8", out var utf8Path) || fdict.TryGetList("path", out utf8Path))
                {
                    foreach (var p in utf8Path.Items)
                    {
                        if (p is BBytes pb)
                            pathParts.Add(SanitizePathSegment(pb.AsUtf8()));
                    }
                }
                if (pathParts.Count == 0)
                    pathParts.Add($"file_{idx}");

                files.Add(new TorrentFileEntry
                {
                    Index = idx++,
                    RelativePath = Path.Combine(pathParts.ToArray()),
                    Length = flen,
                    Offset = totalLength
                });
                totalLength += flen;
            }
        }
        else if (info.TryGetInt("length", out long singleLen) && singleLen >= 0)
        {
            files.Add(new TorrentFileEntry
            {
                Index = 0,
                RelativePath = SanitizePathSegment(name),
                Length = singleLen,
                Offset = 0
            });
            totalLength = singleLen;
        }
        else
        {
            throw new FormatException("Torrent 'info' contains neither 'length' nor 'files'.");
        }

        return new TorrentMetadata
        {
            InfoHash = infoHash,
            Name = SanitizePathSegment(name),
            PieceLength = (int)pieceLen,
            TotalLength = totalLength,
            PieceHashes = pieces,
            IsPrivate = isPrivate,
            IsMultiFile = isMultiFile,
            Files = files,
            Trackers = trackers?.Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>(),
            RawInfoBytes = rawInfo
        };
    }

    /// <summary>
    /// Creates a valid .torrent byte array from a local file or directory (used for seeding & E2E tests).
    /// </summary>
    public static byte[] CreateTorrentBytes(string sourcePath, int pieceLength = 32768, IEnumerable<string>? trackers = null)
    {
        var info = new BDict();
        info.Set("piece length", pieceLength);

        var filePaths = new List<(string FullPath, string[] RelativeParts, long Length)>();
        bool isDir = Directory.Exists(sourcePath);
        string rootName;

        if (isDir)
        {
            rootName = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            info.Set("name", rootName);
            var filesList = new BList();

            foreach (var full in Directory.GetFiles(sourcePath, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(sourcePath, full);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var len = new FileInfo(full).Length;
                filePaths.Add((full, parts, len));

                var fdict = new BDict();
                fdict.Set("length", len);
                var plist = new BList();
                foreach (var p in parts) plist.Add(new BBytes(p));
                fdict["path"] = plist;
                filesList.Add(fdict);
            }
            info["files"] = filesList;
        }
        else
        {
            rootName = Path.GetFileName(sourcePath);
            var len = new FileInfo(sourcePath).Length;
            info.Set("name", rootName);
            info.Set("length", len);
            filePaths.Add((sourcePath, new[] { rootName }, len));
        }

        // Hash pieces across concatenated files
        using var piecesMs = new MemoryStream();
        var buffer = new byte[pieceLength];
        int filled = 0;

        foreach (var f in filePaths)
        {
            using var fs = File.OpenRead(f.FullPath);
            while (true)
            {
                int n = fs.Read(buffer, filled, pieceLength - filled);
                if (n == 0) break;
                filled += n;
                if (filled == pieceLength)
                {
                    piecesMs.Write(SHA1.HashData(buffer));
                    filled = 0;
                }
            }
        }
        if (filled > 0)
            piecesMs.Write(SHA1.HashData(buffer.AsSpan(0, filled)));

        info.Set("pieces", piecesMs.ToArray());

        var root = new BDict();
        root["info"] = info;
        var trackerList = trackers?.ToList() ?? new List<string>();
        if (trackerList.Count > 0)
        {
            root.Set("announce", trackerList[0]);
            var tiers = new BList();
            foreach (var t in trackerList)
                tiers.Add(new BList(new BValue[] { new BBytes(t) }));
            root["announce-list"] = tiers;
        }

        return BencodeCodec.Encode(root);
    }

    private static string SanitizePathSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment is "." or "..")
            return "_";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = segment.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
