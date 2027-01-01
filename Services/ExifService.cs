using System.IO;
using FlashView.Models;
using ImageMagick;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace FlashView.Services;

public static class ExifService
{
    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf", ".pef", ".srw"
    };

    private static bool HasShootingExif(IReadOnlyList<MetadataExtractor.Directory>? dirs)
    {
        if (dirs is null) return false;
        foreach (var sub in dirs.OfType<ExifSubIfdDirectory>())
        {
            if (sub.ContainsTag(ExifDirectoryBase.TagExposureTime) ||
                sub.ContainsTag(ExifDirectoryBase.TagFNumber) ||
                sub.ContainsTag(ExifDirectoryBase.TagIsoEquivalent) ||
                sub.ContainsTag(ExifDirectoryBase.TagFocalLength) ||
                sub.ContainsTag(ExifDirectoryBase.TagLensModel) ||
                sub.ContainsTag(ExifDirectoryBase.TagDateTimeOriginal))
                return true;
        }
        return false;
    }

    private static string? GetFromSubIfds(IReadOnlyList<MetadataExtractor.Directory> dirs, int tag)
    {
        foreach (var sub in dirs.OfType<ExifSubIfdDirectory>())
        {
            string? val = sub.GetDescription(tag);
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return null;
    }

    private static string? GetFromIfd0s(IReadOnlyList<MetadataExtractor.Directory> dirs, int tag)
    {
        foreach (var ifd0 in dirs.OfType<ExifIfd0Directory>())
        {
            string? val = ifd0.GetDescription(tag);
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return null;
    }

    public static Task<ExifInfo> ExtractAsync(ImageEntry entry, DecodedImage? decoded, CancellationToken ct = default)
    {
        return Task.Run(() => Extract(entry, decoded, ct), ct);
    }

    private static ExifInfo Extract(ImageEntry entry, DecodedImage? decoded, CancellationToken ct)
    {
        var info = new ExifInfo();

        info.BasicRows.Add(new ExifRow { Label = "파일명", Value = entry.FileName });
        if (decoded is not null)
        {
            int ow = decoded.DisplayOriginalWidth;
            int oh = decoded.DisplayOriginalHeight;
            double mp = (ow * (double)oh) / 1_000_000.0;
            info.BasicRows.Add(new ExifRow { Label = "해상도", Value = $"{ow} × {oh} ({mp:F1} MP)" });
            info.BasicRows.Add(new ExifRow { Label = "디코딩 속도", Value = $"{decoded.DecodeTimeMs:F1} ms ({decoded.DecoderUsed})" });
        }
        info.BasicRows.Add(new ExifRow { Label = "파일 크기", Value = FormatFileSize(entry.FileSize) });
        info.BasicRows.Add(new ExifRow { Label = "형식", Value = entry.Extension });
        info.BasicRows.Add(new ExifRow { Label = "수정 날짜", Value = entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") });
        if (entry.IsArchiveEntry)
            info.BasicRows.Add(new ExifRow { Label = "압축 파일", Value = Path.GetFileName(entry.ArchivePath ?? entry.FullPath) });
        else
            info.BasicRows.Add(new ExifRow { Label = "폴더", Value = Path.GetDirectoryName(entry.FullPath) ?? "" });

        if (ct.IsCancellationRequested) return info;

        try
        {
            IReadOnlyList<MetadataExtractor.Directory>? directories = null;
            if (entry.IsArchiveEntry && ArchiveImageService.TryParseVirtualPath(entry.FullPath, out string archPath, out string entName))
            {
                byte[]? bytes = ArchiveImageService.ReadEntryBytes(archPath, entName);
                if (bytes is not null && bytes.Length > 0)
                {
                    using var ms = new MemoryStream(bytes, writable: false);
                    directories = ImageMetadataReader.ReadMetadata(ms);
                }
                else
                {
                    return info;
                }
            }
            else
            {
                byte[]? header = ImageDecoderService.ReadHeaderBuffer(entry.FullPath, 128 * 1024, out int read);
                if (header is not null)
                {
                    try
                    {
                        if (read > 0)
                        {
                            using var ms = new MemoryStream(header, 0, read, writable: false);
                            directories = ImageMetadataReader.ReadMetadata(ms);
                        }
                    }
                    catch
                    {
                        directories = null;
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(header);
                    }
                }

                if (!HasShootingExif(directories))
                {
                    try
                    {
                        directories = ImageMetadataReader.ReadMetadata(entry.FullPath);
                    }
                    catch
                    {
                        // Keep whatever header directories we already read
                    }
                }

                // Fallback for RAW files whose shooting EXIF is only accessible inside the embedded JPEG preview
                if (!HasShootingExif(directories) && RawExtensions.Contains(Path.GetExtension(entry.FullPath)))
                {
                    try
                    {
                        byte[]? embeddedJpeg = ImageDecoderService.ExtractLargestEmbeddedJpeg(entry.FullPath);
                        if (embeddedJpeg is not null && embeddedJpeg.Length > 0)
                        {
                            using var ms = new MemoryStream(embeddedJpeg, writable: false);
                            var embeddedDirs = ImageMetadataReader.ReadMetadata(ms);
                            if (directories is null)
                                directories = embeddedDirs;
                            else
                                directories = directories.Concat(embeddedDirs).ToList();
                        }
                    }
                    catch
                    {
                        // Ignore embedded JPEG EXIF errors
                    }
                }
            }

            if (directories is null || directories.Count == 0)
                return info;

            string? dateOriginal = GetFromSubIfds(directories, ExifDirectoryBase.TagDateTimeOriginal)
                                   ?? GetFromSubIfds(directories, ExifDirectoryBase.TagDateTimeDigitized)
                                   ?? GetFromIfd0s(directories, ExifDirectoryBase.TagDateTime);
            string? lens = GetFromSubIfds(directories, ExifDirectoryBase.TagLensModel)
                           ?? GetFromSubIfds(directories, ExifDirectoryBase.TagLensSpecification);

            AddIfNotEmpty(info.CameraRows, "제조사", GetFromIfd0s(directories, ExifDirectoryBase.TagMake));
            AddIfNotEmpty(info.CameraRows, "카메라", GetFromIfd0s(directories, ExifDirectoryBase.TagModel));
            AddIfNotEmpty(info.CameraRows, "렌즈", lens);
            AddIfNotEmpty(info.CameraRows, "초점 거리", GetFromSubIfds(directories, ExifDirectoryBase.TagFocalLength));
            AddIfNotEmpty(info.CameraRows, "조리개", GetFromSubIfds(directories, ExifDirectoryBase.TagFNumber));
            AddIfNotEmpty(info.CameraRows, "셔터 속도", GetFromSubIfds(directories, ExifDirectoryBase.TagExposureTime));
            AddIfNotEmpty(info.CameraRows, "ISO", GetFromSubIfds(directories, ExifDirectoryBase.TagIsoEquivalent));
            AddIfNotEmpty(info.CameraRows, "노출 보정", GetFromSubIfds(directories, ExifDirectoryBase.TagExposureBias));
            AddIfNotEmpty(info.CameraRows, "촬영 일시", dateOriginal);

            AddIfNotEmpty(info.ExtraRows, "화이트 밸런스", GetFromSubIfds(directories, ExifDirectoryBase.TagWhiteBalanceMode));
            AddIfNotEmpty(info.ExtraRows, "측광 모드", GetFromSubIfds(directories, ExifDirectoryBase.TagMeteringMode));
            AddIfNotEmpty(info.ExtraRows, "플래시", GetFromSubIfds(directories, ExifDirectoryBase.TagFlash));
            AddIfNotEmpty(info.ExtraRows, "색 공간", GetFromSubIfds(directories, ExifDirectoryBase.TagColorSpace));
            AddIfNotEmpty(info.ExtraRows, "소프트웨어", GetFromIfd0s(directories, ExifDirectoryBase.TagSoftware));

            var loc = directories.OfType<GpsDirectory>()
                .Select(g => g.GetGeoLocation())
                .FirstOrDefault(l => l is not null && !l.IsZero);
            if (loc is not null)
            {
                info.ExtraRows.Add(new ExifRow
                {
                    Label = "GPS 좌표",
                    Value = $"{loc.Latitude:F5}, {loc.Longitude:F5}"
                });
            }
        }
        catch
        {
            // Some formats (BMP, TGA, etc.) do not contain EXIF metadata
        }

        // Final fallback via MagickImage.Ping().GetExifProfile() for Sony A7M4 v5.01 ARW etc.
        if (info.CameraRows.Count <= 2 && !entry.IsArchiveEntry)
        {
            try
            {
                using var ping = new MagickImage();
                ping.Ping(entry.FullPath);
                var profile = ping.GetExifProfile();
                if (profile is not null)
                {
                    void AddMagickString(List<ExifRow> list, string label, ExifTag<string> tag)
                    {
                        if (list.Any(r => r.Label == label)) return;
                        var v = profile.GetValue(tag)?.Value;
                        AddIfNotEmpty(list, label, v);
                    }
                    void AddMagickRational(List<ExifRow> list, string label, ExifTag<ImageMagick.Rational> tag, Func<ImageMagick.Rational, string> fmt)
                    {
                        if (list.Any(r => r.Label == label)) return;
                        var v = profile.GetValue(tag)?.Value;
                        if (v is { Denominator: > 0 })
                            AddIfNotEmpty(list, label, fmt(v.Value));
                    }

                    AddMagickString(info.CameraRows, "제조사", ExifTag.Make);
                    AddMagickString(info.CameraRows, "카메라", ExifTag.Model);
                    AddMagickString(info.CameraRows, "렌즈", ExifTag.LensModel);
                    AddMagickRational(info.CameraRows, "초점 거리", ExifTag.FocalLength, r => $"{r.ToDouble():0.#} mm");
                    AddMagickRational(info.CameraRows, "조리개", ExifTag.FNumber, r => $"f/{r.ToDouble():0.#}");
                    AddMagickRational(info.CameraRows, "셔터 속도", ExifTag.ExposureTime, r =>
                        r.ToDouble() >= 1.0 ? $"{r.ToDouble():0.##} sec" : $"1/{Math.Round(1.0 / Math.Max(0.00001, r.ToDouble()))} sec");
                    if (!info.CameraRows.Any(r => r.Label == "ISO"))
                    {
                        var isoArr = profile.GetValue(ExifTag.ISOSpeedRatings)?.Value;
                        if (isoArr is { Length: > 0 })
                            AddIfNotEmpty(info.CameraRows, "ISO", isoArr[0].ToString());
                    }
                    AddMagickString(info.CameraRows, "촬영 일시", ExifTag.DateTimeOriginal);
                    AddMagickString(info.ExtraRows, "소프트웨어", ExifTag.Software);
                }
            }
            catch
            {
                // Ignore Magick EXIF fallback errors
            }
        }

        return info;
    }

    private static void AddIfNotEmpty(List<ExifRow> list, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            list.Add(new ExifRow { Label = label, Value = value.Trim() });
        }
    }

    public static string FormatFileSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : $"{size:F2} {units[unit]}";
    }
}
