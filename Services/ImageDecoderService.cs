using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FlashView.Models;
using ImageMagick;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace FlashView.Services;

public static class ImageDecoderService
{
    private static readonly HashSet<string> SkiaFastExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".ico"
    };

    private static readonly HashSet<string> AnimatedCapableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".webp"
    };

    public static DecodedImage DecodeFull(string filePath, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string ext = Path.GetExtension(filePath);

        ct.ThrowIfCancellationRequested();

        // 1. Check animated GIF / WebP
        if (AnimatedCapableExtensions.Contains(ext))
        {
            var animResult = TryDecodeAnimatedOrStatic(filePath, sw, ct);
            if (animResult is not null)
                return animResult;
        }

        // 2. Fast native Skia path for standard formats (blazing fast on Windows, macOS & Linux)
        if (SkiaFastExtensions.Contains(ext))
        {
            // Only fall back to Magick if JPEG has non-default EXIF orientation (2..8)
            bool needsExifOrient = ext is ".jpg" or ".jpeg" or ".jfif" && HasNonDefaultOrientation(filePath);
            if (!needsExifOrient)
            {
                try
                {
                    return DecodeWithSkia(filePath, sw);
                }
                catch
                {
                    // Fall through to Magick.NET
                }
            }
        }

        // 3. Universal Magick.NET Q8 path (HEIC, AVIF, JXL, RAW, PSD, TIFF, rotated JPEGs, etc.)
        ct.ThrowIfCancellationRequested();
        return DecodeWithMagick(filePath, sw, ct);
    }

    private static bool HasNonDefaultOrientation(string filePath)
    {
        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(filePath);
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int orient))
            {
                return orient is >= 2 and <= 8;
            }
        }
        catch
        {
            // Ignore malformed EXIF
        }
        return false;
    }

    private static DecodedImage DecodeWithSkia(string filePath, Stopwatch sw)
    {
        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            FileOptions.SequentialScan);

        var bmp = new Bitmap(fs);
        sw.Stop();
        int w = bmp.PixelSize.Width;
        int h = bmp.PixelSize.Height;

        return new DecodedImage
        {
            FullPath = filePath,
            Image = bmp,
            PixelWidth = w,
            PixelHeight = h,
            EstimatedMemoryBytes = (long)w * h * 4,
            DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
            DecoderUsed = "Skia (Native)"
        };
    }

    private static DecodedImage? TryDecodeAnimatedOrStatic(string filePath, Stopwatch sw, CancellationToken ct)
    {
        using var collection = new MagickImageCollection(filePath);
        ct.ThrowIfCancellationRequested();

        if (collection.Count == 0) return null;

        if (collection.Count == 1)
        {
            var img = collection[0];
            img.AutoOrient();
            var bmp = MagickToAvaloniaBitmap(img);
            sw.Stop();
            return new DecodedImage
            {
                FullPath = filePath,
                Image = bmp,
                PixelWidth = bmp.PixelSize.Width,
                PixelHeight = bmp.PixelSize.Height,
                EstimatedMemoryBytes = (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4,
                DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
                DecoderUsed = "Magick.NET Q8"
            };
        }

        collection.Coalesce();
        var frames = new List<AnimationFrame>(collection.Count);
        long totalBytes = 0;

        foreach (var frame in collection)
        {
            ct.ThrowIfCancellationRequested();
            var bmp = MagickToAvaloniaBitmap(frame);
            int delayMs = (int)(frame.AnimationDelay * 10);
            if (delayMs < 20) delayMs = 80;
            frames.Add(new AnimationFrame { Image = bmp, DelayMs = delayMs });
            totalBytes += (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4;
        }

        sw.Stop();
        var first = frames[0].Image;
        return new DecodedImage
        {
            FullPath = filePath,
            Image = first,
            PixelWidth = first.PixelSize.Width,
            PixelHeight = first.PixelSize.Height,
            EstimatedMemoryBytes = totalBytes,
            DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
            DecoderUsed = $"Magick.NET ({frames.Count} frames)",
            AnimationFrames = frames
        };
    }

    private static DecodedImage DecodeWithMagick(string filePath, Stopwatch sw, CancellationToken ct)
    {
        using var image = new MagickImage(filePath);
        ct.ThrowIfCancellationRequested();
        image.AutoOrient();

        var bmp = MagickToAvaloniaBitmap(image);
        sw.Stop();

        return new DecodedImage
        {
            FullPath = filePath,
            Image = bmp,
            PixelWidth = bmp.PixelSize.Width,
            PixelHeight = bmp.PixelSize.Height,
            EstimatedMemoryBytes = (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4,
            DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
            DecoderUsed = "Magick.NET Q8"
        };
    }

    private static WriteableBitmap MagickToAvaloniaBitmap(IMagickImage<byte> image)
    {
        int width = (int)image.Width;
        int height = (int)image.Height;

        using var pixels = image.GetPixelsUnsafe();
        byte[] bgra = pixels.ToByteArray(PixelMapping.BGRA)
                      ?? throw new InvalidOperationException("Failed to extract BGRA pixels.");

        var wb = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        using var fb = wb.Lock();
        int srcStride = width * 4;
        if (fb.RowBytes == srcStride)
        {
            Marshal.Copy(bgra, 0, fb.Address, bgra.Length);
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(bgra, y * srcStride, fb.Address + y * fb.RowBytes, srcStride);
            }
        }

        return wb;
    }

    public static Bitmap? DecodeThumbnail(string filePath, int targetWidth = 200, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return null;
        string ext = Path.GetExtension(filePath);

        if (SkiaFastExtensions.Contains(ext) || ext is ".webp" or ".gif")
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
                return Bitmap.DecodeToWidth(fs, targetWidth, BitmapInterpolationMode.LowQuality);
            }
            catch
            {
                // Fallback to Magick
            }
        }

        if (ct.IsCancellationRequested) return null;

        try
        {
            var settings = new MagickReadSettings
            {
                Width = (uint)targetWidth,
                Height = (uint)targetWidth
            };
            using var image = new MagickImage(filePath, settings);
            image.AutoOrient();
            image.Thumbnail((uint)targetWidth, (uint)targetWidth);
            return MagickToAvaloniaBitmap(image);
        }
        catch
        {
            return null;
        }
    }
}
