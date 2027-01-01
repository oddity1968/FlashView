using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using ImageMagick;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using Directory = System.IO.Directory;

namespace FlashView.Organizer;

/// <summary>
/// High-speed incremental folder scanner with:
/// - SQLite cache reuse (skip decoding & hashing for unchanged files)
/// - 3-stage duplicate hashing (Size pre-filter -> 128KB PartialHash -> full SHA-256 only on collisions)
/// - Downsampled 256px feature extraction (dHash, pHash, color signature, Laplacian focus, exposure)
/// - Full HEIC/HEIF/AVIF/RAW/image/video support + RAW+JPG / Live Photo / XMP companion pairing
/// - Offline GPS reverse geocoding & filename date recovery
/// </summary>
public static class PhotoScanner
{
    public static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jfif", "png", "heic", "heif", "avif", "webp", "bmp", "tif", "tiff", "gif"
    };

    public static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "cr2", "cr3", "nef", "arw", "dng", "orf", "rw2", "raf", "pef", "srw"
    };

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mov", "m4v", "avi", "mkv", "webm", "3gp"
    };

    private const int PartialChunkSize = 65536; // 64KB head + 64KB tail

    public static Task<(List<OrganizerItem> Items, ScanSummary Summary)> ScanAsync(
        string sourceFolder,
        OrganizerCacheDb? cacheDb = null,
        string? referenceFolder = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default,
        bool fastMetadataOnly = false)
        => ScanAsync([sourceFolder], cacheDb, referenceFolder, progress, ct, fastMetadataOnly);

    public static async Task<(List<OrganizerItem> Items, ScanSummary Summary)> ScanAsync(
        IReadOnlyList<string> sourceFolders,
        OrganizerCacheDb? cacheDb = null,
        string? referenceFolder = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default,
        bool fastMetadataOnly = false)
    {
        var sw = Stopwatch.StartNew();
        var normalizedRoots = NormalizeRootFolders(sourceFolders);
        if (normalizedRoots.Count == 0)
            return ([], new ScanSummary());

        string? normRefFolder = string.IsNullOrWhiteSpace(referenceFolder)
            ? null
            : Path.GetFullPath(referenceFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        progress?.Report(new ScanProgress(0, 0, 0, "파일 목록 수집 중..."));

        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };

        var (mediaFiles, xmpPaths) = await Task.Run(() =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var media = new List<FileInfo>();
            var xmps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in normalizedRoots)
            {
                var dirInfo = new DirectoryInfo(root);
                foreach (var entry in dirInfo.EnumerateFileSystemInfos("*", enumOpts))
                {
                    if (entry is not FileInfo fi) continue;
                    if (!seen.Add(fi.FullName)) continue;

                    string ext = fi.Extension.TrimStart('.').ToLowerInvariant();
                    if (ext == "xmp")
                        xmps.Add(fi.FullName);
                    else if (ImageExtensions.Contains(ext) || RawExtensions.Contains(ext) || VideoExtensions.Contains(ext))
                        media.Add(fi);
                }
            }
            return (media, xmps);
        }, ct).ConfigureAwait(false);

        // Load cache, user culling metadata, and cached AI results once across all selected folders
        var cachedMap = new Dictionary<string, CachedFileRecord>(StringComparer.OrdinalIgnoreCase);
        var aiCacheMap = new Dictionary<string, CachedAiRecord>(StringComparer.OrdinalIgnoreCase);
        if (cacheDb is not null)
        {
            foreach (string root in normalizedRoots)
            {
                foreach (var kv in cacheDb.LoadAllUnderFolder(root))
                    cachedMap[kv.Key] = kv.Value;
                foreach (var kv in cacheDb.LoadAllAiCacheUnderFolder(root))
                    aiCacheMap[kv.Key] = kv.Value;
            }
        }
        var cullMap = cacheDb?.LoadAllCullMetadata()
                      ?? new Dictionary<string, CullMetadataRecord>(StringComparer.OrdinalIgnoreCase);

        int total = mediaFiles.Count;
        int scanned = 0;
        int cacheHits = 0;
        string scanStageLabel = fastMetadataOnly
            ? "빠른 정리용 메타데이터 스캔 중..."
            : "메타데이터 및 시각 특징 분석 중...";
        progress?.Report(new ScanProgress(0, total, 0, scanStageLabel));

        var bag = new ConcurrentBag<OrganizerItem>();
        var newlyComputed = new ConcurrentBag<CachedFileRecord>();

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 12)),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(mediaFiles, parallelOpts, (fi, token) =>
        {
            token.ThrowIfCancellationRequested();
            var (item, wasHit, cacheRec) = ScanOneWithCache(fi, cachedMap, cullMap, normRefFolder, fastMetadataOnly);
            if (item is not null)
                bag.Add(item);
            if (wasHit)
                Interlocked.Increment(ref cacheHits);
            else if (cacheRec is not null)
                newlyComputed.Add(cacheRec);

            int done = Interlocked.Increment(ref scanned);
            if (done % 20 == 0 || done == total)
                progress?.Report(new ScanProgress(done, total, cacheHits, scanStageLabel));

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var items = bag.ToList();

        // Stage 2 & 3: Lazy Exact Duplicate Hashing ONLY for size-collision groups (skipped in fast metadata-only mode)
        var hashUpdated = new ConcurrentBag<CachedFileRecord>();
        if (!fastMetadataOnly)
        {
            progress?.Report(new ScanProgress(total, total, cacheHits, "중복 파일 고속 해시 검증 중..."));

            var sizeGroups = items
                .Where(i => i.Size > 0 && !i.IsCorrupt)
                .GroupBy(i => i.Size)
                .Where(g => g.Count() >= 2)
                .ToList();

            var needPartial = sizeGroups
                .SelectMany(g => g)
                .Where(i => string.IsNullOrEmpty(i.PartialHash))
                .ToList();

            if (needPartial.Count > 0)
            {
                await Parallel.ForEachAsync(needPartial, parallelOpts, (item, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    item.PartialHash = ComputePartialHash(item.Path, item.Size);
                    hashUpdated.Add(ToCacheRecord(item));
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            }

            var partialGroups = sizeGroups
                .SelectMany(g => g)
                .Where(i => !string.IsNullOrEmpty(i.PartialHash))
                .GroupBy(i => (i.Size, i.PartialHash))
                .Where(g => g.Count() >= 2)
                .ToList();

            var needFullSha = partialGroups
                .SelectMany(g => g)
                .Where(i => string.IsNullOrEmpty(i.Sha256))
                .ToList();

            if (needFullSha.Count > 0)
            {
                await Parallel.ForEachAsync(needFullSha, parallelOpts, (item, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    item.Sha256 = ComputeFileSha256(item.Path);
                    hashUpdated.Add(ToCacheRecord(item));
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            }
        }

        // Companion Pairing: RAW+JPG, Live Photo (HEIC+MOV), and .xmp sidecars
        AttachCompanionPairs(items, xmpPaths);

        // Persist newly computed & hash-updated records to SQLite in one transaction
        if (cacheDb is not null)
        {
            var toSave = new Dictionary<string, CachedFileRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in newlyComputed) toSave[r.Path] = r;
            foreach (var r in hashUpdated) toSave[r.Path] = r;
            if (toSave.Count > 0)
                cacheDb.UpsertCacheBatch(toSave.Values);
        }

        // Restore cached AI results immediately; if optional Local AI Pack is active, analyze any unanalyzed photos
        foreach (var it in items)
        {
            if (aiCacheMap.TryGetValue(it.Path, out var aiRec) &&
                aiRec.Size == it.Size &&
                aiRec.MtimeTicks == it.LastWriteTime.Ticks)
            {
                AiModuleManager.ApplyAiToItem(it, aiRec.FaceCount, aiRec.HasBlinkSuspect, aiRec.FaceFocusScore, aiRec.AiTags, aiRec.ModelMask);
            }
        }

        if (!fastMetadataOnly && AiModuleManager.IsLocalAiReady)
        {
            await AiModuleManager.RunBatchAiAnalysisAsync(items, normalizedRoots[0], cacheDb, progress, ct).ConfigureAwait(false);
        }

        // Deterministic sort: TakenAt desc (newest first for timeline) or asc; keep TakenAt asc for stable rep ordering
        items.Sort((a, b) =>
        {
            int cmp = a.TakenAt.CompareTo(b.TakenAt);
            return cmp != 0 ? cmp : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });

        sw.Stop();
        progress?.Report(new ScanProgress(total, total, cacheHits, "완료"));

        return (items, new ScanSummary
        {
            TotalFiles = items.Count,
            CacheHits = cacheHits,
            ElapsedMs = sw.ElapsedMilliseconds
        });
    }

    private static (OrganizerItem? Item, bool WasCacheHit, CachedFileRecord? NewCacheRecord) ScanOneWithCache(
        FileInfo fi,
        Dictionary<string, CachedFileRecord> cachedMap,
        Dictionary<string, CullMetadataRecord> cullMap,
        string? normRefFolder,
        bool fastMetadataOnly)
    {
        string ext = fi.Extension.TrimStart('.').ToLowerInvariant();
        string kind;
        if (ImageExtensions.Contains(ext)) kind = "image";
        else if (RawExtensions.Contains(ext)) kind = "raw";
        else if (VideoExtensions.Contains(ext)) kind = "video";
        else return (null, false, null);

        bool inRef = normRefFolder is not null &&
                     fi.FullName.StartsWith(normRefFolder, StringComparison.OrdinalIgnoreCase);

        OrganizerItem item;
        bool wasHit = false;
        CachedFileRecord? newRec = null;

        if (cachedMap.TryGetValue(fi.FullName, out var cached) &&
            cached.Size == fi.Length &&
            cached.MtimeTicks == fi.LastWriteTime.Ticks &&
            (fastMetadataOnly || cached.HasVisual || kind == "video"))
        {
            wasHit = true;
            item = new OrganizerItem
            {
                Path = fi.FullName,
                Name = fi.Name,
                Size = fi.Length,
                LastWriteTime = fi.LastWriteTime,
                TakenAt = new DateTime(cached.TakenAtTicks, DateTimeKind.Local),
                DateSource = cached.DateSource,
                Kind = cached.Kind,
                IsCorrupt = cached.IsCorrupt,
                Width = cached.Width,
                Height = cached.Height,
                CameraMake = cached.CameraMake,
                CameraModel = cached.CameraModel,
                LensModel = cached.LensModel,
                Latitude = cached.Latitude,
                Longitude = cached.Longitude,
                LocationName = cached.LocationName,
                PartialHash = cached.PartialHash,
                Sha256 = cached.Sha256,
                DHash = cached.DHash,
                PHash = cached.PHash,
                ColorSig = cached.ColorSig,
                FocusScore = cached.FocusScore,
                BrightnessMean = cached.BrightnessMean,
                ExposureIssue = cached.ExposureIssue,
                IsInReferenceFolder = inRef
            };
        }
        else if (cachedMap.TryGetValue(fi.FullName, out var metaOnly) &&
                 metaOnly.Size == fi.Length &&
                 metaOnly.MtimeTicks == fi.LastWriteTime.Ticks &&
                 !fastMetadataOnly && !metaOnly.HasVisual && kind is "image" or "raw")
        {
            // Upgrade metadata-only cached record with visual features without re-reading EXIF
            int w = metaOnly.Width;
            int h = metaOnly.Height;
            var feat = ExtractImageFeatures(fi.FullName, kind == "raw", ref w, ref h);
            item = new OrganizerItem
            {
                Path = fi.FullName,
                Name = fi.Name,
                Size = fi.Length,
                LastWriteTime = fi.LastWriteTime,
                TakenAt = new DateTime(metaOnly.TakenAtTicks, DateTimeKind.Local),
                DateSource = metaOnly.DateSource,
                Kind = metaOnly.Kind,
                IsCorrupt = metaOnly.IsCorrupt || feat.Failed,
                Width = w,
                Height = h,
                CameraMake = metaOnly.CameraMake,
                CameraModel = metaOnly.CameraModel,
                LensModel = metaOnly.LensModel,
                Latitude = metaOnly.Latitude,
                Longitude = metaOnly.Longitude,
                LocationName = metaOnly.LocationName,
                DHash = feat.Metrics?.DHash,
                PHash = feat.Metrics?.PHash,
                ColorSig = feat.Metrics?.ColorSig,
                FocusScore = feat.Metrics?.FocusScore ?? 0,
                BrightnessMean = feat.Metrics?.BrightnessMean ?? 0,
                ExposureIssue = feat.Metrics?.ExposureIssue ?? ExposureIssue.None,
                IsInReferenceFolder = inRef
            };
            newRec = ToCacheRecord(item, hasVisual: true);
        }
        else
        {
            item = ScanFresh(fi, kind, inRef, fastMetadataOnly);
            newRec = ToCacheRecord(item, hasVisual: !fastMetadataOnly || kind == "video");
        }

        // Apply persisted user culling metadata (SQLite first, else XMP sidecar if present)
        if (cullMap.TryGetValue(item.Path, out var cull))
        {
            item.PickStatus = cull.PickStatus;
            item.Rating = cull.Rating;
            item.ColorLabel = cull.ColorLabel;
            item.Tags = [.. cull.Tags];
        }
        else
        {
            XmpSidecarService.TryReadIntoItem(item);
        }

        return (item, wasHit, newRec);
    }

    private static OrganizerItem ScanFresh(FileInfo fi, string kind, bool inRef, bool fastMetadataOnly)
    {
        if (fi.Length == 0)
        {
            return new OrganizerItem
            {
                Path = fi.FullName,
                Name = fi.Name,
                Size = 0,
                LastWriteTime = fi.LastWriteTime,
                TakenAt = fi.LastWriteTime,
                DateSource = "mtime",
                Kind = kind,
                IsCorrupt = true,
                IsInReferenceFolder = inRef
            };
        }

        var meta = ReadMetadata(fi.FullName);

        DateTime takenAt;
        string dateSource;
        if (meta.TakenAt.HasValue)
        {
            takenAt = meta.TakenAt.Value;
            dateSource = "exif";
        }
        else if (FilenameDateParser.TryParseDateFromFileName(fi.Name) is { } parsedDate)
        {
            takenAt = parsedDate;
            dateSource = "filename";
        }
        else
        {
            takenAt = fi.LastWriteTime;
            dateSource = "mtime";
        }

        string locationName = OfflineGeocoder.Resolve(meta.Latitude, meta.Longitude);

        int width = meta.Width;
        int height = meta.Height;
        ulong? dHash = null;
        ulong? pHash = null;
        ulong? colorSig = null;
        double focusScore = 0;
        double brightnessMean = 0;
        ExposureIssue exposureIssue = ExposureIssue.None;
        bool isCorrupt = false;

        if (!fastMetadataOnly && kind is "image" or "raw")
        {
            var feat = ExtractImageFeatures(fi.FullName, kind == "raw", ref width, ref height);
            if (feat.Failed)
            {
                isCorrupt = true;
            }
            else if (feat.Metrics is { } m)
            {
                dHash = m.DHash;
                pHash = m.PHash;
                colorSig = m.ColorSig;
                focusScore = m.FocusScore;
                brightnessMean = m.BrightnessMean;
                exposureIssue = m.ExposureIssue;
            }
        }

        return new OrganizerItem
        {
            Path = fi.FullName,
            Name = fi.Name,
            Size = fi.Length,
            LastWriteTime = fi.LastWriteTime,
            TakenAt = takenAt,
            DateSource = dateSource,
            Kind = kind,
            IsCorrupt = isCorrupt,
            Width = width,
            Height = height,
            CameraMake = meta.CameraMake,
            CameraModel = meta.CameraModel,
            LensModel = meta.LensModel,
            Latitude = meta.Latitude,
            Longitude = meta.Longitude,
            LocationName = locationName,
            DHash = dHash,
            PHash = pHash,
            ColorSig = colorSig,
            FocusScore = focusScore,
            BrightnessMean = brightnessMean,
            ExposureIssue = exposureIssue,
            IsInReferenceFolder = inRef
        };
    }

    private sealed record ExtractedMetadata(
        DateTime? TakenAt,
        int Width,
        int Height,
        string CameraMake,
        string CameraModel,
        string LensModel,
        double? Latitude,
        double? Longitude);

    private static ExtractedMetadata ReadMetadata(string filePath)
    {
        // Fast path: read only the first 128KB header to extract EXIF Date/Camera/GPS.
        // Fall back to full ImageMetadataReader.ReadMetadata(filePath) only when TakenAt is missing.
        ExtractedMetadata fastMeta = default;
        byte[]? rented = null;
        try
        {
            using var fs = new FileStream(
                filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 32768, FileOptions.SequentialScan);
            int headerLen = (int)Math.Min(fs.Length, 128 * 1024);
            if (headerLen > 0)
            {
                rented = ArrayPool<byte>.Shared.Rent(headerLen);
                int read = 0;
                while (read < headerLen)
                {
                    int r = fs.Read(rented, read, headerLen - read);
                    if (r <= 0) break;
                    read += r;
                }
                using var ms = new MemoryStream(rented, 0, read, writable: false);
                fastMeta = ParseMetadataDirectories(ImageMetadataReader.ReadMetadata(ms));
                if (fastMeta.TakenAt.HasValue)
                    return fastMeta;
            }
        }
        catch
        {
            // Fall through to full read
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        try
        {
            var fullMeta = ParseMetadataDirectories(ImageMetadataReader.ReadMetadata(filePath));
            return fullMeta.TakenAt.HasValue || fullMeta.Latitude.HasValue || !string.IsNullOrEmpty(fullMeta.CameraModel)
                ? fullMeta
                : fastMeta;
        }
        catch
        {
            return fastMeta;
        }
    }

    private static ExtractedMetadata ParseMetadataDirectories(IReadOnlyList<MetadataExtractor.Directory> dirs)
    {
        DateTime? takenAt = null;
        int width = 0, height = 0;
        string make = "", model = "", lens = "";
        double? lat = null, lon = null;

        var subIfds = dirs.OfType<ExifSubIfdDirectory>().ToList();
        var ifd0s = dirs.OfType<ExifIfd0Directory>().ToList();
        var gpsList = dirs.OfType<GpsDirectory>().ToList();

        static string? FirstTagString(IEnumerable<MetadataExtractor.Directory> list, int tag)
        {
            foreach (var d in list)
            {
                string? s = d.GetString(tag);
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            return null;
        }

        static string FirstTagDesc(IEnumerable<MetadataExtractor.Directory> list, int tag)
        {
            foreach (var d in list)
            {
                string? s = d.GetDescription(tag);
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
            return "";
        }

        string?[] dateCandidates =
        [
            FirstTagString(subIfds, ExifDirectoryBase.TagDateTimeOriginal),
            FirstTagString(subIfds, ExifDirectoryBase.TagDateTimeDigitized),
            FirstTagString(ifd0s, ExifDirectoryBase.TagDateTime)
        ];

        string[] formats = ["yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss"];
        foreach (string? raw in dateCandidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (DateTime.TryParseExact(raw.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                takenAt = DateTime.SpecifyKind(dt, DateTimeKind.Local);
                break;
            }
        }

        make = FirstTagDesc(ifd0s, ExifDirectoryBase.TagMake);
        model = FirstTagDesc(ifd0s, ExifDirectoryBase.TagModel);
        lens = FirstTagDesc(subIfds, ExifDirectoryBase.TagLensModel);
        if (string.IsNullOrEmpty(lens))
            lens = FirstTagDesc(subIfds, ExifDirectoryBase.TagLensSpecification);

        foreach (var subIfd in subIfds)
        {
            if (width == 0 && subIfd.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out int ew) && ew > 0) width = ew;
            if (height == 0 && subIfd.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out int eh) && eh > 0) height = eh;
        }

        var geo = gpsList.Select(g => g.GetGeoLocation()).FirstOrDefault(g => g is not null && !g.IsZero);
        if (geo is not null)
        {
            lat = geo.Latitude;
            lon = geo.Longitude;
        }

        return new ExtractedMetadata(takenAt, width, height, make, model, lens, lat, lon);
    }

    private readonly record struct FeatureExtractResult(ImageFeatureMetrics? Metrics, bool Failed);

    /// <summary>
    /// Fast downsampled decode (<=256px) using Magick.NET read hints for JPEG/HEIC/RAW/WebP/PNG/TIFF.
    /// Reads full dimensions via lightweight Ping when not already in EXIF.
    /// </summary>
    private static FeatureExtractResult ExtractImageFeatures(string filePath, bool isRaw, ref int fullWidth, ref int fullHeight)
    {
        try
        {
            if (fullWidth == 0 || fullHeight == 0)
            {
                try
                {
                    var info = new MagickImageInfo(filePath);
                    fullWidth = (int)info.Width;
                    fullHeight = (int)info.Height;
                }
                catch { }
            }

            var readSettings = new MagickReadSettings();
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" or ".jfif")
            {
                // Tell libjpeg-turbo to perform hardware-fast 1/8 DCT downscale during decode!
                readSettings.SetDefine(MagickFormat.Jpeg, "size", "256x256");
            }
            else if (isRaw)
            {
                // Fast half-size RAW decode
                readSettings.SetDefine(MagickFormat.Dng, "use-camera-wb", "true");
            }

            using var img = new MagickImage(filePath, readSettings);
            img.AutoOrient();

            if (fullWidth == 0 || fullHeight == 0)
            {
                fullWidth = (int)img.Width;
                fullHeight = (int)img.Height;
            }

            // Downsample to max 256px while preserving aspect ratio for fast perceptual & Laplacian metrics
            if (img.Width > 256 || img.Height > 256)
            {
                img.FilterType = FilterType.Triangle;
                img.Resize(new MagickGeometry(256, 256) { Greater = true });
            }

            int w = (int)img.Width;
            int h = (int)img.Height;
            using var px = img.GetPixelsUnsafe();
            byte[]? rgb = px.ToByteArray(PixelMapping.RGB);
            if (rgb is null || rgb.Length < w * h * 3)
                return new FeatureExtractResult(null, true);

            var metrics = PerceptualHasher.ComputeFromRgb24(rgb, w, h);
            return new FeatureExtractResult(metrics, false);
        }
        catch
        {
            return new FeatureExtractResult(null, true);
        }
    }

    private static string ComputePartialHash(string filePath, long fileSize)
    {
        try
        {
            using var fs = new FileStream(
                filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: PartialChunkSize, FileOptions.SequentialScan);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buf = new byte[PartialChunkSize];

            int readHead = fs.Read(buf, 0, buf.Length);
            if (readHead > 0) sha.AppendData(buf, 0, readHead);

            if (fileSize > PartialChunkSize)
            {
                long tailPos = Math.Max(PartialChunkSize, fileSize - PartialChunkSize);
                fs.Seek(tailPos, SeekOrigin.Begin);
                int readTail = fs.Read(buf, 0, buf.Length);
                if (readTail > 0) sha.AppendData(buf, 0, readTail);
            }

            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        catch
        {
            return "";
        }
    }

    public static string ComputeFileSha256(string filePath)
    {
        try
        {
            using var fs = new FileStream(
                filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 131072, FileOptions.SequentialScan);

            byte[] hash = SHA256.HashData(fs);
            return Convert.ToHexStringLower(hash);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Pairs companion files sharing the same folder & filename stem:
    /// - RAW + JPG/HEIC pairs
    /// - Live Photo (HEIC/JPG + short MOV <= 15MB)
    /// - Standard .xmp sidecar files
    /// </summary>
    private static void AttachCompanionPairs(List<OrganizerItem> items, HashSet<string> xmpPaths)
    {
        var byDirAndStem = new Dictionary<string, List<OrganizerItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            string stemKey = Path.Combine(it.DirectoryPath, Path.GetFileNameWithoutExtension(it.Name));
            if (!byDirAndStem.TryGetValue(stemKey, out var list))
            {
                list = [];
                byDirAndStem[stemKey] = list;
            }
            list.Add(it);

            // Attach matching .xmp sidecar (either photo.jpg.xmp or photo.xmp)
            string xmpFull = it.Path + ".xmp";
            string xmpStem = stemKey + ".xmp";
            if (xmpPaths.Contains(xmpFull)) it.CompanionPaths.Add(xmpFull);
            else if (xmpPaths.Contains(xmpStem)) it.CompanionPaths.Add(xmpStem);
        }

        foreach (var group in byDirAndStem.Values)
        {
            if (group.Count < 2) continue;

            var raws = group.Where(x => x.IsRaw).ToList();
            var images = group.Where(x => x.IsImage).ToList();
            var liveMovs = group.Where(x => x.IsVideo && x.Extension == "mov" && x.Size <= 15L * 1024 * 1024).ToList();

            // RAW + JPG pairing (bidirectional reference)
            if (raws.Count > 0 && images.Count > 0)
            {
                foreach (var r in raws)
                    foreach (var img in images)
                        if (!r.CompanionPaths.Contains(img.Path, StringComparer.OrdinalIgnoreCase))
                            r.CompanionPaths.Add(img.Path);

                foreach (var img in images)
                    foreach (var r in raws)
                        if (!img.CompanionPaths.Contains(r.Path, StringComparer.OrdinalIgnoreCase))
                            img.CompanionPaths.Add(r.Path);
            }

            // Live Photo HEIC/JPG + MOV pairing
            if (images.Count > 0 && liveMovs.Count > 0)
            {
                foreach (var img in images)
                    foreach (var mov in liveMovs)
                        if (!img.CompanionPaths.Contains(mov.Path, StringComparer.OrdinalIgnoreCase))
                            img.CompanionPaths.Add(mov.Path);
            }
        }
    }

    private static CachedFileRecord ToCacheRecord(OrganizerItem it, bool hasVisual = true) => new(
        Path: it.Path,
        Size: it.Size,
        MtimeTicks: it.LastWriteTime.Ticks,
        TakenAtTicks: it.TakenAt.Ticks,
        DateSource: it.DateSource,
        Kind: it.Kind,
        IsCorrupt: it.IsCorrupt,
        Width: it.Width,
        Height: it.Height,
        CameraMake: it.CameraMake,
        CameraModel: it.CameraModel,
        LensModel: it.LensModel,
        Latitude: it.Latitude,
        Longitude: it.Longitude,
        LocationName: it.LocationName,
        PartialHash: it.PartialHash,
        Sha256: it.Sha256,
        DHash: it.DHash,
        PHash: it.PHash,
        ColorSig: it.ColorSig,
        FocusScore: it.FocusScore,
        BrightnessMean: it.BrightnessMean,
        ExposureIssue: it.ExposureIssue,
        HasVisual: hasVisual);

    internal static List<string> NormalizeRootFolders(IReadOnlyList<string> sourceFolders)
    {
        var distinct = sourceFolders
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Select(p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length)
            .ToList();

        var roots = new List<string>(distinct.Count);
        foreach (string candidate in distinct)
        {
            bool coveredByParent = roots.Any(parent =>
                candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (!coveredByParent)
                roots.Add(candidate);
        }
        return roots;
    }
}
