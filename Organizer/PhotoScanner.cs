using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using ImageMagick;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using Directory = System.IO.Directory;

namespace FlashView.Organizer;

/// <summary>
/// Recursive folder scanner ported 1:1 from reference-viewerapp/src-tauri/src/scanner.rs.
/// Collects EXIF date (fallback mtime), SHA-256, 8x8 average hash, and grayscale variance sharpness.
/// Skips decoding for HEIC/HEIF and video files (excluded from similarity matching).
/// </summary>
public static class PhotoScanner
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "heic", "heif", "webp", "bmp", "tif", "tiff", "gif"
    };

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mov", "m4v", "avi", "mkv", "webm", "3gp"
    };

    public static async Task<List<OrganizerItem>> ScanAsync(
        string sourceFolder,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceFolder))
            return [];

        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };

        var allFiles = await Task.Run(() =>
            Directory.EnumerateFiles(sourceFolder, "*", enumOpts).ToList(), ct).ConfigureAwait(false);

        int total = allFiles.Count;
        int counter = 0;
        progress?.Report(new ScanProgress(0, total));

        var bag = new ConcurrentBag<OrganizerItem>();
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(allFiles, parallelOpts, (filePath, token) =>
        {
            token.ThrowIfCancellationRequested();
            var item = ScanOne(filePath);
            if (item is not null)
                bag.Add(item);

            int done = Interlocked.Increment(ref counter);
            if (done % 25 == 0 || done == total)
            {
                progress?.Report(new ScanProgress(done, total));
            }
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var list = bag.ToList();
        // Sort deterministically by TakenAt, then by Path for identical SHA representative stability
        list.Sort((a, b) =>
        {
            int cmp = a.TakenAt.CompareTo(b.TakenAt);
            return cmp != 0 ? cmp : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    public static OrganizerItem? ScanOne(string filePath)
    {
        string ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        string kind;
        if (ImageExtensions.Contains(ext))
            kind = "image";
        else if (VideoExtensions.Contains(ext))
            kind = "video";
        else
            return null;

        FileInfo fi;
        try
        {
            fi = new FileInfo(filePath);
            if (!fi.Exists) return null;
        }
        catch
        {
            return null;
        }

        var (takenAt, dateSource) = TryReadExifDateTime(filePath) is { } exifDt
            ? (exifDt, "exif")
            : (fi.LastWriteTime, "mtime");

        // HEIC/HEIF and video files skip decoding (excluded from similarity comparison)
        (ulong? ahash, double sharpness) = (kind == "image" && ext != "heic" && ext != "heif")
            ? ComputeImageFeatures(filePath)
            : (null, 0.0);

        string sha256 = ComputeFileSha256(filePath);

        return new OrganizerItem
        {
            Path = fi.FullName,
            Name = fi.Name,
            Size = fi.Length,
            TakenAt = takenAt,
            DateSource = dateSource,
            Kind = kind,
            Sha256 = sha256,
            AHash = ahash,
            Sharpness = sharpness
        };
    }

    private static string ComputeFileSha256(string filePath)
    {
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 131072,
                FileOptions.SequentialScan);

            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexStringLower(hash);
        }
        catch
        {
            return "";
        }
    }

    private static DateTime? TryReadExifDateTime(string filePath)
    {
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(filePath);
            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();

            // 36867 DateTimeOriginal, 36868 DateTimeDigitized, 306 DateTime
            string?[] candidates =
            [
                subIfd?.GetString(ExifDirectoryBase.TagDateTimeOriginal),
                subIfd?.GetString(ExifDirectoryBase.TagDateTimeDigitized),
                ifd0?.GetString(ExifDirectoryBase.TagDateTime)
            ];

            string[] formats = ["yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss"];
            foreach (string? raw in candidates)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (DateTime.TryParseExact(raw.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                    return dt;
            }
        }
        catch
        {
            // Ignore files without readable EXIF container
        }
        return null;
    }

    /// <summary>
    /// Computes 8x8 average hash (Triangle filter -> grayscale -> >avg bits)
    /// and grayscale intensity variance (sharpness), matching scanner.rs image_features().
    /// </summary>
    public static (ulong? AHash, double Sharpness) ComputeImageFeatures(string filePath)
    {
        try
        {
            using var img = new MagickImage(filePath);

            // 1. 8x8 Average Hash
            ulong hash = 0;
            using (var small = img.Clone())
            {
                small.FilterType = FilterType.Triangle;
                small.Resize(new MagickGeometry(8, 8) { IgnoreAspectRatio = true });
                small.ColorSpace = ColorSpace.Gray;
                using var px = small.GetPixelsUnsafe();
                byte[]? rgb = px.ToByteArray(PixelMapping.RGB);
                if (rgb is null || rgb.Length < 64 * 3)
                    return (null, 0.0);

                Span<byte> luma64 = stackalloc byte[64];
                double sum64 = 0;
                for (int i = 0; i < 64; i++)
                {
                    byte g = rgb[i * 3];
                    luma64[i] = g;
                    sum64 += g;
                }

                double avg = sum64 / 64.0;
                for (int i = 0; i < 64; i++)
                {
                    hash = (hash << 1) | (luma64[i] > avg ? 1UL : 0UL);
                }
            }

            // 2. Grayscale Variance (Sharpness)
            img.ColorSpace = ColorSpace.Gray;
            using var grayPx = img.GetPixelsUnsafe();
            byte[]? grayRgb = grayPx.ToByteArray(PixelMapping.RGB);
            if (grayRgb is null || grayRgb.Length < 3)
                return (hash, 0.0);

            int n = grayRgb.Length / 3;
            double sum = 0;
            for (int i = 0; i < grayRgb.Length; i += 3)
                sum += grayRgb[i];
            double mean = sum / n;

            double varSum = 0;
            for (int i = 0; i < grayRgb.Length; i += 3)
            {
                double diff = grayRgb[i] - mean;
                varSum += diff * diff;
            }
            double variance = varSum / n;

            return (hash, variance);
        }
        catch
        {
            return (null, 0.0);
        }
    }
}
