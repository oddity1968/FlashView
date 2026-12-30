using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace FlashView.Services;

public sealed class UpdateCheckResult
{
    public bool IsUpdateAvailable { get; init; }
    public required Version CurrentVersion { get; init; }
    public Version? LatestVersion { get; init; }
    public string LatestTag { get; init; } = "";
    public string ReleaseNotes { get; init; } = "";
    public string ReleasePageUrl { get; init; } = "";
    public string? DownloadUrl { get; init; }
    public string? AssetFileName { get; init; }
    public string? ErrorMessage { get; init; }
}

public static class UpdateService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    static UpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"FlashView/{GetCurrentVersion()}");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is not null ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(1, 0, 0);
    }

    public static string GetCurrentRid()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64"
        };
        return $"{os}-{arch}";
    }

    public static string NormalizeGitHubRepo(string input)
    {
        string s = input.Trim();
        if (string.IsNullOrEmpty(s)) return "";

        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
                s = uri.AbsolutePath.Trim('/');
        }

        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : "";
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(string repoInput, CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        string repo = NormalizeGitHubRepo(repoInput);
        if (string.IsNullOrEmpty(repo))
        {
            return new UpdateCheckResult
            {
                IsUpdateAvailable = false,
                CurrentVersion = current,
                ErrorMessage = "GitHub 저장소(예: oddity1968/FlashView)가 설정되지 않았습니다."
            };
        }

        try
        {
            string url = $"https://api.github.com/repos/{repo}/releases/latest";
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult
                {
                    IsUpdateAvailable = false,
                    CurrentVersion = current,
                    ErrorMessage = $"'{repo}' 저장소에서 게시된 릴리즈를 찾을 수 없습니다."
                };
            }

            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? (htmlEl.GetString() ?? "") : "";

            Version? latest = ParseTagVersion(tag);
            if (latest is null)
            {
                return new UpdateCheckResult
                {
                    IsUpdateAvailable = false,
                    CurrentVersion = current,
                    ErrorMessage = $"릴리즈 태그 버전을 해석할 수 없습니다: {tag}"
                };
            }

            string rid = GetCurrentRid();
            string? downloadUrl = null;
            string? assetName = null;

            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    if (string.IsNullOrEmpty(dl) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

                    // Exact OS+arch match wins; fallback to first zip
                    if (name.Contains(rid, StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = dl;
                        assetName = name;
                        break;
                    }
                    downloadUrl ??= dl;
                    assetName ??= name;
                }
            }

            return new UpdateCheckResult
            {
                IsUpdateAvailable = latest > current,
                CurrentVersion = current,
                LatestVersion = latest,
                LatestTag = tag,
                ReleaseNotes = body,
                ReleasePageUrl = htmlUrl,
                DownloadUrl = downloadUrl,
                AssetFileName = assetName
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                IsUpdateAvailable = false,
                CurrentVersion = current,
                ErrorMessage = $"업데이트 확인 실패: {ex.Message}"
            };
        }
    }

    public static async Task DownloadAndInstallAsync(
        UpdateCheckResult update,
        string? reopenImagePath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            throw new InvalidOperationException("릴리즈에 .zip 업데이트 패키지가 포함되어 있지 않습니다.");

        string updateRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlashView",
            "updates");
        Directory.CreateDirectory(updateRoot);

        string zipPath = Path.Combine(updateRoot, update.AssetFileName ?? "FlashView-update.zip");
        string stagingDir = Path.Combine(updateRoot, "staging");
        if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true);

        using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        {
            dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"FlashView/{GetCurrentVersion()}");
            using var resp = await dlClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = File.Create(zipPath);

            byte[] buffer = new byte[81920];
            long readTotal = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                readTotal += read;
                if (totalBytes is > 0)
                    progress?.Report((double)readTotal / totalBytes.Value * 100.0);
            }
        }

        ZipFile.ExtractToDirectory(zipPath, stagingDir, overwriteFiles: true);

        string sourceCopyDir = stagingDir;
        var topDirs = Directory.GetDirectories(stagingDir);
        var topFiles = Directory.GetFiles(stagingDir);
        if (topFiles.Length == 0 && topDirs.Length == 1)
            sourceCopyDir = topDirs[0];

        string currentExe = FileAssociationService.GetExecutablePath();
        string appDir = Path.GetDirectoryName(currentExe)
                        ?? throw new InvalidOperationException("앱 설치 경로를 확인할 수 없습니다.");
        int currentPid = Environment.ProcessId;

        if (OperatingSystem.IsWindows())
        {
            string scriptPath = Path.Combine(updateRoot, "apply-update.ps1");
            string reopenArg = string.IsNullOrWhiteSpace(reopenImagePath)
                ? ""
                : $"-ArgumentList '\"{reopenImagePath.Replace("\"", "`\"")}\"'";

            string psScript = $$"""
                $ErrorActionPreference = 'SilentlyContinue'
                for ($i = 0; $i -lt 30; $i++) {
                    if (-not (Get-Process -Id {{currentPid}} -ErrorAction SilentlyContinue)) { break }
                    Start-Sleep -Milliseconds 500
                }
                Start-Sleep -Milliseconds 300
                Copy-Item -Path "{{sourceCopyDir}}\*" -Destination "{{appDir}}" -Recurse -Force
                Start-Process -FilePath "{{currentExe}}" {{reopenArg}}
                Remove-Item -Path "{{zipPath}}" -Force
                Remove-Item -Path "{{stagingDir}}" -Recurse -Force
                """;
            await File.WriteAllTextAsync(scriptPath, psScript, ct).ConfigureAwait(false);
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        else
        {
            string scriptPath = Path.Combine(updateRoot, "apply-update.sh");
            string reopenArg = string.IsNullOrWhiteSpace(reopenImagePath) ? "" : $"\"{reopenImagePath}\"";
            string shScript = $"""
                #!/bin/sh
                for i in $(seq 1 30); do
                    kill -0 {currentPid} 2>/dev/null || break
                    sleep 0.5
                done
                cp -rf "{sourceCopyDir}/." "{appDir}/"
                chmod +x "{currentExe}"
                "{currentExe}" {reopenArg} &
                rm -f "{zipPath}"
                rm -rf "{stagingDir}"
                """;
            await File.WriteAllTextAsync(scriptPath, shScript, ct).ConfigureAwait(false);
            Process.Start(new ProcessStartInfo("/bin/sh", $"\"{scriptPath}\"") { UseShellExecute = false });
        }
    }

    private static Version? ParseTagVersion(string tag)
    {
        string clean = tag.Trim().TrimStart('v', 'V');
        int dashIdx = clean.IndexOf('-');
        if (dashIdx > 0) clean = clean[..dashIdx];
        if (Version.TryParse(clean, out var v))
            return new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
        return null;
    }
}
