using System.IO;
using FlashView.Models;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace FlashView.Services;

public static class ExifService
{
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
            double mp = (decoded.PixelWidth * (double)decoded.PixelHeight) / 1_000_000.0;
            info.BasicRows.Add(new ExifRow { Label = "해상도", Value = $"{decoded.PixelWidth} × {decoded.PixelHeight} ({mp:F1} MP)" });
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

                if (directories is null || !directories.OfType<ExifSubIfdDirectory>().Any())
                {
                    directories = ImageMetadataReader.ReadMetadata(entry.FullPath);
                }
            }

            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            var gps = directories.OfType<GpsDirectory>().FirstOrDefault();

            AddIfNotEmpty(info.CameraRows, "제조사", ifd0?.GetDescription(ExifDirectoryBase.TagMake));
            AddIfNotEmpty(info.CameraRows, "카메라", ifd0?.GetDescription(ExifDirectoryBase.TagModel));
            AddIfNotEmpty(info.CameraRows, "렌즈", subIfd?.GetDescription(ExifDirectoryBase.TagLensModel));
            AddIfNotEmpty(info.CameraRows, "초점 거리", subIfd?.GetDescription(ExifDirectoryBase.TagFocalLength));
            AddIfNotEmpty(info.CameraRows, "조리개", subIfd?.GetDescription(ExifDirectoryBase.TagFNumber));
            AddIfNotEmpty(info.CameraRows, "셔터 속도", subIfd?.GetDescription(ExifDirectoryBase.TagExposureTime));
            AddIfNotEmpty(info.CameraRows, "ISO", subIfd?.GetDescription(ExifDirectoryBase.TagIsoEquivalent));
            AddIfNotEmpty(info.CameraRows, "노출 보정", subIfd?.GetDescription(ExifDirectoryBase.TagExposureBias));
            AddIfNotEmpty(info.CameraRows, "촬영 일시", subIfd?.GetDescription(ExifDirectoryBase.TagDateTimeOriginal));

            AddIfNotEmpty(info.ExtraRows, "화이트 밸런스", subIfd?.GetDescription(ExifDirectoryBase.TagWhiteBalanceMode));
            AddIfNotEmpty(info.ExtraRows, "측광 모드", subIfd?.GetDescription(ExifDirectoryBase.TagMeteringMode));
            AddIfNotEmpty(info.ExtraRows, "플래시", subIfd?.GetDescription(ExifDirectoryBase.TagFlash));
            AddIfNotEmpty(info.ExtraRows, "색 공간", subIfd?.GetDescription(ExifDirectoryBase.TagColorSpace));
            AddIfNotEmpty(info.ExtraRows, "소프트웨어", ifd0?.GetDescription(ExifDirectoryBase.TagSoftware));

            var loc = gps?.GetGeoLocation();
            if (loc is not null && !loc.IsZero)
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
