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
            _maxEntries = Math.Clamp(maxMemoryMB / 16, 12, 64);
            _prefetchCount = Math.Clamp(prefetchCount, 0, 8);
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

    public Task<DecodedImage> GetOrDecodeAsync(string path, CancellationToken ct = default, bool preferFastPreview = false)
    {
        if (TryGetCached(path, out var cached) && cached is not null &&
            (preferFastPreview || !cached.IsDownsampledPreview))
        {
            return Task.FromResult(cached);
        }

        string flightKey = preferFastPreview ? path : path + "|full";
        int maxDim = preferFastPreview ? ImageDecoderService.FastDisplayMaxDimension : 0;
        return _inFlight.GetOrAdd(flightKey, _ => DecodeAndCacheAsync(path, flightKey, maxDim, ct));
    }

    private async Task<DecodedImage> DecodeAndCacheAsync(string path, string flightKey, int maxDisplayDimension, CancellationToken ct)
    {
        try
        {
            var decoded = await Task.Run(() => ImageDecoderService.DecodeFull(path, ct, maxDisplayDimension), ct).ConfigureAwait(false);
            Put(path, decoded);
            return decoded;
        }
        finally
        {
            _inFlight.TryRemove(flightKey, out _);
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

    public void PrefetchAround(IReadOnlyList<ImageEntry> entries, int currentIndex, int direction, bool preferFastPreview = true)
    {
        if (_prefetchCount <= 0 || entries.Count <= 1 || currentIndex < 0 || currentIndex >= entries.Count)
            return;

        int step = direction < 0 ? -1 : 1;
        int ahead = Math.Max(_prefetchCount, 3);
        var offsets = new List<int>(ahead + 1);
        for (int i = 1; i <= ahead; i++)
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

        StartPrefetch(targets, preferFastPreview);
    }

    public void PrefetchPaths(IReadOnlyList<string> paths, int currentIndex, int direction, bool preferFastPreview = true)
    {
        if (_prefetchCount <= 0 || paths.Count <= 1 || currentIndex < 0 || currentIndex >= paths.Count)
            return;

        int step = direction < 0 ? -1 : 1;
        int ahead = Math.Max(_prefetchCount, 4);
        var offsets = new List<int>(ahead + 2);
        for (int i = 1; i <= ahead; i++)
            offsets.Add(step * i);
        for (int i = 1; i <= 2; i++)
            offsets.Add(-step * i);

        var targets = new List<string>(offsets.Count);
        foreach (int offset in offsets)
        {
            int idx = currentIndex + offset;
            if (idx >= 0 && idx < paths.Count)
            {
                string p = paths[idx];
                if (!string.IsNullOrEmpty(p) && !TryGetCached(p, out _) && !_inFlight.ContainsKey(p))
                {
                    targets.Add(p);
                }
            }
        }

        StartPrefetch(targets, preferFastPreview);
    }

    private void StartPrefetch(List<string> targets, bool preferFastPreview)
    {
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _prefetchCts = cts;
        var token = cts.Token;

        if (targets.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(
                    targets,
                    new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token },
                    async (target, ct) =>
                    {
                        try
                        {
                            await GetOrDecodeAsync(target, ct, preferFastPreview).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Ignore prefetch errors/cancellations
                        }
                    }).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation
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
