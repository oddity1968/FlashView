using System.IO;
using System.IO.Compression;
using FlashView.Models;

namespace FlashView.Services;

public static class ArchiveImageService
{
    public const string ArchiveSeparator = "::";

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".cbz"
    };

    public static bool IsArchiveFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ArchiveExtensions.Contains(ext);
    }

    public static string MakeVirtualPath(string archivePath, string entryFullName)
        => $"{archivePath}{ArchiveSeparator}{entryFullName}";

    public static bool TryParseVirtualPath(string path, out string archivePath, out string entryName)
    {
        archivePath = "";
        entryName = "";
        if (string.IsNullOrEmpty(path)) return false;

        int startIdx = Math.Min(2, path.Length);
        int sepIdx = path.IndexOf(ArchiveSeparator, startIdx, StringComparison.Ordinal);
        if (sepIdx <= 0) return false;

        string candidateArchive = path[..sepIdx];
        string candidateEntry = path[(sepIdx + ArchiveSeparator.Length)..];
        if (!IsArchiveFile(candidateArchive) || string.IsNullOrEmpty(candidateEntry))
            return false;

        archivePath = candidateArchive;
        entryName = candidateEntry;
        return true;
    }

    public static List<ImageEntry> ScanArchive(string archivePath)
    {
        var results = new List<ImageEntry>(128);
        if (!File.Exists(archivePath) || !IsArchiveFile(archivePath))
            return results;

        string fullArchivePath = Path.GetFullPath(archivePath);
        try
        {
            using var zip = ZipFile.OpenRead(fullArchivePath);
            var validEntries = new List<ZipArchiveEntry>(zip.Entries.Count);

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                string normalized = entry.FullName.Replace('\\', '/');
                if (normalized.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;
                if (normalized.Contains("/._", StringComparison.Ordinal) || entry.Name.StartsWith("._", StringComparison.Ordinal)) continue;
                if (!FolderScannerService.IsSupportedImage(entry.Name)) continue;

                validEntries.Add(entry);
            }

            validEntries.Sort((a, b) => NaturalSortComparer.Instance.Compare(a.FullName, b.FullName));

            foreach (var entry in validEntries)
            {
                string virtualPath = MakeVirtualPath(fullArchivePath, entry.FullName);
                string fileName = Path.GetFileName(entry.Name);
                string ext = Path.GetExtension(entry.Name).ToUpperInvariant().TrimStart('.');
                DateTime modified = entry.LastWriteTime.LocalDateTime;

                results.Add(new ImageEntry(
                    fullPath: virtualPath,
                    fileName: fileName,
                    extension: ext,
                    fileSize: entry.Length,
                    lastWriteTime: modified,
                    isArchiveEntry: true,
                    archivePath: fullArchivePath));
            }
        }
        catch
        {
            // Return whatever valid entries were collected or empty on corrupted archive
        }

        return results;
    }

    public static byte[]? ReadEntryBytes(string archivePath, string entryName)
    {
        try
        {
            if (!File.Exists(archivePath)) return null;
            using var zip = ZipFile.OpenRead(archivePath);
            var entry = zip.GetEntry(entryName);
            if (entry is null) return null;

            using var src = entry.Open();
            using var ms = new MemoryStream(entry.Length > 0 && entry.Length < int.MaxValue ? (int)entry.Length : 4096);
            src.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public static List<string> GetSiblingVolumes(string currentContainerPath)
    {
        if (string.IsNullOrWhiteSpace(currentContainerPath))
            return [];

        string normalized = Path.GetFullPath(currentContainerPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string? parent = Directory.GetParent(normalized)?.FullName;
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            return [];

        var volumes = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(parent))
            {
                if (IsArchiveFile(file))
                    volumes.Add(Path.GetFullPath(file));
            }

            foreach (var dir in Directory.EnumerateDirectories(parent))
            {
                try
                {
                    if (FolderScannerService.HasAnySupportedImage(dir, includeSubdirectories: true))
                        volumes.Add(Path.GetFullPath(dir));
                }
                catch
                {
                    // Skip inaccessible directories
                }
            }
        }
        catch
        {
            return [];
        }

        volumes.Sort((a, b) => NaturalSortComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        return volumes;
    }
}
