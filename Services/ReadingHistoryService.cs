using System.IO;
using System.Text.Json;

namespace FlashView.Services;

public sealed class ReadingBookmark
{
    public string LastFileName { get; set; } = "";
    public int LastIndex { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class ReadingHistoryService
{
    private const int MaxEntries = 200;
    private static readonly object LockObj = new();

    private static readonly string DefaultHistoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FlashView",
        "reading_history.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static string NormalizeKey(string containerPath)
        => Path.GetFullPath(containerPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static Dictionary<string, ReadingBookmark> LoadAll(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                var data = JsonSerializer.Deserialize<Dictionary<string, ReadingBookmark>>(json, JsonOptions);
                if (data is not null)
                    return new Dictionary<string, ReadingBookmark>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Ignore corrupt history file
        }

        return new Dictionary<string, ReadingBookmark>(StringComparer.OrdinalIgnoreCase);
    }

    public static void SaveProgress(string containerPath, string fileName, int index, string? customFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(containerPath) || index < 0) return;
        string path = customFilePath ?? DefaultHistoryPath;

        lock (LockObj)
        {
            try
            {
                var map = LoadAll(path);
                string key = NormalizeKey(containerPath);
                map[key] = new ReadingBookmark
                {
                    LastFileName = fileName ?? "",
                    LastIndex = index,
                    UpdatedUtc = DateTime.UtcNow
                };

                if (map.Count > MaxEntries)
                {
                    var trimmed = map
                        .OrderByDescending(kv => kv.Value.UpdatedUtc)
                        .Take(MaxEntries)
                        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    map = trimmed;
                }

                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(map, JsonOptions));
            }
            catch
            {
                // Ignore disk write errors for bookmark history
            }
        }
    }

    public static bool TryGetProgress(string containerPath, out ReadingBookmark? bookmark, string? customFilePath = null)
    {
        bookmark = null;
        if (string.IsNullOrWhiteSpace(containerPath)) return false;
        string path = customFilePath ?? DefaultHistoryPath;

        lock (LockObj)
        {
            var map = LoadAll(path);
            string key = NormalizeKey(containerPath);
            if (map.TryGetValue(key, out var found) && found is not null)
            {
                bookmark = found;
                return true;
            }
        }

        return false;
    }
}
