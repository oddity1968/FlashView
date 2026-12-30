using System.Collections.Concurrent;
using FlashView.Models;

namespace FlashView.Services;

public sealed class ImageCacheService : IDisposable
{
    private long _maxMemoryBytes = 512L * 1024 * 1024;
    private int _maxEntries = 14;
    private int _prefetchCount = 3;

    public void Configure(int maxMemoryMB, int prefetchCount)
    {
        lock (_lock)
        {
            _maxMemoryBytes = Math.Clamp(maxMemoryMB, 128, 4096) * 1024L * 1024L;
            _maxEntries = Math.Clamp(maxMemoryMB / 32, 6, 48);
            _prefetchCount = Math.Clamp(prefetchCount, 0, 6);
            EvictIfNeeded();
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<CacheItem>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheItem> _lru = new();
    private readonly ConcurrentDictionary<string, Task<DecodedImage>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private long _currentMemoryBytes;
    private CancellationTokenSource? _prefetchCts;

    private sealed class CacheItem
    {
        public required string Key { get; init; }
        public required DecodedImage Value { get; init; }
    }

    public bool TryGetCached(string path, out DecodedImage? image)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(path, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                image = node.Value.Value;
                return true;
            }
        }

        image = null;
        return false;
    }

    public Task<DecodedImage> GetOrDecodeAsync(string path, CancellationToken ct = default)
    {
        if (TryGetCached(path, out var cached) && cached is not null)
        {
            return Task.FromResult(cached);
        }

        return _inFlight.GetOrAdd(path, p => DecodeAndCacheAsync(p, ct));
    }

    private async Task<DecodedImage> DecodeAndCacheAsync(string path, CancellationToken ct)
    {
        try
        {
            var decoded = await Task.Run(() => ImageDecoderService.DecodeFull(path, ct), ct).ConfigureAwait(false);
            Put(path, decoded);
            return decoded;
        }
        finally
        {
            _inFlight.TryRemove(path, out _);
        }
    }

    private void Put(string path, DecodedImage image)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(path, out var existing))
            {
                _currentMemoryBytes -= existing.Value.Value.EstimatedMemoryBytes;
                _lru.Remove(existing);
                _map.Remove(path);
            }

            var node = new LinkedListNode<CacheItem>(new CacheItem { Key = path, Value = image });
            _lru.AddFirst(node);
            _map[path] = node;
            _currentMemoryBytes += image.EstimatedMemoryBytes;

            EvictIfNeeded();
        }
    }

    private void EvictIfNeeded()
    {
        while ((_currentMemoryBytes > _maxMemoryBytes || _lru.Count > _maxEntries) && _lru.Count > 1)
        {
            var last = _lru.Last!;
            _currentMemoryBytes -= last.Value.Value.EstimatedMemoryBytes;
            _map.Remove(last.Value.Key);
            _lru.RemoveLast();
        }
    }

    public void PrefetchAround(IReadOnlyList<ImageEntry> entries, int currentIndex, int direction)
    {
        if (_prefetchCount <= 0 || entries.Count <= 1 || currentIndex < 0 || currentIndex >= entries.Count)
            return;

        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _prefetchCts = cts;
        var token = cts.Token;

        int step = direction < 0 ? -1 : 1;
        var offsets = new List<int>(_prefetchCount + 1);
        for (int i = 1; i <= _prefetchCount; i++)
            offsets.Add(step * i);
        offsets.Add(-step);

        var targets = new List<string>(offsets.Count);
        foreach (int offset in offsets)
        {
            int idx = currentIndex + offset;
            if (idx >= 0 && idx < entries.Count)
            {
                string p = entries[idx].FullPath;
                if (!TryGetCached(p, out _) && !_inFlight.ContainsKey(p))
                {
                    targets.Add(p);
                }
            }
        }

        if (targets.Count == 0) return;

        _ = Task.Run(async () =>
        {
            foreach (string target in targets)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    await GetOrDecodeAsync(target, token).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore prefetch errors/cancellations
                }
            }
        }, token);
    }

    public void Invalidate(string path)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(path, out var node))
            {
                _currentMemoryBytes -= node.Value.Value.EstimatedMemoryBytes;
                _lru.Remove(node);
                _map.Remove(path);
            }
        }
    }

    public void Clear()
    {
        _prefetchCts?.Cancel();
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
            _currentMemoryBytes = 0;
        }
    }

    public void Dispose()
    {
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
    }
}
