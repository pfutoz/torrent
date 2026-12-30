using System.Security.Cryptography;
using Trrent.Core.Protocol;

namespace Trrent.Core.Engine;

public sealed record BlockRequest(int PieceIndex, int Offset, int Length);

/// <summary>
/// Manages piece availability, Rarest-First / Sequential / End-Game selection,
/// per-file priorities, and in-progress block assembly.
/// </summary>
public sealed class PiecePicker
{
    public const int StandardBlockSize = 16384; // 16 KiB

    private sealed class ActivePiece
    {
        public int PieceIndex { get; init; }
        public int PieceSize { get; init; }
        public byte[] Buffer { get; init; } = Array.Empty<byte>();
        public int BlockCount { get; init; }
        public bool[] Received { get; init; } = Array.Empty<bool>();
        public DateTime[] RequestedAt { get; init; } = Array.Empty<DateTime>();
        public int ReceivedCount { get; set; }
    }

    private readonly object _sync = new();
    private readonly TorrentMetadata _meta;
    private readonly bool[] _have;
    private readonly int[] _availability;
    private readonly FilePriority[] _piecePriorities;
    private readonly Dictionary<int, ActivePiece> _active = new();
    private int _haveCount;

    public bool SequentialDownload { get; set; }
    public int PieceCount => _meta.PieceCount;
    public int HaveCount { get { lock (_sync) return _haveCount; } }

    public PiecePicker(TorrentMetadata meta, bool sequential = false)
    {
        _meta = meta;
        SequentialDownload = sequential;
        _have = new bool[meta.PieceCount];
        _availability = new int[meta.PieceCount];
        _piecePriorities = new FilePriority[meta.PieceCount];
        RecalculatePiecePriorities();
    }

    public void SetInitialHavePieces(bool[] verified)
    {
        lock (_sync)
        {
            _haveCount = 0;
            for (int i = 0; i < _have.Length && i < verified.Length; i++)
            {
                _have[i] = verified[i];
                if (verified[i]) _haveCount++;
            }
        }
    }

    public void RecalculatePiecePriorities()
    {
        lock (_sync)
        {
            Array.Fill(_piecePriorities, FilePriority.Skip);
            foreach (var f in _meta.Files)
            {
                if (f.Length == 0 || f.Priority == FilePriority.Skip) continue;
                int firstPiece = (int)(f.Offset / _meta.PieceLength);
                int lastPiece = (int)((f.Offset + f.Length - 1) / _meta.PieceLength);
                for (int p = firstPiece; p <= lastPiece && p < _piecePriorities.Length; p++)
                {
                    if (f.Priority > _piecePriorities[p])
                        _piecePriorities[p] = f.Priority;
                }
            }
        }
    }

    public bool HasPiece(int pieceIndex)
    {
        lock (_sync) return pieceIndex >= 0 && pieceIndex < _have.Length && _have[pieceIndex];
    }

    public bool[] SnapshotHavePieces()
    {
        lock (_sync) return _have.ToArray();
    }

    public byte[] BuildBitfieldBytes()
    {
        lock (_sync)
        {
            int byteLen = (_have.Length + 7) / 8;
            var bf = new byte[byteLen];
            for (int i = 0; i < _have.Length; i++)
            {
                if (_have[i])
                    bf[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
            return bf;
        }
    }

    public bool IsComplete
    {
        get
        {
            lock (_sync)
            {
                for (int i = 0; i < _have.Length; i++)
                {
                    if (_piecePriorities[i] != FilePriority.Skip && !_have[i])
                        return false;
                }
                return true;
            }
        }
    }

    public double GetProgressPercent()
    {
        lock (_sync)
        {
            int wanted = 0;
            int done = 0;
            for (int i = 0; i < _have.Length; i++)
            {
                if (_piecePriorities[i] == FilePriority.Skip) continue;
                wanted++;
                if (_have[i]) done++;
            }
            return wanted == 0 ? 100.0 : (done * 100.0) / wanted;
        }
    }

    public long GetRemainingWantedBytes()
    {
        lock (_sync)
        {
            long rem = 0;
            for (int i = 0; i < _have.Length; i++)
            {
                if (_piecePriorities[i] != FilePriority.Skip && !_have[i])
                    rem += _meta.GetPieceSize(i);
            }
            return rem;
        }
    }

    public double GetFileProgressPercent(TorrentFileEntry file)
    {
        if (file.Length == 0) return 100.0;
        lock (_sync)
        {
            int first = (int)(file.Offset / _meta.PieceLength);
            int last = (int)((file.Offset + file.Length - 1) / _meta.PieceLength);
            int total = last - first + 1;
            int have = 0;
            for (int p = first; p <= last && p < _have.Length; p++)
            {
                if (_have[p]) have++;
            }
            return (have * 100.0) / total;
        }
    }

    public void AddPeerBitfield(bool[] peerHas)
    {
        lock (_sync)
        {
            int n = Math.Min(peerHas.Length, _availability.Length);
            for (int i = 0; i < n; i++)
            {
                if (peerHas[i]) _availability[i]++;
            }
        }
    }

    public void RemovePeerBitfield(bool[] peerHas)
    {
        lock (_sync)
        {
            int n = Math.Min(peerHas.Length, _availability.Length);
            for (int i = 0; i < n; i++)
            {
                if (peerHas[i] && _availability[i] > 0) _availability[i]--;
            }
        }
    }

    public void IncrementAvailability(int pieceIndex)
    {
        lock (_sync)
        {
            if (pieceIndex >= 0 && pieceIndex < _availability.Length)
                _availability[pieceIndex]++;
        }
    }

    public bool PeerHasWantedPiece(bool[] peerHas)
    {
        lock (_sync)
        {
            int n = Math.Min(peerHas.Length, _have.Length);
            for (int i = 0; i < n; i++)
            {
                if (peerHas[i] && !_have[i] && _piecePriorities[i] != FilePriority.Skip)
                    return true;
            }
            return false;
        }
    }

    public List<BlockRequest> PickBlocks(bool[] peerHas, int maxBlocks, HashSet<BlockRequest> peerInFlight)
    {
        var picks = new List<BlockRequest>(maxBlocks);
        if (maxBlocks <= 0) return picks;

        var now = DateTime.UtcNow;
        var staleThreshold = TimeSpan.FromSeconds(10);

        lock (_sync)
        {
            // 1. Continue existing active pieces first (reduces partial piece fragmentation)
            foreach (var ap in _active.Values.OrderBy(a => a.PieceIndex))
            {
                if (picks.Count >= maxBlocks) return picks;
                if (ap.PieceIndex >= peerHas.Length || !peerHas[ap.PieceIndex]) continue;
                if (_piecePriorities[ap.PieceIndex] == FilePriority.Skip) continue;

                PickFromActivePieceLocked(ap, picks, maxBlocks, peerInFlight, now, staleThreshold, endGame: false);
            }

            // 2. Start new pieces based on priority + Sequential or Rarest-First
            while (picks.Count < maxBlocks)
            {
                int nextPiece = SelectNextPieceLocked(peerHas);
                if (nextPiece < 0) break;

                int size = _meta.GetPieceSize(nextPiece);
                int blockCount = (size + StandardBlockSize - 1) / StandardBlockSize;
                var ap = new ActivePiece
                {
                    PieceIndex = nextPiece,
                    PieceSize = size,
                    Buffer = new byte[size],
                    BlockCount = blockCount,
                    Received = new bool[blockCount],
                    RequestedAt = new DateTime[blockCount]
                };
                _active[nextPiece] = ap;

                PickFromActivePieceLocked(ap, picks, maxBlocks, peerInFlight, now, staleThreshold, endGame: false);
            }

            // 3. End-Game Mode: if no unrequested blocks remain, redundantly request remaining blocks from other peers
            if (picks.Count < maxBlocks && _active.Count > 0 && CountRemainingUnstartedPiecesLocked() == 0)
            {
                foreach (var ap in _active.Values)
                {
                    if (picks.Count >= maxBlocks) break;
                    if (ap.PieceIndex >= peerHas.Length || !peerHas[ap.PieceIndex]) continue;
                    PickFromActivePieceLocked(ap, picks, maxBlocks, peerInFlight, now, staleThreshold, endGame: true);
                }
            }
        }

        return picks;
    }

    /// <summary>
    /// Stores a received block. If the piece completes, verifies SHA-1 and returns the full piece buffer.
    /// </summary>
    public (bool PieceCompleted, bool HashValid, byte[]? CompletedData) ReceiveBlock(int pieceIndex, int offset, ReadOnlySpan<byte> data)
    {
        ActivePiece? completed = null;

        lock (_sync)
        {
            if (pieceIndex < 0 || pieceIndex >= _have.Length || _have[pieceIndex])
                return (false, true, null);

            if (!_active.TryGetValue(pieceIndex, out var ap))
                return (false, true, null);

            int blockIdx = offset / StandardBlockSize;
            if (blockIdx < 0 || blockIdx >= ap.BlockCount || offset + data.Length > ap.PieceSize)
                return (false, true, null);

            if (!ap.Received[blockIdx])
            {
                data.CopyTo(ap.Buffer.AsSpan(offset, data.Length));
                ap.Received[blockIdx] = true;
                ap.ReceivedCount++;
            }

            if (ap.ReceivedCount == ap.BlockCount)
            {
                completed = ap;
                _active.Remove(pieceIndex);
            }
        }

        if (completed is null)
            return (false, true, null);

        var actualHash = SHA1.HashData(completed.Buffer);
        bool valid = actualHash.AsSpan().SequenceEqual(_meta.GetExpectedPieceHash(pieceIndex));

        if (valid)
        {
            lock (_sync)
            {
                if (!_have[pieceIndex])
                {
                    _have[pieceIndex] = true;
                    _haveCount++;
                }
            }
            return (true, true, completed.Buffer);
        }

        return (true, false, null);
    }

    private int SelectNextPieceLocked(bool[] peerHas)
    {
        int bestPiece = -1;
        FilePriority bestPriority = FilePriority.Skip;
        int bestRarity = int.MaxValue;

        int n = Math.Min(peerHas.Length, _have.Length);
        for (int i = 0; i < n; i++)
        {
            if (_have[i] || !peerHas[i] || _active.ContainsKey(i))
                continue;

            var prio = _piecePriorities[i];
            if (prio == FilePriority.Skip)
                continue;

            if (SequentialDownload)
            {
                if (bestPiece < 0 || prio > bestPriority)
                {
                    bestPiece = i;
                    bestPriority = prio;
                    if (prio == FilePriority.High)
                        break;
                }
            }
            else
            {
                int rarity = _availability[i];
                if (bestPiece < 0 || prio > bestPriority || (prio == bestPriority && rarity < bestRarity))
                {
                    bestPiece = i;
                    bestPriority = prio;
                    bestRarity = rarity;
                }
            }
        }

        return bestPiece;
    }

    private int CountRemainingUnstartedPiecesLocked()
    {
        int count = 0;
        for (int i = 0; i < _have.Length; i++)
        {
            if (!_have[i] && _piecePriorities[i] != FilePriority.Skip && !_active.ContainsKey(i))
                count++;
        }
        return count;
    }

    private static void PickFromActivePieceLocked(
        ActivePiece ap,
        List<BlockRequest> picks,
        int maxBlocks,
        HashSet<BlockRequest> peerInFlight,
        DateTime now,
        TimeSpan staleThreshold,
        bool endGame)
    {
        for (int b = 0; b < ap.BlockCount && picks.Count < maxBlocks; b++)
        {
            if (ap.Received[b]) continue;

            int offset = b * StandardBlockSize;
            int len = Math.Min(StandardBlockSize, ap.PieceSize - offset);
            var req = new BlockRequest(ap.PieceIndex, offset, len);

            if (peerInFlight.Contains(req)) continue;

            bool notRequestedOrStale = ap.RequestedAt[b] == default || (now - ap.RequestedAt[b]) > staleThreshold;
            if (endGame || notRequestedOrStale)
            {
                ap.RequestedAt[b] = now;
                picks.Add(req);
            }
        }
    }
}
