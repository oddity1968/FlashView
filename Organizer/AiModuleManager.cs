using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;

namespace FlashView.Organizer;

public sealed class OptionalModuleStatus : INotifyPropertyChanged
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Category { get; init; }   // "Core" | "Video" | "Local AI"
    public required string Description { get; init; }
    public required string SizeLabel { get; init; }
    public string? DownloadUrl { get; init; }
    public string? ExpectedFileName { get; init; }
    public bool IsCore { get; init; }
    public bool IsRuntimeArchive { get; init; }

    private bool _isInstalled;
    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (_isInstalled != value)
            {
                _isInstalled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusBadge));
                OnPropertyChanged(nameof(StatusColor));
                OnPropertyChanged(nameof(CanDownload));
            }
        }
    }

    private string _detailNote = "";
    public string DetailNote
    {
        get => _detailNote;
        set
        {
            if (_detailNote != value)
            {
                _detailNote = value;
                OnPropertyChanged();
            }
        }
    }

    public string StatusBadge => IsCore ? "기본 내장" : (IsInstalled ? "활성화됨" : "미설치 (선택)");
    public string StatusColor => IsCore ? "#2563EB" : (IsInstalled ? "#16A34A" : "#64748B");
    public bool CanDownload => !IsCore && !IsInstalled && (IsRuntimeArchive || !string.IsNullOrWhiteSpace(DownloadUrl));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record AiBatchSummary(
    int TotalEvaluated,
    int NewlyAnalyzed,
    int CacheHits,
    int PhotosWithFaces,
    int BlinkSuspectCount,
    int SceneTaggedCount);

/// <summary>
/// Manages FlashView's modular "Core + On-Demand Add-on" architecture:
/// - Keeps the main executable tiny and fast by isolating native ONNX Runtime, AI models, & FFmpeg into %LocalAppData%/FlashView/modules/
/// - Executes real on-device YuNet ONNX face/landmark/blink inference & MobileNetV2 ONNX semantic scene auto-tagging
/// - Auto-detects installed FFmpeg for real video keyframe thumbnails
/// - Provides instant unified search across EXIF, GPS location, tags, ratings, flags, and AI tags
/// </summary>
public static class AiModuleManager
{
    public const string YuNetModelFileName = "face_detection_yunet_2023mar.onnx";
    public const string SceneModelFileName = "mobilenetv2-12.onnx";

    private const string YuNetDownloadUrl =
        "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx";
    private const string SceneModelDownloadUrl =
        "https://github.com/onnx/models/raw/main/validated/vision/classification/mobilenet/model/mobilenetv2-12.onnx";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(4) };

    public static string ModulesRootDir => OnnxRuntimeLoader.ModulesRoot;

    public static string ModelsDir
    {
        get
        {
            string dir = Path.Combine(ModulesRootDir, "ai-models");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static bool IsYuNetInstalled => File.Exists(Path.Combine(ModelsDir, YuNetModelFileName));
    public static bool IsSceneModelInstalled => File.Exists(Path.Combine(ModelsDir, SceneModelFileName));
    public static bool IsLocalAiReady =>
        OnnxRuntimeLoader.IsRuntimeInstalled && (IsYuNetInstalled || IsSceneModelInstalled);

    public static string DetectHardwareAccelerationSummary()
    {
        string aiState = IsLocalAiReady ? " · 로컬 AI 활성" : "";
        if (OperatingSystem.IsWindows())
            return $"Windows ({RuntimeInformation.ProcessArchitecture}) · ONNX SIMD{aiState}";
        if (OperatingSystem.IsMacOS())
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? $"macOS Apple Silicon · ARM64 NEON{aiState}"
                : $"macOS x64 · ONNX SIMD{aiState}";
        return $"Linux ({RuntimeInformation.ProcessArchitecture}) · ONNX SIMD{aiState}";
    }

    public static List<OptionalModuleStatus> GetModuleStatuses()
    {
        string? ffmpegPath = FindFfmpegExecutable();
        string yunetPath = Path.Combine(ModelsDir, YuNetModelFileName);
        string scenePath = Path.Combine(ModelsDir, SceneModelFileName);
        bool ortReady = OnnxRuntimeLoader.IsRuntimeInstalled;

        return
        [
            new OptionalModuleStatus
            {
                Id = "core-sqlite-cache",
                Name = "SQLite 증분 인덱스 · AI 캐시 · Undo 저널",
                Category = "Core",
                Description = "재스캔 및 AI 분석 결과 캐싱, 별점/채택/라벨 저장, 모든 폴더 이동·리네임 작업의 원클릭 되돌리기.",
                SizeLabel = "내장",
                IsCore = true,
                IsInstalled = true,
                DetailNote = "활성화됨"
            },
            new OptionalModuleStatus
            {
                Id = "core-perceptual",
                Name = "dHash + pHash(DCT) + 라플라시안 초점 분석기",
                Category = "Core",
                Description = "완전 중복, 리사이즈/재압축 유사 사진, 연사(Burst) 스택, 흐림·노출 불량 정밀 감지.",
                SizeLabel = "내장",
                IsCore = true,
                IsInstalled = true,
                DetailNote = "활성화됨"
            },
            new OptionalModuleStatus
            {
                Id = "core-geocoder-xmp",
                Name = "오프라인 GPS 역지오코더 & 표준 XMP 사이드카",
                Category = "Core",
                Description = "인터넷 없이 국내·해외 주요 도시 자동 분류 및 Lightroom/Bridge 호환 .xmp 저장.",
                SizeLabel = "내장",
                IsCore = true,
                IsInstalled = true,
                DetailNote = "활성화됨"
            },
            new OptionalModuleStatus
            {
                Id = "addon-onnx-runtime",
                Name = $"ONNX 로컬 AI 추론 엔진 (v{OnnxRuntimeLoader.OrtVersion}, {OnnxRuntimeLoader.CurrentRid})",
                Category = "Local AI",
                Description = "기본 앱 실행파일을 가볍게 유지하기 위해 분리된 Microsoft 공식 네이티브 ONNX 추론 엔진.",
                SizeLabel = "~14 MB",
                IsCore = false,
                IsRuntimeArchive = true,
                IsInstalled = ortReady,
                DetailNote = ortReady
                    ? $"준비됨: {OnnxRuntimeLoader.NativeLibraryPath}"
                    : "AI 모델 다운로드 시 자동으로 함께 설치됩니다."
            },
            new OptionalModuleStatus
            {
                Id = "addon-ai-face",
                Name = "로컬 AI 인물 · 얼굴초점 · 눈감김 감지 (YuNet ONNX)",
                Category = "Local AI",
                Description = "클라우드 전송 없이 로컬에서 인물 수(독사진/단체), 얼굴 영역 초점 선명도, 눈감김 의심 컷을 실제 추론합니다.",
                SizeLabel = "~0.2 MB",
                DownloadUrl = YuNetDownloadUrl,
                ExpectedFileName = YuNetModelFileName,
                IsCore = false,
                IsInstalled = File.Exists(yunetPath) && ortReady,
                DetailNote = File.Exists(yunetPath)
                    ? (ortReady ? $"추론 활성 ({yunetPath})" : "모델 다운로드됨 — ONNX 추론 엔진 설치 필요")
                    : "원클릭 다운로드 지원 (런타임 미설치 시 자동 동반 설치)"
            },
            new OptionalModuleStatus
            {
                Id = "addon-ai-scene",
                Name = "로컬 AI 장면 · 사물 자동 태깅 (MobileNetV2 ONNX)",
                Category = "Local AI",
                Description = "강아지·고양이·음식·바다·산·꽃·자동차·건축·문서 등 10대 장면 카테고리를 자동 분류해 검색과 스마트 뷰에 연동합니다.",
                SizeLabel = "~14 MB",
                DownloadUrl = SceneModelDownloadUrl,
                ExpectedFileName = SceneModelFileName,
                IsCore = false,
                IsInstalled = File.Exists(scenePath) && ortReady,
                DetailNote = File.Exists(scenePath)
                    ? (ortReady ? $"추론 활성 ({scenePath})" : "모델 다운로드됨 — ONNX 추론 엔진 설치 필요")
                    : "원클릭 다운로드 지원 (100% 오프라인 장면 분류)"
            },
            new OptionalModuleStatus
            {
                Id = "addon-ffmpeg",
                Name = "FFmpeg 동영상 키프레임 썸네일 확장",
                Category = "Video",
                Description = "시스템 PATH 또는 모듈 폴더의 ffmpeg를 연동해 MP4/MOV/MKV 동영상의 실제 화면 썸네일을 생성합니다.",
                SizeLabel = "시스템 연동",
                IsCore = false,
                IsInstalled = ffmpegPath is not null,
                DetailNote = ffmpegPath is not null
                    ? $"연동됨: {ffmpegPath}"
                    : (OperatingSystem.IsWindows()
                        ? "원클릭 PowerShell(winget) 자동 설치 지원"
                        : (OperatingSystem.IsMacOS()
                            ? "원클릭 Homebrew(brew) 자동 설치 지원"
                            : "미설치 — 시스템에 ffmpeg 설치 시 자동 활성화"))
            }
        ];
    }

    public static async Task<(bool Success, string Message)> DownloadModuleAsync(
        OptionalModuleStatus module,
        CancellationToken ct = default)
    {
        if (module.Id == "addon-ffmpeg")
            return await InstallFfmpegAsync(module, ct).ConfigureAwait(false);

        if (module.IsRuntimeArchive)
        {
            var (rtOk, rtMsg) = await OnnxRuntimeLoader.DownloadAndInstallRuntimeAsync(ct).ConfigureAwait(false);
            if (rtOk)
            {
                module.IsInstalled = true;
                module.DetailNote = $"준비됨: {OnnxRuntimeLoader.NativeLibraryPath}";
            }
            return (rtOk, rtMsg);
        }

        if (string.IsNullOrWhiteSpace(module.DownloadUrl) || string.IsNullOrWhiteSpace(module.ExpectedFileName))
            return (false, "이 모듈은 자동 다운로드 URL이 없습니다.");

        try
        {
            // Automatically ensure ONNX Runtime is installed first so the downloaded model runs immediately!
            if (!OnnxRuntimeLoader.IsRuntimeInstalled)
            {
                var (rtOk, rtMsg) = await OnnxRuntimeLoader.DownloadAndInstallRuntimeAsync(ct).ConfigureAwait(false);
                if (!rtOk) return (false, rtMsg);
            }

            string destPath = Path.Combine(ModelsDir, module.ExpectedFileName);
            if (!File.Exists(destPath))
            {
                string tmpPath = destPath + ".part";
                using var resp = await Http.GetAsync(module.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dst = File.Create(tmpPath))
                {
                    await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                }
                File.Move(tmpPath, destPath, overwrite: true);
            }

            module.IsInstalled = true;
            module.DetailNote = $"추론 활성 ({destPath})";
            return (true, $"{module.Name} 설치 완료 — 이제 [🧠 AI 분석]을 바로 실행할 수 있습니다.");
        }
        catch (Exception ex)
        {
            return (false, $"다운로드 실패: {ex.Message}");
        }
    }

    private static async Task<(bool Success, string Message)> InstallFfmpegAsync(
        OptionalModuleStatus module,
        CancellationToken ct)
    {
        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"winget install -e --id Gyan.FFmpeg --accept-package-agreements --accept-source-agreements\"",
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
            }
            else if (OperatingSystem.IsMacOS())
            {
                psi = new ProcessStartInfo
                {
                    FileName = "/bin/zsh",
                    Arguments = "-lc \"brew install ffmpeg\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
            }
            else
            {
                return (false, "Linux에서는 패키지 관리자(예: sudo apt install ffmpeg)로 설치해 주세요.");
            }

            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, "설치 프로세스를 시작하지 못했습니다.");

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);

            string? ffmpegPath = FindFfmpegExecutable();
            if (ffmpegPath is not null)
            {
                module.IsInstalled = true;
                module.DetailNote = $"연동됨: {ffmpegPath}";
                return (true, "FFmpeg 설치 및 연동 완료 — 동영상 썸네일이 활성화되었습니다.");
            }

            return (false, $"FFmpeg 자동 설치가 완료되지 않았습니다 (종료 코드 {proc.ExitCode}). 수동 설치 후 다시 확인해 주세요.");
        }
        catch (Exception ex)
        {
            return (false, $"FFmpeg 자동 설치 오류: {ex.Message}");
        }
    }

    public static async Task<(bool Success, string Message)> InstallRecommendedAiPackAsync(
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        if (!OnnxRuntimeLoader.IsRuntimeInstalled)
        {
            statusProgress?.Report($"ONNX 로컬 추론 엔진 ({OnnxRuntimeLoader.CurrentRid}) 다운로드 중...");
            var (rtOk, rtMsg) = await OnnxRuntimeLoader.DownloadAndInstallRuntimeAsync(ct).ConfigureAwait(false);
            if (!rtOk) return (false, rtMsg);
        }

        var statuses = GetModuleStatuses();
        foreach (string id in new[] { "addon-ai-face", "addon-ai-scene" })
        {
            var mod = statuses.FirstOrDefault(m => m.Id == id);
            if (mod is not null && !mod.IsInstalled)
            {
                statusProgress?.Report($"{mod.Name} 다운로드 중...");
                var (ok, msg) = await DownloadModuleAsync(mod, ct).ConfigureAwait(false);
                if (!ok) return (false, msg);
            }
        }

        return (true, "로컬 AI 인물·눈감김(YuNet) + 장면 자동 태깅(MobileNetV2) 팩이 모두 활성화되었습니다!");
    }

    /// <summary>
    /// Runs incremental local ONNX inference (YuNet Face/Blink + MobileNetV2 Scene Tags) on items,
    /// reusing SQLite ai_cache for unchanged files.
    /// </summary>
    public static async Task<AiBatchSummary> RunBatchAiAnalysisAsync(
        IList<OrganizerItem> items,
        string rootFolder,
        OrganizerCacheDb? cacheDb = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var analyzer = LocalAiAnalyzer.TryCreate(ModelsDir);
        if (analyzer is null || !analyzer.IsAnyModelReady)
            return new AiBatchSummary(0, 0, 0, 0, 0, 0);

        int requiredMask = analyzer.ActiveModelMask;
        var cachedAi = string.IsNullOrWhiteSpace(rootFolder)
            ? new Dictionary<string, CachedAiRecord>(StringComparer.OrdinalIgnoreCase)
            : (cacheDb?.LoadAllAiCacheUnderFolder(rootFolder)
               ?? new Dictionary<string, CachedAiRecord>(StringComparer.OrdinalIgnoreCase));

        var visualItems = items.Where(i => i.IsImageOrRaw && !i.IsCorrupt).ToList();
        int total = visualItems.Count;
        int done = 0;
        int cacheHits = 0;
        var newRecords = new ConcurrentBag<CachedAiRecord>();

        progress?.Report(new ScanProgress(0, total, 0, "로컬 AI 인물·장면 추론 중..."));

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(visualItems, parallelOpts, (item, token) =>
        {
            token.ThrowIfCancellationRequested();

            if (cachedAi.TryGetValue(item.Path, out var hit) &&
                hit.Size == item.Size &&
                hit.MtimeTicks == item.LastWriteTime.Ticks &&
                (hit.ModelMask & requiredMask) == requiredMask)
            {
                ApplyAiToItem(item, hit.FaceCount, hit.HasBlinkSuspect, hit.FaceFocusScore, hit.AiTags, hit.ModelMask);
                Interlocked.Increment(ref cacheHits);
            }
            else if (analyzer.AnalyzeFile(item.Path) is { } res)
            {
                ApplyAiToItem(item, res.FaceCount, res.HasBlinkSuspect, res.FaceFocusScore, res.AiTags, res.ModelMask);
                newRecords.Add(new CachedAiRecord(
                    Path: item.Path,
                    Size: item.Size,
                    MtimeTicks: item.LastWriteTime.Ticks,
                    ModelMask: res.ModelMask,
                    FaceCount: res.FaceCount,
                    HasBlinkSuspect: res.HasBlinkSuspect,
                    FaceFocusScore: res.FaceFocusScore,
                    AiTags: res.AiTags));
            }

            int cur = Interlocked.Increment(ref done);
            if (cur % 10 == 0 || cur == total)
                progress?.Report(new ScanProgress(cur, total, cacheHits, "로컬 AI 인물·장면 추론 중..."));

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        if (cacheDb is not null && !newRecords.IsEmpty)
            cacheDb.UpsertAiCacheBatch(newRecords);

        int withFaces = visualItems.Count(i => i.FaceCount > 0);
        int withBlink = visualItems.Count(i => i.HasBlinkSuspect);
        int withScene = visualItems.Count(i => i.AiTags.Any(t => t is not ("인물" or "독사진" or "단체사진" or "클로즈업" or "눈감김의심")));

        return new AiBatchSummary(
            TotalEvaluated: total,
            NewlyAnalyzed: newRecords.Count,
            CacheHits: cacheHits,
            PhotosWithFaces: withFaces,
            BlinkSuspectCount: withBlink,
            SceneTaggedCount: withScene);
    }

    public static void ApplyAiToItem(
        OrganizerItem item,
        int faceCount,
        bool hasBlink,
        double faceFocusScore,
        List<string> aiTags,
        int modelMask)
    {
        item.FaceCount = faceCount;
        item.HasBlinkSuspect = hasBlink;
        item.FaceFocusScore = faceFocusScore;
        item.AiTags = [.. aiTags];
        item.AiAnalyzedMask = modelMask;
    }

    public static string? FindFfmpegExecutable()
    {
        string exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string localPath = Path.Combine(ModulesRootDir, "ffmpeg", exeName);
        if (File.Exists(localPath)) return localPath;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    public static Bitmap? TryExtractVideoThumbnail(string videoPath, int targetWidth = 240)
    {
        string? ffmpeg = FindFfmpegExecutable();
        if (ffmpeg is null) return null;

        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add("00:00:01");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add($"scale={targetWidth}:-1");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("image2pipe");
            psi.ArgumentList.Add("-vcodec");
            psi.ArgumentList.Add("mjpeg");
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var ms = new MemoryStream();
            proc.StandardOutput.BaseStream.CopyTo(ms);
            proc.WaitForExit(3500);

            if (ms.Length < 100) return null;
            ms.Position = 0;
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Unified smart query filter across filename, folder, camera, lens, offline GPS city,
    /// date, user tags, AI face/blink/scene tags, quality flags, and star ratings.
    /// </summary>
    public static bool MatchesSmartQuery(OrganizerItem item, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string raw in tokens)
        {
            string t = raw.ToLowerInvariant();

            if ((t.StartsWith("★") && int.TryParse(t[1..], out int starMin)) ||
                (t.EndsWith("점") && int.TryParse(t[..^1], out starMin)))
            {
                if (item.Rating < starMin) return false;
                continue;
            }

            if (t is "raw") { if (!item.IsRaw) return false; continue; }
            if (t is "영상" or "video" or "동영상") { if (!item.IsVideo) return false; continue; }
            if (t is "흐림" or "블러" or "blur" or "blurry") { if (!item.HasBlurryFlag) return false; continue; }
            if (t is "스크린샷" or "캡처" or "screenshot") { if (!item.HasScreenshotFlag) return false; continue; }
            if (t is "채택" or "pick") { if (item.PickStatus != PickStatus.Pick) return false; continue; }
            if (t is "제외" or "reject") { if (item.PickStatus != PickStatus.Reject) return false; continue; }
            if (t is "인물" or "얼굴" or "사람" or "face" or "portrait") { if (item.FaceCount <= 0) return false; continue; }
            if (t is "독사진" or "1인") { if (item.FaceCount != 1) return false; continue; }
            if (t is "단체" or "단체사진" or "group") { if (item.FaceCount < 3) return false; continue; }
            if (t is "눈감김" or "blink") { if (!item.HasBlinkSuspect) return false; continue; }

            bool hit =
                item.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.DirectoryPath.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.CameraModel.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.CameraMake.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.LensModel.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.LocationName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.FormattedDate.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.Extension.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                item.Reason.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                item.Tags.Any(tag => tag.Contains(t, StringComparison.OrdinalIgnoreCase)) ||
                item.AiTags.Any(tag => tag.Contains(t, StringComparison.OrdinalIgnoreCase));

            if (!hit) return false;
        }
        return true;
    }
}
