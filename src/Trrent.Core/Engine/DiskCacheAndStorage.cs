using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Trrent.Core.Protocol;

namespace Trrent.Core.Engine;

/// <summary>
/// Thread-safe LRU piece cache in RAM that coalesces writes and accelerates seeding reads.
/// </summary>
public sealed class DiskCache
{
    private sealed class CacheEntry
    {
        public string Key { get; init; } = string.Empty;
        public byte[] Data { get; init; } = Array.Empty<byte>();
        public bool IsDirty { get; set; }
        public Func<byte[], Task>? FlushAction { get; init; }
        public LinkedListNode<CacheEntry>? Node { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, CacheEntry> _map = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _maxBytes;
    private long _currentBytes;

    public long CurrentUsageBytes => Interlocked.Read(ref _currentBytes);
    public long MaxBytes => Interlocked.Read(ref _maxBytes);

    public DiskCache(int capacityMb)
    {
        _maxBytes = Math.Max(4, capacityMb) * 1024L * 1024L;
    }

    public void UpdateCapacityMb(int capacityMb)
    {
        Interlocked.Exchange(ref _maxBytes, Math.Max(4, capacityMb) * 1024L * 1024L);
        _ = TrimIfNeededAsync();
    }

    public byte[]? TryGet(string key)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var entry) && entry.Node is not null)
            {
                _lru.Remove(entry.Node);
                _lru.AddFirst(entry.Node);
                return entry.Data;
            }
            return null;
        }
    }

    public async Task PutAsync(string key, byte[] data, bool isDirty, Func<byte[], Task>? flushAction = null)
    {
        List<CacheEntry>? toFlush = null;

        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing) && existing.Node is not null)
            {
                _lru.Remove(existing.Node);
                Interlocked.Add(ref _currentBytes, -existing.Data.Length);
                _map.Remove(key);
            }

            var entry = new CacheEntry
            {
                Key = key,
                Data = data,
                IsDirty = isDirty,
                FlushAction = flushAction
            };
            entry.Node = _lru.AddFirst(entry);
            _map[key] = entry;
            Interlocked.Add(ref _currentBytes, data.Length);

            toFlush = EvictLocked();
        }

        if (toFlush is not null)
        {
            foreach (var ev in toFlush)
            {
                if (ev.IsDirty && ev.FlushAction is not null)
                    await ev.FlushAction(ev.Data).ConfigureAwait(false);
            }
        }
    }

    public async Task FlushPrefixAsync(string prefix)
    {
        List<CacheEntry> dirty;
        lock (_sync)
        {
            dirty = _map.Values
                .Where(e => e.IsDirty && e.Key.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();
            foreach (var d in dirty)
                d.IsDirty = false;
        }

        foreach (var d in dirty)
        {
            if (d.FlushAction is not null)
                await d.FlushAction(d.Data).ConfigureAwait(false);
        }
    }

    public async Task FlushAllAsync()
    {
        List<CacheEntry> dirty;
        lock (_sync)
        {
            dirty = _map.Values.Where(e => e.IsDirty).ToList();
            foreach (var d in dirty)
                d.IsDirty = false;
        }

        foreach (var d in dirty)
        {
            if (d.FlushAction is not null)
                await d.FlushAction(d.Data).ConfigureAwait(false);
        }
    }

    private async Task TrimIfNeededAsync()
    {
        List<CacheEntry>? evicted;
        lock (_sync)
        {
            evicted = EvictLocked();
        }

        if (evicted is not null)
        {
            foreach (var ev in evicted)
            {
                if (ev.IsDirty && ev.FlushAction is not null)
                    await ev.FlushAction(ev.Data).ConfigureAwait(false);
            }
        }
    }

    private List<CacheEntry>? EvictLocked()
    {
        List<CacheEntry>? evicted = null;
        long limit = Interlocked.Read(ref _maxBytes);
        while (Interlocked.Read(ref _currentBytes) > limit && _lru.Last is not null)
        {
            var last = _lru.Last.Value;
            _lru.RemoveLast();
            _map.Remove(last.Key);
            Interlocked.Add(ref _currentBytes, -last.Data.Length);
            if (last.IsDirty)
            {
                evicted ??= new List<CacheEntry>();
                evicted.Add(last);
            }
        }
        return evicted;
    }
}

/// <summary>
/// Manages async multi-file piece reads/writes using SafeFileHandle + RandomAccess and DiskCache.
/// </summary>
public sealed class StorageManager : IDisposable
{
    private readonly TorrentMetadata _meta;
    private readonly string _savePath;
    private readonly DiskCache _cache;
    private readonly bool _preallocate;
    private readonly SafeFileHandle?[] _handles;
    private readonly string[] _fullPaths;
    private readonly object _handleLock = new();
    private bool _disposed;

    public string SavePath => _savePath;

    public StorageManager(TorrentMetadata meta, string savePath, DiskCache cache, bool preallocate)
    {
        _meta = meta;
        _savePath = savePath;
        _cache = cache;
        _preallocate = preallocate;
        _handles = new SafeFileHandle?[meta.Files.Count];
        _fullPaths = new string[meta.Files.Count];

        string rootDir = meta.IsMultiFile ? Path.Combine(savePath, meta.Name) : savePath;
        for (int i = 0; i < meta.Files.Count; i++)
        {
            _fullPaths[i] = Path.Combine(rootDir, meta.Files[i].RelativePath);
        }
    }

    public string GetPrimaryOpenPath() =>
        _meta.IsMultiFile ? Path.Combine(_savePath, _meta.Name) : _savePath;

    private string CacheKey(int pieceIndex) => $"{_meta.InfoHashHex}:{pieceIndex}";

    private SafeFileHandle GetOrOpenHandle(int fileIndex, bool forWrite)
    {
        lock (_handleLock)
        {
            var existing = _handles[fileIndex];
            if (existing is not null && !existing.IsInvalid && !existing.IsClosed)
                return existing;

            var path = _fullPaths[fileIndex];
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var mode = forWrite ? FileMode.OpenOrCreate : FileMode.Open;
            var access = FileAccess.ReadWrite;
            var handle = File.OpenHandle(path, mode, access, FileShare.ReadWrite, FileOptions.Asynchronous | FileOptions.RandomAccess);

            if (forWrite && _preallocate && _meta.Files[fileIndex].Length > 0)
            {
                long curLen = RandomAccess.GetLength(handle);
                if (curLen < _meta.Files[fileIndex].Length)
                    RandomAccess.SetLength(handle, _meta.Files[fileIndex].Length);
            }

            _handles[fileIndex] = handle;
            return handle;
        }
    }

    public async Task WritePieceAsync(int pieceIndex, byte[] pieceData, CancellationToken ct)
    {
        var copy = pieceData.ToArray();
        await _cache.PutAsync(CacheKey(pieceIndex), copy, isDirty: true, async data =>
        {
            await WritePieceToDiskDirectAsync(pieceIndex, data, CancellationToken.None).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task WritePieceToDiskDirectAsync(int pieceIndex, byte[] data, CancellationToken ct)
    {
        if (_disposed) return;

        long pieceGlobalOffset = (long)pieceIndex * _meta.PieceLength;
        int remaining = data.Length;
        int dataOffset = 0;

        for (int i = 0; i < _meta.Files.Count && remaining > 0; i++)
        {
            var f = _meta.Files[i];
            if (f.Length == 0) continue;
            long fileStart = f.Offset;
            long fileEnd = f.Offset + f.Length;

            if (pieceGlobalOffset >= fileEnd || pieceGlobalOffset + remaining <= fileStart)
                continue;

            long writeOffsetInFile = Math.Max(0, pieceGlobalOffset - fileStart);
            int bytesToWrite = (int)Math.Min(remaining, fileEnd - (fileStart + writeOffsetInFile));

            var handle = GetOrOpenHandle(i, forWrite: true);
            await RandomAccess.WriteAsync(handle, data.AsMemory(dataOffset, bytesToWrite), writeOffsetInFile, ct)
                .ConfigureAwait(false);

            pieceGlobalOffset += bytesToWrite;
            dataOffset += bytesToWrite;
            remaining -= bytesToWrite;
        }
    }

    public async Task<byte[]?> ReadBlockAsync(int pieceIndex, int blockOffset, int blockLength, CancellationToken ct)
    {
        var cached = _cache.TryGet(CacheKey(pieceIndex));
        if (cached is not null)
        {
            if (blockOffset + blockLength > cached.Length)
                return null;
            return cached.AsSpan(blockOffset, blockLength).ToArray();
        }

        var fullPiece = await ReadPieceFromDiskDirectAsync(pieceIndex, ct).ConfigureAwait(false);
        if (fullPiece is null || blockOffset + blockLength > fullPiece.Length)
            return null;

        await _cache.PutAsync(CacheKey(pieceIndex), fullPiece, isDirty: false).ConfigureAwait(false);
        return fullPiece.AsSpan(blockOffset, blockLength).ToArray();
    }

    public async Task<byte[]?> ReadPieceFromDiskDirectAsync(int pieceIndex, CancellationToken ct)
    {
        if (_disposed) return null;

        int pieceSize = _meta.GetPieceSize(pieceIndex);
        var buffer = new byte[pieceSize];
        long pieceGlobalOffset = (long)pieceIndex * _meta.PieceLength;
        int remaining = pieceSize;
        int dataOffset = 0;

        for (int i = 0; i < _meta.Files.Count && remaining > 0; i++)
        {
            var f = _meta.Files[i];
            if (f.Length == 0) continue;
            long fileStart = f.Offset;
            long fileEnd = f.Offset + f.Length;

            if (pieceGlobalOffset >= fileEnd || pieceGlobalOffset + remaining <= fileStart)
                continue;

            if (!File.Exists(_fullPaths[i]))
                return null;

            long readOffsetInFile = Math.Max(0, pieceGlobalOffset - fileStart);
            int bytesToRead = (int)Math.Min(remaining, fileEnd - (fileStart + readOffsetInFile));

            var handle = GetOrOpenHandle(i, forWrite: false);
            if (RandomAccess.GetLength(handle) < readOffsetInFile + bytesToRead)
                return null;

            int readTotal = 0;
            while (readTotal < bytesToRead)
            {
                int n = await RandomAccess.ReadAsync(
                    handle,
                    buffer.AsMemory(dataOffset + readTotal, bytesToRead - readTotal),
                    readOffsetInFile + readTotal,
                    ct).ConfigureAwait(false);
                if (n == 0) return null;
                readTotal += n;
            }

            pieceGlobalOffset += bytesToRead;
            dataOffset += bytesToRead;
            remaining -= bytesToRead;
        }

        return buffer;
    }

    public async Task<bool[]> VerifyExistingPiecesAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var result = new bool[_meta.PieceCount];
        bool anyFileExists = _fullPaths.Any(File.Exists);
        if (!anyFileExists)
            return result;

        for (int p = 0; p < _meta.PieceCount; p++)
        {
            ct.ThrowIfCancellationRequested();
            var data = await ReadPieceFromDiskDirectAsync(p, ct).ConfigureAwait(false);
            if (data is not null)
            {
                var hash = SHA1.HashData(data);
                if (hash.AsSpan().SequenceEqual(_meta.GetExpectedPieceHash(p)))
                    result[p] = true;
            }
            if (progress is not null && (p % 16 == 0 || p == _meta.PieceCount - 1))
                progress.Report((double)(p + 1) / _meta.PieceCount);
        }

        return result;
    }

    public Task FlushAsync() => _cache.FlushPrefixAsync($"{_meta.InfoHashHex}:");

    public void CloseHandles()
    {
        lock (_handleLock)
        {
            for (int i = 0; i < _handles.Length; i++)
            {
                try { _handles[i]?.Dispose(); } catch { }
                _handles[i] = null;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseHandles();
    }
}
