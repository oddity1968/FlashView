using System.Buffers;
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
    public static bool PreferFastRawEmbeddedPreview { get; set; } = true;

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

        // 1.5 Fast RAW embedded JPEG path (BandiView-style 20-50ms vs 2s+ full demosaic)
        if (PreferFastRawEmbeddedPreview && RawExtensions.Contains(ext))
        {
            var rawResult = TryDecodeFullRawEmbedded(filePath, sw);
            if (rawResult is not null)
                return rawResult;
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
        => GetExifOrientation(filePath) is >= 2 and <= 8;

    private static int GetExifOrientation(string filePath)
    {
        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(filePath);
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int orient))
                return orient;
        }
        catch
        {
            // Ignore malformed EXIF
        }
        return 1;
    }

    private static int GetExifOrientation(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var dirs = ImageMetadataReader.ReadMetadata(ms);
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int orient))
                return orient;
        }
        catch
        {
            // Ignore malformed EXIF
        }
        return 1;
    }

    private static OrientationType ToMagickOrientation(int exifOrient) => exifOrient switch
    {
        2 => OrientationType.TopRight,
        3 => OrientationType.BottomRight,
        4 => OrientationType.BottomLeft,
        5 => OrientationType.LeftTop,
        6 => OrientationType.RightTop,
        7 => OrientationType.RightBottom,
        8 => OrientationType.LeftBottom,
        _ => OrientationType.TopLeft
    };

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

        // Skia Bitmap.DecodeToWidth ignores EXIF Orientation; route rotated JPEGs/WebPs to Magick AutoOrient
        bool needsExifOrient = ext is ".jpg" or ".jpeg" or ".jfif" or ".webp" && HasNonDefaultOrientation(filePath);
        if (!needsExifOrient && (SkiaFastExtensions.Contains(ext) || ext is ".webp" or ".gif"))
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

        // Fast path for Camera RAW files: extract the largest embedded JPEG preview (20-50ms vs 2s+ full demosaic)
        if (RawExtensions.Contains(ext))
        {
            var rawPreview = TryDecodeRawEmbeddedPreview(filePath, targetWidth);
            if (rawPreview is not null)
                return rawPreview;
        }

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

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf", ".pef", ".srw"
    };

    /// <summary>
    /// Extracts the largest embedded JPEG preview from a Camera RAW container (ARW, CR2, CR3, NEF, DNG, RAF, etc.)
    /// and decodes it via Skia at targetWidth in ~20-50ms, avoiding full 30MP+ sensor demosaicing.
    /// </summary>
    public static Bitmap? TryDecodeRawEmbeddedPreview(string filePath, int targetWidth)
    {
        try
        {
            byte[]? jpegBytes = ExtractLargestEmbeddedJpeg(filePath);
            if (jpegBytes is not null)
            {
                int orient = GetExifOrientation(filePath);
                if (orient <= 1)
                    orient = GetExifOrientation(jpegBytes);

                if (orient is >= 2 and <= 8)
                {
                    var settings = new MagickReadSettings
                    {
                        Width = (uint)targetWidth,
                        Height = (uint)targetWidth
                    };
                    using var image = new MagickImage(jpegBytes, settings);
                    if (image.Orientation is OrientationType.Undefined or OrientationType.TopLeft)
                        image.Orientation = ToMagickOrientation(orient);
                    image.AutoOrient();
                    image.Thumbnail((uint)targetWidth, (uint)targetWidth);
                    return MagickToAvaloniaBitmap(image);
                }

                using var ms = new MemoryStream(jpegBytes, writable: false);
                return Bitmap.DecodeToWidth(ms, targetWidth, BitmapInterpolationMode.MediumQuality);
            }
        }
        catch
        {
            // Fall through to Magick.NET RAW decoder
        }
        return null;
    }

    public static DecodedImage? TryDecodeFullRawEmbedded(string filePath, Stopwatch? sw = null)
    {
        sw ??= Stopwatch.StartNew();
        try
        {
            byte[]? jpegBytes = ExtractLargestEmbeddedJpeg(filePath);
            if (jpegBytes is null) return null;

            int orient = GetExifOrientation(filePath);
            if (orient <= 1)
                orient = GetExifOrientation(jpegBytes);

            Bitmap bmp;
            string decoderName;
            if (orient is >= 2 and <= 8)
            {
                using var image = new MagickImage(jpegBytes);
                if (image.Orientation is OrientationType.Undefined or OrientationType.TopLeft)
                    image.Orientation = ToMagickOrientation(orient);
                image.AutoOrient();
                bmp = MagickToAvaloniaBitmap(image);
                decoderName = "RAW Embedded JPEG (AutoOrient)";
            }
            else
            {
                using var ms = new MemoryStream(jpegBytes, writable: false);
                bmp = new Bitmap(ms);
                decoderName = "RAW Embedded JPEG (Skia)";
            }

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
                DecoderUsed = decoderName
            };
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? ExtractLargestEmbeddedJpeg(string filePath)
    {
        byte[]? rented = null;
        try
        {
            using var fs = new FileStream(
                filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);

            int len = (int)Math.Min(fs.Length, 24L * 1024 * 1024); // Embedded previews reside within first 24MB
            if (len < 64 * 1024) return null;

            rented = ArrayPool<byte>.Shared.Rent(len);
            int readTotal = 0;
            while (readTotal < len)
            {
                int r = fs.Read(rented, readTotal, len - readTotal);
                if (r <= 0) break;
                readTotal += r;
            }

            ReadOnlySpan<byte> span = rented.AsSpan(0, readTotal);

            // Find the largest valid JPEG stream (SOI: FF D8 FF [E0/E1/DB/C0/C4]) via SIMD IndexOf(0xFF)
            int bestStart = -1;
            int bestLength = 0;
            int i = 0;
            while (i + 3 < readTotal)
            {
                int rel = span.Slice(i).IndexOf((byte)0xFF);
                if (rel < 0) break;
                i += rel;
                if (i + 3 >= readTotal) break;

                if (span[i + 1] == 0xD8 && span[i + 2] == 0xFF &&
                    (span[i + 3] is 0xE0 or 0xE1 or 0xDB or 0xC0 or 0xC4))
                {
                    int jpegLen = MeasureJpegLength(span, i);
                    if (jpegLen > bestLength)
                    {
                        bestLength = jpegLen;
                        bestStart = i;
                    }
                    if (jpegLen > 0)
                    {
                        i += jpegLen;
                        continue;
                    }
                }
                i++;
            }

            // Require at least 48KB so tiny 160x120 EXIF thumbnails don't replace real previews
            if (bestStart >= 0 && bestLength >= 48 * 1024)
            {
                return span.Slice(bestStart, bestLength).ToArray();
            }
        }
        catch { }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
        return null;
    }

    private static int MeasureJpegLength(ReadOnlySpan<byte> buf, int start)
    {
        int limit = buf.Length;
        int pos = start + 2;
        bool sawSos = false;

        while (pos + 1 < limit)
        {
            if (sawSos)
            {
                int rel = buf.Slice(pos).IndexOf((byte)0xFF);
                if (rel < 0) return 0;
                pos += rel;
                if (pos + 1 >= limit) return 0;
            }
            else if (buf[pos] != 0xFF)
            {
                return 0;
            }

            byte marker = buf[pos + 1];
            if (marker == 0xFF) { pos++; continue; }
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) { pos += 2; continue; } // byte-stuffed or RSTn
            if (marker == 0xD9) return (pos + 2) - start; // EOI!
            if (marker == 0xD8) return 0; // Unexpected nested SOI

            if (!sawSos)
            {
                if (pos + 3 >= limit) return 0;
                int segLen = (buf[pos + 2] << 8) | buf[pos + 3];
                if (segLen < 2) return 0;
                if (marker == 0xDA) sawSos = true; // Start of Scan: entropy-coded data follows until EOI
                pos += 2 + segLen;
            }
            else
            {
                pos += 2;
            }
        }
        return 0;
    }
}
