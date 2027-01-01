using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using FlashView.Models;

namespace FlashView.Services;

public sealed class ThumbnailCacheService : IDisposable
{
    private const int MaxCachedThumbnails = 600;
    private readonly SemaphoreSlim _concurrency = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
    private readonly ConcurrentDictionary<string, Bitmap> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _evictionQueue = new();
    private readonly ConcurrentDictionary<string, byte> _inProgress = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _batchCts = new();
    private int _activeMainDecodes;

    public void BeginMainDecode() => Interlocked.Increment(ref _activeMainDecodes);

    public void EndMainDecode()
    {
        if (Interlocked.Decrement(ref _activeMainDecodes) < 0)
            Interlocked.Exchange(ref _activeMainDecodes, 0);
    }

    public void CancelAll()
    {
        _batchCts.Cancel();
        _batchCts.Dispose();
        _batchCts = new CancellationTokenSource();
        _inProgress.Clear();
    }

    public void Clear()
    {
        CancelAll();
        _cache.Clear();
        while (_evictionQueue.TryDequeue(out _)) { }
    }

    public void Invalidate(string path)
    {
        _cache.TryRemove(path, out _);
    }

    public void RequestThumbnail(ImageEntry entry, Action<ImageEntry, Bitmap> onReady)
    {
        if (entry.Thumbnail is not null) return;

        if (_cache.TryGetValue(entry.FullPath, out var cached))
        {
            onReady(entry, cached);
            return;
        }

        if (!_inProgress.TryAdd(entry.FullPath, 0))
            return;

        var token = _batchCts.Token;

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                // Yield disk I/O & CPU while a main full-resolution photo is actively decoding
                int waits = 0;
                while (Volatile.Read(ref _activeMainDecodes) > 0 && waits < 20 && !token.IsCancellationRequested)
                {
                    await Task.Delay(15, token).ConfigureAwait(false);
                    waits++;
                }
                if (token.IsCancellationRequested) return;

                await _concurrency.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                if (token.IsCancellationRequested) return;

                var thumb = ImageDecoderService.DecodeThumbnail(entry.FullPath, 128, token);
                if (thumb is not null && !token.IsCancellationRequested)
                {
                    if (_cache.TryAdd(entry.FullPath, thumb))
                    {
                        _evictionQueue.Enqueue(entry.FullPath);
                        while (_cache.Count > MaxCachedThumbnails && _evictionQueue.TryDequeue(out var oldest))
                        {
                            _cache.TryRemove(oldest, out _);
                        }
                    }
                    onReady(entry, thumb);
                }
            }
            catch
            {
                // Ignore cancellation or corrupt files
            }
            finally
            {
                if (acquired) _concurrency.Release();
                _inProgress.TryRemove(entry.FullPath, out _);
            }
        }, token);
    }

    public void Dispose()
    {
        _batchCts.Cancel();
        _batchCts.Dispose();
        _concurrency.Dispose();
    }
}
