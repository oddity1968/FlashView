using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using FlashView.Models;

namespace FlashView.Services;

public sealed class ThumbnailCacheService : IDisposable
{
    private const int MaxCachedThumbnails = 600;
    private readonly SemaphoreSlim _concurrency = new(Math.Max(2, Environment.ProcessorCount / 2));
    private readonly ConcurrentDictionary<string, Bitmap> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _evictionQueue = new();
    private readonly ConcurrentDictionary<string, byte> _inProgress = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _batchCts = new();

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
                await _concurrency.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                if (token.IsCancellationRequested) return;

                var thumb = ImageDecoderService.DecodeThumbnail(entry.FullPath, 200, token);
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
