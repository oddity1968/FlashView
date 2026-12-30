using System.IO;
using ImageMagick;

namespace FlashView.Services;

public enum ResizeMode
{
    KeepOriginal,
    ByPixels,
    ByPercent,
    ByMaxDimension
}

public enum ResizeOutputFormat
{
    KeepOriginal,
    Jpeg,
    WebP,
    Png,
    Avif
}

public sealed class ResizeOptions
{
    public ResizeMode Mode { get; set; } = ResizeMode.ByMaxDimension;
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public bool KeepAspectRatio { get; set; } = true;
    public int Percent { get; set; } = 50;
    public int MaxDimension { get; set; } = 1920;

    public ResizeOutputFormat Format { get; set; } = ResizeOutputFormat.Jpeg;
    public int Quality { get; set; } = 85;
    public bool UseTargetFileSize { get; set; } = false;
    public int TargetFileSizeKB { get; set; } = 500;
    public bool StripMetadata { get; set; } = true;
}

public sealed class ResizeEstimateResult
{
    public long OriginalBytes { get; init; }
    public long EstimatedBytes { get; init; }
    public int OutputWidth { get; init; }
    public int OutputHeight { get; init; }
    public int UsedQuality { get; init; }
    public double SavedPercent => OriginalBytes > 0
        ? (1.0 - (double)EstimatedBytes / OriginalBytes) * 100.0
        : 0;
}

public sealed class BatchProgressInfo
{
    public int Completed { get; init; }
    public int Total { get; init; }
    public long TotalOriginalBytes { get; init; }
    public long TotalOutputBytes { get; init; }
    public string CurrentFileName { get; init; } = "";
}

public static class ImageResizeService
{
    public static string GetTargetExtension(string sourcePath, ResizeOutputFormat format) => format switch
    {
        ResizeOutputFormat.Jpeg => ".jpg",
        ResizeOutputFormat.WebP => ".webp",
        ResizeOutputFormat.Png => ".png",
        ResizeOutputFormat.Avif => ".avif",
        _ => Path.GetExtension(sourcePath).ToLowerInvariant() is { Length: > 1 } ext ? ext : ".jpg"
    };

    private static MagickFormat ResolveMagickFormat(string sourcePath, ResizeOutputFormat format) => format switch
    {
        ResizeOutputFormat.Jpeg => MagickFormat.Jpeg,
        ResizeOutputFormat.WebP => MagickFormat.WebP,
        ResizeOutputFormat.Png => MagickFormat.Png,
        ResizeOutputFormat.Avif => MagickFormat.Avif,
        _ => Path.GetExtension(sourcePath).ToLowerInvariant() switch
        {
            ".png" => MagickFormat.Png,
            ".webp" => MagickFormat.WebP,
            ".avif" => MagickFormat.Avif,
            ".bmp" => MagickFormat.Bmp,
            ".tif" or ".tiff" => MagickFormat.Tiff,
            _ => MagickFormat.Jpeg
        }
    };

    private static void ApplyResizeTransform(MagickImage img, ResizeOptions opt)
    {
        img.AutoOrient();
        img.FilterType = FilterType.Lanczos;

        int srcW = (int)img.Width;
        int srcH = (int)img.Height;

        switch (opt.Mode)
        {
            case ResizeMode.ByPixels:
            {
                int w = Math.Max(1, opt.Width);
                int h = Math.Max(1, opt.Height);
                var geo = new MagickGeometry((uint)w, (uint)h)
                {
                    IgnoreAspectRatio = !opt.KeepAspectRatio
                };
                img.Resize(geo);
                break;
            }
            case ResizeMode.ByPercent:
            {
                int pct = Math.Clamp(opt.Percent, 1, 400);
                if (pct != 100)
                {
                    uint w = (uint)Math.Max(1, (int)Math.Round(srcW * pct / 100.0));
                    uint h = (uint)Math.Max(1, (int)Math.Round(srcH * pct / 100.0));
                    img.Resize(new MagickGeometry(w, h) { IgnoreAspectRatio = true });
                }
                break;
            }
            case ResizeMode.ByMaxDimension:
            {
                int maxDim = Math.Max(16, opt.MaxDimension);
                if (srcW > maxDim || srcH > maxDim)
                {
                    var geo = new MagickGeometry((uint)maxDim, (uint)maxDim)
                    {
                        Greater = true // Only shrink if larger than maxDim
                    };
                    img.Resize(geo);
                }
                break;
            }
            case ResizeMode.KeepOriginal:
            default:
                break;
        }

        if (opt.StripMetadata)
        {
            img.Strip();
        }
    }

    private static (byte[] Bytes, int UsedQuality) EncodeWithQualityOrTarget(
        MagickImage img,
        MagickFormat fmt,
        ResizeOptions opt,
        CancellationToken ct)
    {
        // Formats where quality slider does not meaningfully control lossy size (e.g. BMP)
        bool supportsLossyQuality = fmt is MagickFormat.Jpeg or MagickFormat.WebP or MagickFormat.Avif;

        if (!opt.UseTargetFileSize || !supportsLossyQuality)
        {
            uint q = (uint)Math.Clamp(opt.Quality, 1, 100);
            img.Quality = q;
            using var ms = new MemoryStream();
            img.Write(ms, fmt);
            return (ms.ToArray(), (int)q);
        }

        long targetBytes = Math.Max(10, opt.TargetFileSizeKB) * 1024L;

        // First try requested max quality (default 92)
        byte[]? bestBytes = null;
        int bestQuality = 10;

        int lo = 10;
        int hi = 95;

        // 6 binary-search iterations converge to within ~1-2 quality points very quickly
        for (int iter = 0; iter < 6; iter++)
        {
            ct.ThrowIfCancellationRequested();
            int mid = (lo + hi) / 2;
            img.Quality = (uint)mid;
            using var ms = new MemoryStream();
            img.Write(ms, fmt);
            byte[] data = ms.ToArray();

            if (data.Length <= targetBytes)
            {
                bestBytes = data;
                bestQuality = mid;
                lo = mid + 1; // Try higher quality
            }
            else
            {
                hi = mid - 1; // Need smaller file
            }
        }

        if (bestBytes is not null)
            return (bestBytes, bestQuality);

        // Even quality 10 exceeded target; return quality 10 result
        img.Quality = 10;
        using var fallbackMs = new MemoryStream();
        img.Write(fallbackMs, fmt);
        return (fallbackMs.ToArray(), 10);
    }

    public static Task<ResizeEstimateResult> EstimateSizeAsync(
        string sourcePath,
        ResizeOptions opt,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            long origBytes = new FileInfo(sourcePath).Length;
            using var img = new MagickImage(sourcePath);
            ApplyResizeTransform(img, opt);
            var fmt = ResolveMagickFormat(sourcePath, opt.Format);
            var (bytes, usedQ) = EncodeWithQualityOrTarget(img, fmt, opt, ct);

            return new ResizeEstimateResult
            {
                OriginalBytes = origBytes,
                EstimatedBytes = bytes.Length,
                OutputWidth = (int)img.Width,
                OutputHeight = (int)img.Height,
                UsedQuality = usedQ
            };
        }, ct);
    }

    public static Task<ResizeEstimateResult> ProcessSingleAsync(
        string sourcePath,
        string destinationPath,
        ResizeOptions opt,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            long origBytes = new FileInfo(sourcePath).Length;
            using var img = new MagickImage(sourcePath);
            ApplyResizeTransform(img, opt);
            var fmt = ResolveMagickFormat(sourcePath, opt.Format);
            var (bytes, usedQ) = EncodeWithQualityOrTarget(img, fmt, opt, ct);

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.WriteAllBytes(destinationPath, bytes);

            return new ResizeEstimateResult
            {
                OriginalBytes = origBytes,
                EstimatedBytes = bytes.Length,
                OutputWidth = (int)img.Width,
                OutputHeight = (int)img.Height,
                UsedQuality = usedQ
            };
        }, ct);
    }

    public static async Task<BatchProgressInfo> ProcessBatchAsync(
        IReadOnlyList<string> sourcePaths,
        string outputFolder,
        ResizeOptions opt,
        IProgress<BatchProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputFolder);
        int total = sourcePaths.Count;
        int completed = 0;
        long totalIn = 0;
        long totalOut = 0;

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(sourcePaths, parallelOpts, async (srcPath, token) =>
        {
            string baseName = Path.GetFileNameWithoutExtension(srcPath);
            string ext = GetTargetExtension(srcPath, opt.Format);
            string destPath = Path.Combine(outputFolder, baseName + ext);

            try
            {
                var res = await ProcessSingleAsync(srcPath, destPath, opt, token).ConfigureAwait(false);
                Interlocked.Add(ref totalIn, res.OriginalBytes);
                Interlocked.Add(ref totalOut, res.EstimatedBytes);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Skip unreadable/corrupt files in batch mode
            }

            int done = Interlocked.Increment(ref completed);
            progress?.Report(new BatchProgressInfo
            {
                Completed = done,
                Total = total,
                TotalOriginalBytes = Interlocked.Read(ref totalIn),
                TotalOutputBytes = Interlocked.Read(ref totalOut),
                CurrentFileName = Path.GetFileName(srcPath)
            });
        }).ConfigureAwait(false);

        return new BatchProgressInfo
        {
            Completed = completed,
            Total = total,
            TotalOriginalBytes = totalIn,
            TotalOutputBytes = totalOut,
            CurrentFileName = "완료"
        };
    }
}
