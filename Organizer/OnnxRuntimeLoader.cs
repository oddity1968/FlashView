using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace FlashView.Organizer;

/// <summary>
/// Dynamically resolves and loads the native ONNX Runtime shared library from
/// %LocalAppData%/FlashView/modules/onnxruntime/{rid}/ on demand, keeping the base
/// FlashView single-file executable completely free of heavy native AI runtime binaries.
/// </summary>
public static class OnnxRuntimeLoader
{
    public const string OrtVersion = "1.20.1";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly object InitLock = new();
    private static bool _resolverRegistered;
    private static IntPtr _loadedHandle;
    private static string? _customModulesRoot;

    public static string ModulesRoot
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_customModulesRoot))
            {
                Directory.CreateDirectory(_customModulesRoot);
                return _customModulesRoot;
            }
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FlashView", "modules");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static void SetCustomModulesRoot(string? customPath)
    {
        _customModulesRoot = customPath;
    }

    public static string CurrentRid
    {
        get
        {
            string os = OperatingSystem.IsWindows() ? "win"
                      : OperatingSystem.IsMacOS() ? "osx"
                      : "linux";
            string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            return $"{os}-{arch}";
        }
    }

    public static string NativeLibraryFileName =>
        OperatingSystem.IsWindows() ? "onnxruntime.dll"
        : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib"
        : "libonnxruntime.so";

    public static string RuntimeDir => Path.Combine(ModulesRoot, "onnxruntime", CurrentRid);
    public static string NativeLibraryPath => Path.Combine(RuntimeDir, NativeLibraryFileName);

    public static bool IsRuntimeInstalled => File.Exists(NativeLibraryPath);

    public static string GetOfficialDownloadUrl()
    {
        string rid = CurrentRid;
        return rid switch
        {
            "win-x64" => $"https://github.com/microsoft/onnxruntime/releases/download/v{OrtVersion}/onnxruntime-win-x64-{OrtVersion}.zip",
            "win-arm64" => $"https://github.com/microsoft/onnxruntime/releases/download/v{OrtVersion}/onnxruntime-win-arm64-{OrtVersion}.zip",
            "osx-arm64" => $"https://github.com/microsoft/onnxruntime/releases/download/v{OrtVersion}/onnxruntime-osx-arm64-{OrtVersion}.tgz",
            "osx-x64" => $"https://github.com/microsoft/onnxruntime/releases/download/v{OrtVersion}/onnxruntime-osx-x86_64-{OrtVersion}.tgz",
            "linux-arm64" => $"https://github.com/microsoft/onnxruntime/releases/download/v{OrtVersion}/onnxruntime-linux-aarch64-{OrtVersion}.tgz",
            _ => $"https://github.com/microsoft/onnxruntime/releases/download/v{OrtVersion}/onnxruntime-linux-x64-{OrtVersion}.tgz"
        };
    }

    public static bool EnsureLoaded()
    {
        if (!IsRuntimeInstalled)
            return false;

        lock (InitLock)
        {
            if (!_resolverRegistered)
            {
                try
                {
                    NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, ResolveDll);
                }
                catch (InvalidOperationException)
                {
                    // Resolver already registered in this AppDomain
                }
                _resolverRegistered = true;
            }

            if (_loadedHandle == IntPtr.Zero)
            {
                if (!NativeLibrary.TryLoad(NativeLibraryPath, out _loadedHandle))
                    return false;
            }

            return true;
        }
    }

    private static IntPtr ResolveDll(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
        {
            if (_loadedHandle != IntPtr.Zero)
                return _loadedHandle;

            string target = NativeLibraryPath;
            if (File.Exists(target) && NativeLibrary.TryLoad(target, out IntPtr handle))
            {
                _loadedHandle = handle;
                return handle;
            }
        }
        return IntPtr.Zero;
    }

    public static async Task<(bool Success, string Message)> DownloadAndInstallRuntimeAsync(CancellationToken ct = default)
    {
        if (IsRuntimeInstalled)
            return (true, "ONNX 로컬 추론 런타임이 이미 설치되어 있습니다.");

        string url = GetOfficialDownloadUrl();
        Directory.CreateDirectory(RuntimeDir);
        string tempArchive = Path.Combine(RuntimeDir, "ort_pkg.tmp");

        try
        {
            using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(tempArchive);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            bool extracted = url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? ExtractFromZip(tempArchive)
                : ExtractFromTgz(tempArchive);

            if (!extracted || !File.Exists(NativeLibraryPath))
                return (false, $"아카이브에서 {NativeLibraryFileName}을(를) 찾지 못했습니다.");

            EnsureLoaded();
            return (true, $"ONNX 추론 런타임 ({CurrentRid}) 설치 완료");
        }
        catch (Exception ex)
        {
            return (false, $"ONNX 런타임 다운로드 실패: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempArchive)) File.Delete(tempArchive); } catch { }
        }
    }

    private static bool ExtractFromZip(string zipPath)
    {
        string targetName = NativeLibraryFileName;
        using var zip = ZipFile.OpenRead(zipPath);

        // Extract main onnxruntime.dll and optional shared provider dll inside /lib/
        var libEntry = zip.Entries
            .Where(e => e.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.Contains("/lib/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.Length)
            .FirstOrDefault()
            ?? zip.Entries.FirstOrDefault(e => e.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase));

        if (libEntry is null) return false;
        libEntry.ExtractToFile(NativeLibraryPath, overwrite: true);

        foreach (var extra in zip.Entries.Where(e =>
                     e.FullName.Contains("/lib/", StringComparison.OrdinalIgnoreCase) &&
                     e.Name.StartsWith("onnxruntime_providers_shared", StringComparison.OrdinalIgnoreCase)))
        {
            extra.ExtractToFile(Path.Combine(RuntimeDir, extra.Name), overwrite: true);
        }

        return true;
    }

    private static bool ExtractFromTgz(string tgzPath)
    {
        string targetPrefix = OperatingSystem.IsMacOS() ? "libonnxruntime" : "libonnxruntime.so";
        using var fs = File.OpenRead(tgzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);

        bool found = false;
        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) is not null)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                continue;
            if (!entry.Name.Contains("/lib/", StringComparison.OrdinalIgnoreCase))
                continue;

            string fileName = Path.GetFileName(entry.Name);
            if (!fileName.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (fileName.Contains("providers", StringComparison.OrdinalIgnoreCase))
                continue;

            // Extract real shared library (largest regular file, skipping tiny symlinks)
            if (entry.Length > 100_000)
            {
                entry.ExtractToFile(NativeLibraryPath, overwrite: true);
                found = true;
                break;
            }
        }
        return found;
    }
}
