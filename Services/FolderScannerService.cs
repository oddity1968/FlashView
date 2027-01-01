using System.IO;
using FlashView.Models;

namespace FlashView.Services;

public static class FolderScannerService
{
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Standard WIC
        ".jpg", ".jpeg", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".wdp", ".jxr",
        // Modern Web & Mobile
        ".webp", ".heic", ".heif", ".avif", ".jxl",
        // Camera RAW
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf", ".pef", ".srw", ".raw",
        // Design / Other
        ".psd", ".tga", ".dds"
    };

    public static bool IsSupportedImage(string path)
    {
        string ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedExtensions.Contains(ext);
    }

    public static List<ImageEntry> ScanFolder(string folderPath, bool includeSubdirectories = false)
    {
        if (!Directory.Exists(folderPath))
            return [];

        string rootFull = Path.GetFullPath(folderPath);
        var dirInfo = new DirectoryInfo(rootFull);
        var entries = new List<ImageEntry>(256);

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = includeSubdirectories,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };

        foreach (var file in dirInfo.EnumerateFiles("*", options))
        {
            if (SupportedExtensions.Contains(file.Extension))
            {
                entries.Add(new ImageEntry(file));
            }
        }

        if (includeSubdirectories)
        {
            entries.Sort((a, b) => NaturalSortComparer.Instance.Compare(
                Path.GetRelativePath(rootFull, a.FullPath),
                Path.GetRelativePath(rootFull, b.FullPath)));
        }
        else
        {
            entries.Sort((a, b) => NaturalSortComparer.Instance.Compare(a.FileName, b.FileName));
        }

        return entries;
    }

    public static bool HasAnySupportedImage(string folderPath, bool includeSubdirectories = true)
    {
        if (!Directory.Exists(folderPath))
            return false;

        try
        {
            var dirInfo = new DirectoryInfo(folderPath);
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = includeSubdirectories,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };
            foreach (var file in dirInfo.EnumerateFiles("*", options))
            {
                if (SupportedExtensions.Contains(file.Extension))
                    return true;
            }
        }
        catch
        {
            // Ignore inaccessible directories
        }

        return false;
    }

    public static string BuildOpenFileFilter()
    {
        string allExts = string.Join(";", SupportedExtensions.Select(e => "*" + e));
        return $"모든 지원 이미지 ({allExts})|{allExts}|JPEG/PNG/WebP/HEIC|*.jpg;*.jpeg;*.png;*.webp;*.heic;*.avif;*.gif|RAW 이미지|*.cr2;*.cr3;*.nef;*.arw;*.dng;*.orf;*.rw2;*.raf|모든 파일 (*.*)|*.*";
    }
}
