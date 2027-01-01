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
    public const int FastDisplayMaxDimension = 2560;

    public static bool PreferFastRawEmbeddedPreview { get; set; } = true;

    private static readonly HashSet<string> SkiaFastExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".ico"
    };

    private static readonly HashSet<string> AnimatedCapableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".webp"
    };

    public static DecodedImage DecodeFull(string filePath, CancellationToken ct = default, int maxDisplayDimension = 0)
    {
        var sw = Stopwatch.StartNew();
        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        ct.ThrowIfCancellationRequested();

        // 0. Archive (.zip / .cbz) direct in-memory decode
        if (ArchiveImageService.TryParseVirtualPath(filePath, out string archivePath, out string entryName))
        {
            return DecodeFullFromArchive(filePath, archivePath, entryName, sw, ct, maxDisplayDimension);
        }

        // 1. Check animated GIF / WebP
        if (AnimatedCapableExtensions.Contains(ext))
        {
            var animResult = TryDecodeAnimatedOrStatic(filePath, sw, ct);
            if (animResult is not null)
                return animResult;
        }

        // 1.5 Fast RAW embedded JPEG path (TIFF Seek 2-3MB + optional 2560px fast decode)
        if (PreferFastRawEmbeddedPreview && RawExtensions.Contains(ext))
        {
            var rawResult = TryDecodeFullRawEmbedded(filePath, sw, maxDisplayDimension);
            if (rawResult is not null)
                return rawResult;
        }

        // 2. Fast native Skia path for standard formats (blazing fast on Windows, macOS & Linux)
        if (SkiaFastExtensions.Contains(ext))
        {
            int orient = ext is ".jpg" or ".jpeg" or ".jfif" ? GetExifOrientation(filePath) : 1;
            try
            {
                return DecodeWithSkia(filePath, sw, orient, maxDisplayDimension);
            }
            catch
            {
                // Fall through to Magick.NET
            }
        }

        // 3. Universal Magick.NET Q8 path (HEIC, AVIF, JXL, RAW, PSD, TIFF, rotated JPEGs, etc.)
        ct.ThrowIfCancellationRequested();
        return DecodeWithMagick(filePath, sw, ct);
    }

    private static bool HasNonDefaultOrientation(string filePath)
        => GetExifOrientation(filePath) is >= 2 and <= 8;

    private const int ExifHeaderReadBytes = 128 * 1024;

    public static byte[]? ReadHeaderBuffer(string filePath, int maxBytes, out int bytesRead)
    {
        bytesRead = 0;
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 32768,
                FileOptions.SequentialScan);

            int len = (int)Math.Min(fs.Length, maxBytes);
            if (len <= 0) return null;

            byte[] buf = ArrayPool<byte>.Shared.Rent(len);
            int total = 0;
            while (total < len)
            {
                int r = fs.Read(buf, total, len - total);
                if (r <= 0) break;
                total += r;
            }
            bytesRead = total;
            return buf;
        }
        catch
        {
            return null;
        }
    }

    private static int GetJpegExifOrientationFast(ReadOnlySpan<byte> span)
    {
        // Walk JPEG markers directly from SOI (FF D8) to find APP1 ("Exif\0\0") without reading past SOS/EOF
        if (span.Length < 12 || span[0] != 0xFF || span[1] != 0xD8)
            return 0;

        int pos = 2;
        while (pos + 4 <= span.Length)
        {
            if (span[pos] != 0xFF) break;
            while (pos < span.Length && span[pos] == 0xFF) pos++;
            if (pos >= span.Length) break;

            byte marker = span[pos++];
            if (marker == 0xD9 || marker == 0xDA) break; // EOI or SOS
            if (marker == 0x00 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) continue;

            if (pos + 2 > span.Length) break;
            int segLen = (span[pos] << 8) | span[pos + 1];
            if (segLen < 2) break;

            int payloadStart = pos + 2;
            int payloadLen = segLen - 2;
            if (payloadStart + payloadLen > span.Length) break;

            // APP1 with "Exif\0\0"
            if (marker == 0xE1 && payloadLen >= 14 &&
                span[payloadStart] == (byte)'E' &&
                span[payloadStart + 1] == (byte)'x' &&
                span[payloadStart + 2] == (byte)'i' &&
                span[payloadStart + 3] == (byte)'f' &&
                span[payloadStart + 4] == 0 &&
                span[payloadStart + 5] == 0)
            {
                int orient = ReadTiffOrientation(span.Slice(payloadStart + 6, payloadLen - 6));
                if (orient is >= 1 and <= 8)
                    return orient;
            }

            pos += segLen;
        }
        return 0;
    }

    private static int ReadTiffOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) return 0;
        bool littleEndian;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I') littleEndian = true;
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M') littleEndian = false;
        else return 0;

        static ushort ReadU16(ReadOnlySpan<byte> s, int off, bool le) => le
            ? (ushort)(s[off] | (s[off + 1] << 8))
            : (ushort)((s[off] << 8) | s[off + 1]);

        static uint ReadU32(ReadOnlySpan<byte> s, int off, bool le) => le
            ? (uint)(s[off] | (s[off + 1] << 8) | (s[off + 2] << 16) | (s[off + 3] << 24))
            : (uint)((s[off] << 24) | (s[off + 1] << 16) | (s[off + 2] << 8) | s[off + 3]);

        if (ReadU16(tiff, 2, littleEndian) != 42) return 0;
        uint ifdOffset = ReadU32(tiff, 4, littleEndian);
        if (ifdOffset > int.MaxValue - 2 || (int)ifdOffset + 2 > tiff.Length) return 0;

        int off = (int)ifdOffset;
        int count = ReadU16(tiff, off, littleEndian);
        off += 2;
        for (int i = 0; i < count && off + 12 <= tiff.Length; i++, off += 12)
        {
            if (ReadU16(tiff, off, littleEndian) == 0x0112) // Orientation tag
            {
                int val = ReadU16(tiff, off + 8, littleEndian);
                if (val is >= 1 and <= 8)
                    return val;
            }
        }
        return 0;
    }

    private static int GetXmpOrientationFast(ReadOnlySpan<byte> span)
    {
        // Search for tiff:Orientation="6" or <tiff:Orientation>6</tiff:Orientation> inside XMP APP1
        ReadOnlySpan<byte> key = "tiff:Orientation"u8;
        int idx = span.IndexOf(key);
        if (idx < 0) return 0;

        int start = idx + key.Length;
        int end = Math.Min(span.Length, start + 16);
        for (int i = start; i < end; i++)
        {
            byte b = span[i];
            if (b is >= (byte)'1' and <= (byte)'8')
                return b - (byte)'0';
        }
        return 0;
    }

    private static int FromMagickOrientation(OrientationType o) => o switch
    {
        OrientationType.TopLeft => 1,
        OrientationType.TopRight => 2,
        OrientationType.BottomRight => 3,
        OrientationType.BottomLeft => 4,
        OrientationType.LeftTop => 5,
        OrientationType.RightTop => 6,
        OrientationType.RightBottom => 7,
        OrientationType.LeftBottom => 8,
        _ => 1
    };

    private static int GetExifOrientationFromBuffer(byte[] buffer, int length)
    {
        var span = buffer.AsSpan(0, length);
        int fastOrient = GetJpegExifOrientationFast(span);
        if (fastOrient is >= 2 and <= 8)
            return fastOrient;

        int xmpOrient = GetXmpOrientationFast(span);
        if (xmpOrient is >= 2 and <= 8)
            return xmpOrient;

        try
        {
            using var ms = new MemoryStream(buffer, 0, length, writable: false);
            var dirs = ImageMetadataReader.ReadMetadata(ms);
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int orient) && orient is >= 2 and <= 8)
                return orient;
        }
        catch
        {
            // Ignore malformed EXIF
        }
        return 1;
    }

    private static int GetExifOrientation(string filePath)
    {
        byte[]? buf = ReadHeaderBuffer(filePath, ExifHeaderReadBytes, out int read);
        if (buf is not null)
        {
            try
            {
                if (read > 0)
                {
                    var span = buf.AsSpan(0, read);
                    int fastOrient = GetJpegExifOrientationFast(span);
                    if (fastOrient is >= 2 and <= 8)
                        return fastOrient;

                    int xmpOrient = GetXmpOrientationFast(span);
                    if (xmpOrient is >= 2 and <= 8)
                        return xmpOrient;

                    // If JPEG APP1 Exif explicitly declared Orientation=1 and XMP has no rotation,
                    // avoid re-reading the multi-MB file on every normal landscape photo!
                    if (fastOrient == 1)
                        return 1;

                    int orient = GetExifOrientationFromBuffer(buf, read);
                    if (orient is >= 2 and <= 8)
                        return orient;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(filePath);
            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int orient) && orient is >= 2 and <= 8)
                return orient;
        }
        catch
        {
            // Ignore malformed EXIF
        }

        // Final lightweight header-only Ping via Magick.NET (covers XMP/IPTC/non-standard EXIF without decoding pixels)
        try
        {
            using var ping = new MagickImage();
            ping.Ping(filePath);
            int magickOrient = FromMagickOrientation(ping.Orientation);
            if (magickOrient is >= 2 and <= 8)
                return magickOrient;
        }
        catch
        {
            // Ignore
        }
        return 1;
    }

    private static byte[]? ExtractExifThumbnailFromHeader(ReadOnlySpan<byte> span)
    {
        // Search for an embedded JPEG thumbnail (IFD1) inside the EXIF header starting after SOI (offset 2)
        int limit = span.Length;
        int i = 2;
        while (i + 3 < limit)
        {
            int rel = span.Slice(i).IndexOf((byte)0xFF);
            if (rel < 0) break;
            i += rel;
            if (i + 3 >= limit) break;

            if (span[i + 1] == 0xD8 && span[i + 2] == 0xFF &&
                (span[i + 3] is 0xE0 or 0xE1 or 0xDB or 0xC0 or 0xC4))
            {
                int jpegLen = MeasureJpegLength(span, i);
                if (jpegLen >= 2 * 1024 && jpegLen <= 120 * 1024)
                {
                    return span.Slice(i, jpegLen).ToArray();
                }
                if (jpegLen > 0)
                {
                    i += jpegLen;
                    continue;
                }
            }
            i++;
        }
        return null;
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

    private static bool TryReadJpegDimensions(ReadOnlySpan<byte> span, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (span.Length < 12 || span[0] != 0xFF || span[1] != 0xD8)
            return false;

        int pos = 2;
        while (pos + 4 <= span.Length)
        {
            if (span[pos] != 0xFF) break;
            while (pos < span.Length && span[pos] == 0xFF) pos++;
            if (pos >= span.Length) break;

            byte marker = span[pos++];
            if (marker == 0xD9 || marker == 0xDA) break;
            if (marker == 0x00 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) continue;

            if (pos + 2 > span.Length) break;
            int segLen = (span[pos] << 8) | span[pos + 1];
            if (segLen < 2) break;

            // SOF0 / SOF1 / SOF2
            if (marker is 0xC0 or 0xC1 or 0xC2 && pos + 7 <= span.Length)
            {
                height = (span[pos + 3] << 8) | span[pos + 4];
                width = (span[pos + 5] << 8) | span[pos + 6];
                return width > 0 && height > 0;
            }

            pos += segLen;
        }
        return false;
    }

    private static DecodedImage DecodeWithSkia(string filePath, Stopwatch sw, int orient = 1, int maxDisplayDimension = 0)
    {
        int origW = 0, origH = 0;
        bool isDownsampled = false;
        int decodeWidth = 0;

        if (maxDisplayDimension > 0)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" or ".jfif")
            {
                byte[]? header = ReadHeaderBuffer(filePath, ExifHeaderReadBytes, out int read);
                if (header is not null)
                {
                    try
                    {
                        if (read > 0 && TryReadJpegDimensions(header.AsSpan(0, read), out origW, out origH) &&
                            Math.Max(origW, origH) > maxDisplayDimension)
                        {
                            decodeWidth = origW >= origH
                                ? maxDisplayDimension
                                : Math.Max(1, (int)Math.Round(maxDisplayDimension * (double)origW / origH));
                            isDownsampled = true;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(header);
                    }
                }
            }
        }

        using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            FileOptions.SequentialScan);

        Bitmap bmp = isDownsampled
            ? Bitmap.DecodeToWidth(fs, decodeWidth, BitmapInterpolationMode.MediumQuality)
            : new Bitmap(fs);

        string decoderName = "Skia (Native)";
        if (orient is >= 2 and <= 8)
        {
            var oriented = OrientBitmap(bmp, orient);
            bmp.Dispose();
            bmp = oriented;
            decoderName = "Skia (Native · AutoOrient)";
        }
        if (isDownsampled)
            decoderName += " · Fast";

        sw.Stop();
        int w = bmp.PixelSize.Width;
        int h = bmp.PixelSize.Height;
        bool swapped = orient is >= 5 and <= 8;
        int finalOrigW = isDownsampled ? (swapped ? origH : origW) : w;
        int finalOrigH = isDownsampled ? (swapped ? origW : origH) : h;

        return new DecodedImage
        {
            FullPath = filePath,
            Image = bmp,
            PixelWidth = w,
            PixelHeight = h,
            OriginalPixelWidth = finalOrigW,
            OriginalPixelHeight = finalOrigH,
            IsDownsampledPreview = isDownsampled,
            EstimatedMemoryBytes = (long)w * h * 4,
            DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
            DecoderUsed = decoderName
        };
    }

    private static unsafe WriteableBitmap OrientBitmap(Bitmap src, int orient)
    {
        int w = src.PixelSize.Width;
        int h = src.PixelSize.Height;
        int srcStride = w * 4;
        int byteCount = srcStride * h;
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            fixed (byte* pSrcBytes = srcBuf)
            {
                src.CopyPixels(new PixelRect(0, 0, w, h), (IntPtr)pSrcBytes, byteCount, srcStride);
                bool swapDims = orient is >= 5 and <= 8;
                int dstW = swapDims ? h : w;
                int dstH = swapDims ? w : h;

                var wb = new WriteableBitmap(
                    new PixelSize(dstW, dstH),
                    src.Dpi,
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    AlphaFormat.Premul);

                using var fb = wb.Lock();
                uint* s = (uint*)pSrcBytes;
                uint* d = (uint*)fb.Address;
                int dstStridePixels = fb.RowBytes / 4;

                switch (orient)
                {
                    case 2: // Flip Horizontal
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            uint* dRow = d + y * dstStridePixels;
                            for (int x = 0; x < w; x++) dRow[w - 1 - x] = sRow[x];
                        }
                        break;
                    case 3: // Rotate 180
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            uint* dRow = d + (h - 1 - y) * dstStridePixels;
                            for (int x = 0; x < w; x++) dRow[w - 1 - x] = sRow[x];
                        }
                        break;
                    case 4: // Flip Vertical
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            uint* dRow = d + (h - 1 - y) * dstStridePixels;
                            Buffer.MemoryCopy(sRow, dRow, (long)dstStridePixels * 4, (long)w * 4);
                        }
                        break;
                    case 5: // Transpose
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            for (int x = 0; x < w; x++) d[x * dstStridePixels + y] = sRow[x];
                        }
                        break;
                    case 6: // Rotate 90 CW
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            int dx = h - 1 - y;
                            for (int x = 0; x < w; x++) d[x * dstStridePixels + dx] = sRow[x];
                        }
                        break;
                    case 7: // Transverse
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            int dx = h - 1 - y;
                            for (int x = 0; x < w; x++) d[(w - 1 - x) * dstStridePixels + dx] = sRow[x];
                        }
                        break;
                    case 8: // Rotate 270 CW (90 CCW)
                        for (int y = 0; y < h; y++)
                        {
                            uint* sRow = s + y * w;
                            for (int x = 0; x < w; x++) d[(w - 1 - x) * dstStridePixels + y] = sRow[x];
                        }
                        break;
                    default:
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(s + y * w, d + y * dstStridePixels, (long)dstStridePixels * 4, (long)w * 4);
                        break;
                }

                return wb;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
        }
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

    private static DecodedImage DecodeFullFromArchive(string virtualPath, string archivePath, string entryName, Stopwatch sw, CancellationToken ct, int maxDisplayDimension = 0)
    {
        byte[] bytes = ArchiveImageService.ReadEntryBytes(archivePath, entryName)
                       ?? throw new FileNotFoundException($"압축 파일에서 이미지를 읽을 수 없습니다: {entryName}");
        ct.ThrowIfCancellationRequested();

        string ext = Path.GetExtension(entryName).ToLowerInvariant();

        if (AnimatedCapableExtensions.Contains(ext))
        {
            using var collection = new MagickImageCollection(bytes);
            ct.ThrowIfCancellationRequested();
            if (collection.Count == 1)
            {
                var img = collection[0];
                img.AutoOrient();
                var bmp = MagickToAvaloniaBitmap(img);
                sw.Stop();
                return new DecodedImage
                {
                    FullPath = virtualPath,
                    Image = bmp,
                    PixelWidth = bmp.PixelSize.Width,
                    PixelHeight = bmp.PixelSize.Height,
                    EstimatedMemoryBytes = (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4,
                    DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
                    DecoderUsed = "Magick.NET (ZIP)"
                };
            }
            if (collection.Count > 1)
            {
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
                    FullPath = virtualPath,
                    Image = first,
                    PixelWidth = first.PixelSize.Width,
                    PixelHeight = first.PixelSize.Height,
                    EstimatedMemoryBytes = totalBytes,
                    DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
                    DecoderUsed = $"Magick.NET (ZIP · {frames.Count} frames)",
                    AnimationFrames = frames
                };
            }
        }

        if (SkiaFastExtensions.Contains(ext))
        {
            int orient = ext is ".jpg" or ".jpeg" or ".jfif"
                ? GetExifOrientationFromBuffer(bytes, Math.Min(bytes.Length, ExifHeaderReadBytes))
                : 1;
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                bool isDownsampled = false;
                int origW = 0, origH = 0;
                Bitmap bmp;
                if (maxDisplayDimension > 0 && ext is ".jpg" or ".jpeg" or ".jfif" &&
                    TryReadJpegDimensions(bytes.AsSpan(0, Math.Min(bytes.Length, ExifHeaderReadBytes)), out origW, out origH) &&
                    Math.Max(origW, origH) > maxDisplayDimension)
                {
                    int decodeWidth = origW >= origH
                        ? maxDisplayDimension
                        : Math.Max(1, (int)Math.Round(maxDisplayDimension * (double)origW / origH));
                    bmp = Bitmap.DecodeToWidth(ms, decodeWidth, BitmapInterpolationMode.MediumQuality);
                    isDownsampled = true;
                }
                else
                {
                    bmp = new Bitmap(ms);
                }
                string decoderName = "Skia (ZIP)";
                if (orient is >= 2 and <= 8)
                {
                    var oriented = OrientBitmap(bmp, orient);
                    bmp.Dispose();
                    bmp = oriented;
                    decoderName = "Skia (ZIP · AutoOrient)";
                }
                if (isDownsampled)
                    decoderName += " · Fast";
                sw.Stop();
                int w = bmp.PixelSize.Width;
                int h = bmp.PixelSize.Height;
                bool swapped = orient is >= 5 and <= 8;
                return new DecodedImage
                {
                    FullPath = virtualPath,
                    Image = bmp,
                    PixelWidth = w,
                    PixelHeight = h,
                    OriginalPixelWidth = isDownsampled ? (swapped ? origH : origW) : w,
                    OriginalPixelHeight = isDownsampled ? (swapped ? origW : origH) : h,
                    IsDownsampledPreview = isDownsampled,
                    EstimatedMemoryBytes = (long)w * h * 4,
                    DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
                    DecoderUsed = decoderName
                };
            }
            catch
            {
                // Fall through to Magick.NET
            }
        }

        ct.ThrowIfCancellationRequested();
        using var magick = new MagickImage(bytes);
        magick.AutoOrient();
        var mbmp = MagickToAvaloniaBitmap(magick);
        sw.Stop();
        return new DecodedImage
        {
            FullPath = virtualPath,
            Image = mbmp,
            PixelWidth = mbmp.PixelSize.Width,
            PixelHeight = mbmp.PixelSize.Height,
            EstimatedMemoryBytes = (long)mbmp.PixelSize.Width * mbmp.PixelSize.Height * 4,
            DecodeTimeMs = sw.Elapsed.TotalMilliseconds,
            DecoderUsed = "Magick.NET (ZIP)"
        };
    }

    private static Bitmap? DecodeThumbnailFromArchive(string archivePath, string entryName, int targetWidth, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return null;
        byte[]? bytes = ArchiveImageService.ReadEntryBytes(archivePath, entryName);
        if (bytes is null || bytes.Length == 0 || ct.IsCancellationRequested) return null;

        string ext = Path.GetExtension(entryName).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".jfif")
        {
            int headerLen = Math.Min(bytes.Length, ExifHeaderReadBytes);
            int orient = GetExifOrientationFromBuffer(bytes, headerLen);
            if (targetWidth <= 180)
            {
                byte[]? exifThumb = ExtractExifThumbnailFromHeader(bytes.AsSpan(0, headerLen));
                if (exifThumb is not null)
                {
                    try
                    {
                        using var tms = new MemoryStream(exifThumb, writable: false);
                        var tBmp = Bitmap.DecodeToWidth(tms, targetWidth, BitmapInterpolationMode.LowQuality);
                        bool mainSwaps = orient is >= 5 and <= 8;
                        bool thumbAlreadyPortrait = tBmp.PixelSize.Height > tBmp.PixelSize.Width;
                        if (orient is >= 2 and <= 8 && !(mainSwaps && thumbAlreadyPortrait))
                        {
                            var oriented = OrientBitmap(tBmp, orient);
                            tBmp.Dispose();
                            return oriented;
                        }
                        return tBmp;
                    }
                    catch { }
                }
            }

            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = Bitmap.DecodeToWidth(ms, targetWidth, BitmapInterpolationMode.LowQuality);
                if (orient is >= 2 and <= 8)
                {
                    var oriented = OrientBitmap(bmp, orient);
                    bmp.Dispose();
                    return oriented;
                }
                return bmp;
            }
            catch { }
        }
        else if (SkiaFastExtensions.Contains(ext) || ext is ".webp" or ".gif")
        {
            try
            {
                int orient = ext is ".webp" ? GetExifOrientationFromBuffer(bytes, Math.Min(bytes.Length, ExifHeaderReadBytes)) : 1;
                using var ms = new MemoryStream(bytes, writable: false);
                var bmp = Bitmap.DecodeToWidth(ms, targetWidth, BitmapInterpolationMode.LowQuality);
                if (orient is >= 2 and <= 8)
                {
                    var oriented = OrientBitmap(bmp, orient);
                    bmp.Dispose();
                    return oriented;
                }
                return bmp;
            }
            catch { }
        }

        try
        {
            var settings = new MagickReadSettings
            {
                Width = (uint)targetWidth,
                Height = (uint)targetWidth
            };
            using var image = new MagickImage(bytes, settings);
            image.AutoOrient();
            image.Thumbnail((uint)targetWidth, (uint)targetWidth);
            return MagickToAvaloniaBitmap(image);
        }
        catch
        {
            return null;
        }
    }

    public static Bitmap? DecodeThumbnail(string filePath, int targetWidth = 200, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return null;

        if (ArchiveImageService.TryParseVirtualPath(filePath, out string archivePath, out string entryName))
            return DecodeThumbnailFromArchive(archivePath, entryName, targetWidth, ct);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        // Super-fast JPEG filmstrip path: read 128KB header ONCE for both EXIF orientation & embedded IFD1 thumbnail
        if (ext is ".jpg" or ".jpeg" or ".jfif")
        {
            int orient = 1;
            byte[]? header = ReadHeaderBuffer(filePath, ExifHeaderReadBytes, out int read);
            if (header is not null)
            {
                try
                {
                    if (read > 0)
                    {
                        orient = GetExifOrientationFromBuffer(header, read);
                        if (targetWidth <= 180)
                        {
                            byte[]? exifThumb = ExtractExifThumbnailFromHeader(header.AsSpan(0, read));
                            if (exifThumb is not null)
                            {
                                try
                                {
                                    using var ms = new MemoryStream(exifThumb, writable: false);
                                    var tBmp = Bitmap.DecodeToWidth(ms, targetWidth, BitmapInterpolationMode.LowQuality);
                                    bool mainSwaps = orient is >= 5 and <= 8;
                                    bool thumbAlreadyPortrait = tBmp.PixelSize.Height > tBmp.PixelSize.Width;
                                    if (orient is >= 2 and <= 8 && !(mainSwaps && thumbAlreadyPortrait))
                                    {
                                        var oriented = OrientBitmap(tBmp, orient);
                                        tBmp.Dispose();
                                        return oriented;
                                    }
                                    return tBmp;
                                }
                                catch
                                {
                                    // Fallback to full JPEG decode below
                                }
                            }
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(header);
                }
            }

            if (ct.IsCancellationRequested) return null;
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
                var bmp = Bitmap.DecodeToWidth(fs, targetWidth, BitmapInterpolationMode.LowQuality);
                if (orient is >= 2 and <= 8)
                {
                    var oriented = OrientBitmap(bmp, orient);
                    bmp.Dispose();
                    return oriented;
                }
                return bmp;
            }
            catch
            {
                // Fallback to Magick
            }
        }
        else if (SkiaFastExtensions.Contains(ext) || ext is ".webp" or ".gif")
        {
            try
            {
                int orient = ext is ".webp" ? GetExifOrientation(filePath) : 1;
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
                var bmp = Bitmap.DecodeToWidth(fs, targetWidth, BitmapInterpolationMode.LowQuality);
                if (orient is >= 2 and <= 8)
                {
                    var oriented = OrientBitmap(bmp, orient);
                    bmp.Dispose();
                    return oriented;
                }
                return bmp;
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

                using var ms = new MemoryStream(jpegBytes, writable: false);
                var bmp = Bitmap.DecodeToWidth(ms, targetWidth, BitmapInterpolationMode.MediumQuality);
                if (orient is >= 2 and <= 8)
                {
                    var oriented = OrientBitmap(bmp, orient);
                    bmp.Dispose();
                    return oriented;
                }
                return bmp;
            }
        }
        catch
        {
            // Fall through to Magick.NET RAW decoder
        }
        return null;
    }

    public static DecodedImage? TryDecodeFullRawEmbedded(string filePath, Stopwatch? sw = null, int maxDisplayDimension = 0)
    {
        sw ??= Stopwatch.StartNew();
        try
        {
            byte[]? jpegBytes = ExtractLargestEmbeddedJpeg(filePath);
            if (jpegBytes is null) return null;

            int orient = GetExifOrientation(filePath);
            if (orient <= 1)
                orient = GetExifOrientation(jpegBytes);

            int origW = 0, origH = 0;
            bool isDownsampled = false;
            Bitmap bmp;

            using var ms = new MemoryStream(jpegBytes, writable: false);
            if (maxDisplayDimension > 0 &&
                TryReadJpegDimensions(jpegBytes.AsSpan(0, Math.Min(jpegBytes.Length, ExifHeaderReadBytes)), out origW, out origH) &&
                Math.Max(origW, origH) > maxDisplayDimension)
            {
                int decodeWidth = origW >= origH
                    ? maxDisplayDimension
                    : Math.Max(1, (int)Math.Round(maxDisplayDimension * (double)origW / origH));
                bmp = Bitmap.DecodeToWidth(ms, decodeWidth, BitmapInterpolationMode.MediumQuality);
                isDownsampled = true;
            }
            else
            {
                bmp = new Bitmap(ms);
            }

            string decoderName = "RAW Embedded JPEG (Skia)";
            if (orient is >= 2 and <= 8)
            {
                var oriented = OrientBitmap(bmp, orient);
                bmp.Dispose();
                bmp = oriented;
                decoderName = "RAW Embedded JPEG (Skia · AutoOrient)";
            }
            if (isDownsampled)
                decoderName += " · Fast";

            sw.Stop();
            int w = bmp.PixelSize.Width;
            int h = bmp.PixelSize.Height;
            bool swapped = orient is >= 5 and <= 8;
            return new DecodedImage
            {
                FullPath = filePath,
                Image = bmp,
                PixelWidth = w,
                PixelHeight = h,
                OriginalPixelWidth = isDownsampled ? (swapped ? origH : origW) : w,
                OriginalPixelHeight = isDownsampled ? (swapped ? origW : origH) : h,
                IsDownsampledPreview = isDownsampled,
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

    private static byte[]? TryExtractEmbeddedJpegViaTiffOffsets(FileStream fs)
    {
        const int headerCap = 256 * 1024;
        int headerLen = (int)Math.Min(fs.Length, headerCap);
        if (headerLen < 64) return null;

        byte[] headerBuf = ArrayPool<byte>.Shared.Rent(headerLen);
        try
        {
            fs.Position = 0;
            int read = 0;
            while (read < headerLen)
            {
                int r = fs.Read(headerBuf, read, headerLen - read);
                if (r <= 0) break;
                read += r;
            }
            if (read < 16) return null;

            ReadOnlySpan<byte> tiff = headerBuf.AsSpan(0, read);
            bool le;
            if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I') le = true;
            else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M') le = false;
            else return null;

            static ushort U16(ReadOnlySpan<byte> s, int o, bool l) => l
                ? (ushort)(s[o] | (s[o + 1] << 8))
                : (ushort)((s[o] << 8) | s[o + 1]);
            static uint U32(ReadOnlySpan<byte> s, int o, bool l) => l
                ? (uint)(s[o] | (s[o + 1] << 8) | (s[o + 2] << 16) | (s[o + 3] << 24))
                : (uint)((s[o] << 24) | (s[o + 1] << 16) | (s[o + 2] << 8) | s[o + 3]);

            if (U16(tiff, 2, le) != 42) return null;
            uint firstIfd = U32(tiff, 4, le);
            if (firstIfd == 0 || firstIfd + 2 > (uint)read) return null;

            var candidates = new List<(long Offset, int Length)>(4);
            var queue = new Queue<uint>();
            var visited = new HashSet<uint>();
            queue.Enqueue(firstIfd);

            while (queue.Count > 0 && visited.Count < 12)
            {
                uint ifd = queue.Dequeue();
                if (!visited.Add(ifd) || ifd + 2 > (uint)read) continue;

                int off = (int)ifd;
                int count = U16(tiff, off, le);
                off += 2;
                if (count <= 0 || off + count * 12 > read) continue;

                long jpgOff = 0, jpgLen = 0;
                long stripOff = 0, stripLen = 0;
                uint compression = 0;

                for (int i = 0; i < count; i++, off += 12)
                {
                    ushort tag = U16(tiff, off, le);
                    ushort type = U16(tiff, off + 2, le);
                    uint valCount = U32(tiff, off + 4, le);
                    uint valOrOff = U32(tiff, off + 8, le);

                    if (tag == 0x0103) compression = U16(tiff, off + 8, le); // Compression
                    else if (tag == 0x0201) jpgOff = valOrOff; // JPEGInterchangeFormat
                    else if (tag == 0x0202) jpgLen = valOrOff; // JPEGInterchangeFormatLength
                    else if (tag == 0x0111 && valCount == 1) stripOff = valOrOff; // StripOffsets
                    else if (tag == 0x0117 && valCount == 1) stripLen = valOrOff; // StripByteCounts
                    else if (tag == 0x014A && valCount >= 1) // SubIFDs
                    {
                        if (valCount == 1)
                        {
                            queue.Enqueue(valOrOff);
                        }
                        else if (type == 4 && valOrOff + valCount * 4 <= (uint)read)
                        {
                            for (int k = 0; k < Math.Min(valCount, 8); k++)
                                queue.Enqueue(U32(tiff, (int)valOrOff + k * 4, le));
                        }
                    }
                }

                if (jpgLen >= 48 * 1024 && jpgLen <= 24L * 1024 * 1024 &&
                    jpgOff > 0 && jpgOff + jpgLen <= fs.Length)
                {
                    candidates.Add((jpgOff, (int)jpgLen));
                }
                if ((compression is 0 or 6 or 7) &&
                    stripLen >= 48 * 1024 && stripLen <= 24L * 1024 * 1024 &&
                    stripOff > 0 && stripOff + stripLen <= fs.Length)
                {
                    candidates.Add((stripOff, (int)stripLen));
                }

                if (off + 4 <= read)
                {
                    uint nextIfd = U32(tiff, off, le);
                    if (nextIfd > 0 && nextIfd < (uint)read)
                        queue.Enqueue(nextIfd);
                }
            }

            if (candidates.Count > 0)
            {
                candidates.Sort((a, b) => b.Length.CompareTo(a.Length));
                Span<byte> sig = stackalloc byte[3];
                foreach (var cand in candidates)
                {
                    fs.Seek(cand.Offset, SeekOrigin.Begin);
                    int sigRead = fs.Read(sig);
                    if (sigRead == 3 && sig[0] == 0xFF && sig[1] == 0xD8 && sig[2] == 0xFF)
                    {
                        byte[] outBytes = new byte[cand.Length];
                        outBytes[0] = sig[0];
                        outBytes[1] = sig[1];
                        outBytes[2] = sig[2];
                        int got = 3;
                        while (got < cand.Length)
                        {
                            int r = fs.Read(outBytes, got, cand.Length - got);
                            if (r <= 0) break;
                            got += r;
                        }
                        if (got == cand.Length)
                            return outBytes;
                    }
                }
            }
        }
        catch
        {
            // Fall through to SIMD scan
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headerBuf);
        }
        return null;
    }

    public static byte[]? ExtractLargestEmbeddedJpeg(string filePath)
    {
        byte[]? rented = null;
        try
        {
            using var fs = new FileStream(
                filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);

            // Fast path: seek directly to TIFF JPEG preview offset (reads only 2-3MB instead of 24MB!)
            var seekResult = TryExtractEmbeddedJpegViaTiffOffsets(fs);
            if (seekResult is not null)
                return seekResult;

            fs.Position = 0;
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
