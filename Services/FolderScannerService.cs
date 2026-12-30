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

    public static List<ImageEntry> ScanFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return [];

        var dirInfo = new DirectoryInfo(folderPath);
        var entries = new List<ImageEntry>(256);

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };

        foreach (var file in dirInfo.EnumerateFiles("*", options))
        {
            if (SupportedExtensions.Contains(file.Extension))
            {
                entries.Add(new ImageEntry(file));
            }
        }

        entries.Sort((a, b) => NaturalSortComparer.Instance.Compare(a.FileName, b.FileName));
        return entries;
    }

    public static string BuildOpenFileFilter()
    {
        string allExts = string.Join(";", SupportedExtensions.Select(e => "*" + e));
        return $"모든 지원 이미지 ({allExts})|{allExts}|JPEG/PNG/WebP/HEIC|*.jpg;*.jpeg;*.png;*.webp;*.heic;*.avif;*.gif|RAW 이미지|*.cr2;*.cr3;*.nef;*.arw;*.dng;*.orf;*.rw2;*.raf|모든 파일 (*.*)|*.*";
    }
}
