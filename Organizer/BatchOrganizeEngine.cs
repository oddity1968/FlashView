using System.Text;

namespace FlashView.Organizer;

public enum OrganizeMode
{
    Copy = 0,
    Move = 1
}

public sealed class OrganizePlanOptions
{
    public required string DestinationRoot { get; init; }
    public OrganizeMode Mode { get; init; } = OrganizeMode.Copy;
    public string FolderTemplate { get; init; } = "{YYYY}/{YYYY-MM}";
    public string FilenameTemplate { get; init; } = "{Original}";
    public bool IncludeCompanions { get; init; } = true;
    public bool KeepLivePhotoWithPhotoOnFormatSplit { get; init; } = true;
    public double EventGapHours { get; init; } = 4.0;
}

public sealed class OrganizePlanEntry
{
    public required OrganizerItem Item { get; init; }
    public required string SourcePath { get; init; }
    public required string TargetPath { get; init; }
    public required OrganizeMode Mode { get; init; }
    public bool HadCollision { get; init; }
    public List<(string Source, string Target)> CompanionMappings { get; init; } = [];

    public bool IsNoOp => string.Equals(SourcePath, TargetPath, StringComparison.OrdinalIgnoreCase);
    public string ActionLabel => IsNoOp ? "유지" : (Mode == OrganizeMode.Move ? "이동" : "복사");
    public string SourceName => Path.GetFileName(SourcePath);
    public string TargetRelative { get; init; } = "";
    public string StatusNote => IsNoOp
        ? "경로 동일 (건너뜀)"
        : (HadCollision ? "충돌 자동 넘버링" : (CompanionMappings.Count > 0 ? $"+쌍 {CompanionMappings.Count}개 함께 처리" : "준비됨"));
}

public sealed class OrganizeExecutionResult
{
    public int Succeeded { get; init; }
    public int Skipped { get; init; }
    public int Failed { get; init; }
    public List<string> Errors { get; init; } = [];
    public OperationBatchRecord? Batch { get; init; }
}

/// <summary>
/// Dry-run planner, physical folder organizer, EXIF token batch renamer,
/// companion pair mover (RAW+JPG / Live Photo / XMP), date fixer, and full Undo/Rollback engine.
/// </summary>
public static class BatchOrganizeEngine
{
    public static readonly (string Label, string Template)[] FolderPresets =
    [
        ("연도 / 연-월  (2026/2026-08)", "{YYYY}/{YYYY-MM}"),
        ("연도 / 연-월 / 일  (2026/2026-08/2026-08-15)", "{YYYY}/{YYYY-MM}/{YYYY-MM-DD}"),
        ("연도 / 연-월 / 파일 형식  (2026/2026-08/RAW·사진·동영상)", "{YYYY}/{YYYY-MM}/{Type}"),
        ("파일 형식 / 연도 / 연-월  (RAW/2026/2026-08)", "{Type}/{YYYY}/{YYYY-MM}"),
        ("연도 / 확장자  (2026/ARW·JPG·MP4)", "{YYYY}/{Ext}"),
        ("연도 / 연-월_장소  (2026/2026-08_제주)", "{YYYY}/{YYYY-MM}_{Location}"),
        ("연도 / 자동 이벤트 세션  (2026/2026-08-15_Event01)", "{YYYY}/{Event}"),
        ("연도 / 카메라 기종  (2026/iPhone 16 Pro)", "{YYYY}/{Camera}"),
        ("폴더 유지 (현재 폴더에서 파일명만 변경)", "")
    ];

    public static readonly (string Label, string Template)[] FilenamePresets =
    [
        ("원본 파일명 유지", "{Original}"),
        ("촬영일시_순번  (2026-08-15_143022_001)", "{YYYY}-{MM}-{DD}_{HH}{mm}{ss}_{Seq3}"),
        ("촬영일시_카메라_순번  (20260815_143022_A7M4_001)", "{YYYYMMDD}_{HHmmss}_{Camera}_{Seq3}"),
        ("촬영일시_원본명  (2026-08-15_IMG_1234)", "{YYYY}-{MM}-{DD}_{Original}")
    ];

    /// <summary>
    /// Builds a complete dry-run preview without modifying a single file on disk.
    /// </summary>
    public static List<OrganizePlanEntry> BuildDryRunPlan(
        IReadOnlyList<OrganizerItem> items,
        OrganizePlanOptions options)
    {
        var plan = new List<OrganizePlanEntry>(items.Count);
        if (items.Count == 0) return plan;

        // Sort chronologically for deterministic sequence numbers and auto-event clustering
        var ordered = items.OrderBy(i => i.TakenAt).ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var eventNames = ComputeEventLabels(ordered, options.EventGapHours);

        var reservedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var perFolderSeq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        string destRoot = string.IsNullOrWhiteSpace(options.DestinationRoot)
            ? ""
            : Path.GetFullPath(options.DestinationRoot);

        bool splitByFormat = options.FolderTemplate.Contains("{Type}", StringComparison.OrdinalIgnoreCase) ||
                             options.FolderTemplate.Contains("{Ext}", StringComparison.OrdinalIgnoreCase);

        // Identify iPhone Live Photo .mov items paired with an image in the same batch
        var livePhotoMovsCarriedByImage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.IncludeCompanions && (!splitByFormat || options.KeepLivePhotoWithPhotoOnFormatSplit))
        {
            var imageStems = new HashSet<string>(
                ordered.Where(i => i.IsImage)
                       .Select(i => Path.Combine(i.DirectoryPath, Path.GetFileNameWithoutExtension(i.Name))),
                StringComparer.OrdinalIgnoreCase);

            foreach (var it in ordered)
            {
                if (it.IsVideo && it.Extension == "mov" && it.Size <= 15L * 1024 * 1024)
                {
                    string stemKey = Path.Combine(it.DirectoryPath, Path.GetFileNameWithoutExtension(it.Name));
                    if (imageStems.Contains(stemKey))
                        livePhotoMovsCarriedByImage.Add(it.Path);
                }
            }
        }

        foreach (var item in ordered)
        {
            if (livePhotoMovsCarriedByImage.Contains(item.Path))
                continue;
            string eventLabel = eventNames[item];
            string targetDir;
            if (string.IsNullOrWhiteSpace(options.FolderTemplate))
            {
                targetDir = string.IsNullOrWhiteSpace(destRoot) ? item.DirectoryPath : destRoot;
            }
            else
            {
                string relDir = ExpandTemplate(options.FolderTemplate, item, eventLabel, seq: 1, isPath: true);
                string root = string.IsNullOrWhiteSpace(destRoot) ? item.DirectoryPath : destRoot;
                targetDir = Path.Combine(root, relDir);
            }

            perFolderSeq.TryGetValue(targetDir, out int seq);
            seq++;
            perFolderSeq[targetDir] = seq;

            string ext = Path.GetExtension(item.Name);
            string stem = ExpandTemplate(
                string.IsNullOrWhiteSpace(options.FilenameTemplate) ? "{Original}" : options.FilenameTemplate,
                item, eventLabel, seq, isPath: false);
            stem = SanitizeSegment(stem);
            if (string.IsNullOrWhiteSpace(stem))
                stem = Path.GetFileNameWithoutExtension(item.Name);

            string candidateTarget = Path.Combine(targetDir, stem + ext);
            bool hadCollision = false;

            bool isSameAsSource = string.Equals(candidateTarget, item.Path, StringComparison.OrdinalIgnoreCase);
            if (!isSameAsSource)
            {
                int dupCounter = 1;
                while (reservedTargets.Contains(candidateTarget) ||
                       (File.Exists(candidateTarget) && !string.Equals(candidateTarget, item.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    hadCollision = true;
                    candidateTarget = Path.Combine(targetDir, $"{stem}_{dupCounter++:D2}{ext}");
                }
            }

            reservedTargets.Add(candidateTarget);

            // Companion files (e.g., .xmp, Live Photo .mov, paired RAW/JPG)
            // When splitting folders by {Type} or {Ext}, .xmp always follows primary, and Live Photo .mov follows if KeepLivePhotoWithPhotoOnFormatSplit is true
            var compMappings = new List<(string Source, string Target)>();
            if (options.IncludeCompanions && item.CompanionPaths.Count > 0)
            {
                string targetStem = Path.GetFileNameWithoutExtension(candidateTarget);
                foreach (string compSrc in item.CompanionPaths)
                {
                    if (!File.Exists(compSrc)) continue;
                    string compExt = Path.GetExtension(compSrc);
                    bool isXmp = compExt.Equals(".xmp", StringComparison.OrdinalIgnoreCase);
                    bool isCarriedLiveMov = livePhotoMovsCarriedByImage.Contains(compSrc);

                    if (splitByFormat && !isXmp && !isCarriedLiveMov)
                        continue;

                    // Skip if companion is also in the primary ordered item list (unless it's a Live Photo .mov delegated to this image)
                    if (!isCarriedLiveMov && ordered.Any(o => string.Equals(o.Path, compSrc, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string compTarget = Path.Combine(targetDir, targetStem + compExt);
                    if (!string.Equals(compSrc, compTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        int cc = 1;
                        while (reservedTargets.Contains(compTarget) || File.Exists(compTarget))
                            compTarget = Path.Combine(targetDir, $"{targetStem}_{cc++:D2}{compExt}");
                        reservedTargets.Add(compTarget);
                        compMappings.Add((compSrc, compTarget));
                    }
                }
            }

            string displayRel = !string.IsNullOrWhiteSpace(destRoot) &&
                                candidateTarget.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase)
                ? candidateTarget[destRoot.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : candidateTarget;

            plan.Add(new OrganizePlanEntry
            {
                Item = item,
                SourcePath = item.Path,
                TargetPath = candidateTarget,
                Mode = options.Mode,
                HadCollision = hadCollision,
                CompanionMappings = compMappings,
                TargetRelative = displayRel
            });
        }

        return plan;
    }

    public static async Task<OrganizeExecutionResult> ExecutePlanAsync(
        IReadOnlyList<OrganizePlanEntry> plan,
        OrganizerCacheDb? cacheDb,
        string description,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            int succeeded = 0, skipped = 0, failed = 0;
            var errors = new List<string>();
            var journalEntries = new List<OperationEntryRecord>();
            var movedPairsForDb = new List<(string OldPath, string NewPath)>();

            int total = plan.Count;
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = plan[i];

                if (entry.IsNoOp)
                {
                    skipped++;
                    progress?.Report((i + 1, total));
                    continue;
                }

                try
                {
                    string? targetDir = Path.GetDirectoryName(entry.TargetPath);
                    if (!string.IsNullOrEmpty(targetDir))
                        Directory.CreateDirectory(targetDir);

                    if (entry.Mode == OrganizeMode.Move)
                    {
                        File.Move(entry.SourcePath, entry.TargetPath);
                        journalEntries.Add(new OperationEntryRecord("move", entry.SourcePath, entry.TargetPath));
                        movedPairsForDb.Add((entry.SourcePath, entry.TargetPath));
                        entry.Item.Path = entry.TargetPath;
                        entry.Item.Name = Path.GetFileName(entry.TargetPath);
                    }
                    else
                    {
                        File.Copy(entry.SourcePath, entry.TargetPath, overwrite: false);
                        journalEntries.Add(new OperationEntryRecord("copy", entry.SourcePath, entry.TargetPath));
                    }

                    // Process companions
                    var updatedCompanions = new List<string>();
                    foreach (var (compSrc, compDst) in entry.CompanionMappings)
                    {
                        try
                        {
                            if (!File.Exists(compSrc)) continue;
                            if (entry.Mode == OrganizeMode.Move)
                            {
                                File.Move(compSrc, compDst);
                                journalEntries.Add(new OperationEntryRecord("move", compSrc, compDst));
                                updatedCompanions.Add(compDst);
                            }
                            else
                            {
                                File.Copy(compSrc, compDst, overwrite: false);
                                journalEntries.Add(new OperationEntryRecord("copy", compSrc, compDst));
                                updatedCompanions.Add(compSrc);
                            }
                        }
                        catch (Exception cex)
                        {
                            errors.Add($"쌍 파일 오류 ({Path.GetFileName(compSrc)}): {cex.Message}");
                        }
                    }

                    if (entry.Mode == OrganizeMode.Move && updatedCompanions.Count > 0)
                        entry.Item.CompanionPaths = updatedCompanions;

                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{entry.SourceName}: {ex.Message}");
                }

                if ((i + 1) % 10 == 0 || i + 1 == total)
                    progress?.Report((i + 1, total));
            }

            OperationBatchRecord? batch = null;
            if (journalEntries.Count > 0)
            {
                batch = new OperationBatchRecord(
                    BatchId: Guid.NewGuid().ToString("N")[..12],
                    ExecutedAt: DateTime.Now,
                    Description: description,
                    IsUndone: false,
                    Entries: journalEntries);

                cacheDb?.RecordOperationBatch(batch);
                if (movedPairsForDb.Count > 0)
                    cacheDb?.UpdateMovedPaths(movedPairsForDb);
            }

            return new OrganizeExecutionResult
            {
                Succeeded = succeeded,
                Skipped = skipped,
                Failed = failed,
                Errors = errors,
                Batch = batch
            };
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rolls back a previously executed batch (Move, Copy, Rename, or Date Shift) in reverse order.
    /// Cleans up newly created empty directories automatically.
    /// </summary>
    public static async Task<(int Restored, int Failed, List<string> Errors)> UndoBatchAsync(
        OperationBatchRecord batch,
        OrganizerCacheDb? cacheDb,
        IList<OrganizerItem>? liveItems = null)
    {
        return await Task.Run(() =>
        {
            int restored = 0, failed = 0;
            var errors = new List<string>();
            var dirsToPrune = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dbReverseMoves = new List<(string OldPath, string NewPath)>();

            var itemByPath = liveItems?
                .GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            for (int i = batch.Entries.Count - 1; i >= 0; i--)
            {
                var op = batch.Entries[i];
                try
                {
                    if (op.Action is "move" or "rename")
                    {
                        if (!File.Exists(op.TargetPath))
                        {
                            errors.Add($"되돌릴 파일 없음: {op.TargetPath}");
                            failed++;
                            continue;
                        }
                        string? srcDir = Path.GetDirectoryName(op.SourcePath);
                        if (!string.IsNullOrEmpty(srcDir))
                            Directory.CreateDirectory(srcDir);

                        File.Move(op.TargetPath, op.SourcePath);
                        dbReverseMoves.Add((op.TargetPath, op.SourcePath));

                        string? dstDir = Path.GetDirectoryName(op.TargetPath);
                        if (!string.IsNullOrEmpty(dstDir))
                            dirsToPrune.Add(dstDir);

                        if (itemByPath is not null && itemByPath.TryGetValue(op.TargetPath, out var item))
                        {
                            item.Path = op.SourcePath;
                            item.Name = Path.GetFileName(op.SourcePath);
                        }
                        restored++;
                    }
                    else if (op.Action == "copy")
                    {
                        if (File.Exists(op.TargetPath) && File.Exists(op.SourcePath))
                        {
                            File.Delete(op.TargetPath);
                            string? dstDir = Path.GetDirectoryName(op.TargetPath);
                            if (!string.IsNullOrEmpty(dstDir))
                                dirsToPrune.Add(dstDir);
                            restored++;
                        }
                    }
                    else if (op.Action == "set_time" && op.OriginalMtimeTicks.HasValue)
                    {
                        if (File.Exists(op.SourcePath))
                        {
                            var origDt = new DateTime(op.OriginalMtimeTicks.Value, DateTimeKind.Local);
                            File.SetLastWriteTime(op.SourcePath, origDt);
                            if (itemByPath is not null && itemByPath.TryGetValue(op.SourcePath, out var item))
                            {
                                item.TakenAt = origDt;
                                item.NotifyMetadataChanged();
                            }
                            restored++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{Path.GetFileName(op.TargetPath)}: {ex.Message}");
                }
            }

            // Clean up empty directories created during organize
            foreach (string dir in dirsToPrune.OrderByDescending(d => d.Length))
            {
                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch { }
            }

            if (dbReverseMoves.Count > 0)
                cacheDb?.UpdateMovedPaths(dbReverseMoves);
            cacheDb?.MarkBatchUndone(batch.BatchId);

            return (restored, failed, errors);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Repairs file timestamps from parsed filename dates or shifts timestamps by a timezone offset,
    /// recording every change into the Undo journal.
    /// </summary>
    public static async Task<OrganizeExecutionResult> RepairOrShiftTimestampsAsync(
        IReadOnlyList<OrganizerItem> items,
        TimeSpan? shiftOffset,
        bool syncParsedFilenameDates,
        OrganizerCacheDb? cacheDb)
    {
        return await Task.Run(() =>
        {
            int succeeded = 0, skipped = 0, failed = 0;
            var errors = new List<string>();
            var entries = new List<OperationEntryRecord>();

            foreach (var it in items)
            {
                try
                {
                    if (!File.Exists(it.Path)) { skipped++; continue; }

                    DateTime currentMtime = File.GetLastWriteTime(it.Path);
                    DateTime? newTime = null;

                    if (shiftOffset.HasValue && shiftOffset.Value != TimeSpan.Zero)
                    {
                        newTime = it.TakenAt + shiftOffset.Value;
                    }
                    else if (syncParsedFilenameDates && it.DateSource == "filename")
                    {
                        newTime = it.TakenAt;
                    }

                    if (!newTime.HasValue || Math.Abs((newTime.Value - currentMtime).TotalSeconds) < 1.0)
                    {
                        skipped++;
                        continue;
                    }

                    File.SetLastWriteTime(it.Path, newTime.Value);
                    it.TakenAt = newTime.Value;
                    it.NotifyMetadataChanged();

                    entries.Add(new OperationEntryRecord(
                        "set_time", it.Path, it.Path,
                        OriginalMtimeTicks: currentMtime.Ticks,
                        NewMtimeTicks: newTime.Value.Ticks));
                    succeeded++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add($"{it.Name}: {ex.Message}");
                }
            }

            OperationBatchRecord? batch = null;
            if (entries.Count > 0)
            {
                string desc = shiftOffset.HasValue && shiftOffset.Value != TimeSpan.Zero
                    ? $"시간 시프트 ({(shiftOffset.Value.TotalHours >= 0 ? "+" : "")}{shiftOffset.Value.TotalHours:F1}h)"
                    : "파일명 기준 날짜 복구";

                batch = new OperationBatchRecord(
                    Guid.NewGuid().ToString("N")[..12],
                    DateTime.Now,
                    desc,
                    false,
                    entries);
                cacheDb?.RecordOperationBatch(batch);
            }

            return new OrganizeExecutionResult
            {
                Succeeded = succeeded,
                Skipped = skipped,
                Failed = failed,
                Errors = errors,
                Batch = batch
            };
        }).ConfigureAwait(false);
    }

    private static Dictionary<OrganizerItem, string> ComputeEventLabels(List<OrganizerItem> ordered, double gapHours)
    {
        var map = new Dictionary<OrganizerItem, string>(ordered.Count);
        if (ordered.Count == 0) return map;

        double gapSeconds = Math.Max(0.5, gapHours) * 3600.0;
        int eventIndex = 1;
        DateTime eventStart = ordered[0].TakenAt;
        DateTime prevTime = ordered[0].TakenAt;

        var currentGroup = new List<OrganizerItem>();
        void FlushGroup()
        {
            if (currentGroup.Count == 0) return;
            string? topLoc = currentGroup
                .Where(x => x.HasLocation)
                .GroupBy(x => x.LocationName)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key.Split('·').Last().Trim())
                .FirstOrDefault();

            string label = string.IsNullOrWhiteSpace(topLoc)
                ? $"{eventStart:yyyy-MM-dd}_Event{eventIndex:D2}"
                : $"{eventStart:yyyy-MM-dd}_{topLoc}_Event{eventIndex:D2}";

            foreach (var x in currentGroup)
                map[x] = label;
            currentGroup.Clear();
        }

        foreach (var it in ordered)
        {
            if (currentGroup.Count > 0 && (it.TakenAt - prevTime).TotalSeconds > gapSeconds)
            {
                FlushGroup();
                eventIndex++;
                eventStart = it.TakenAt;
            }
            currentGroup.Add(it);
            prevTime = it.TakenAt;
        }
        FlushGroup();

        return map;
    }

    private static string ExpandTemplate(string template, OrganizerItem it, string eventLabel, int seq, bool isPath)
    {
        string camera = string.IsNullOrWhiteSpace(it.CameraModel) ? "UnknownCamera" : it.CameraModel;
        string location = string.IsNullOrWhiteSpace(it.LocationName)
            ? "NoLocation"
            : it.LocationName.Split('·').Last().Trim();
        string origStem = Path.GetFileNameWithoutExtension(it.Name);
        string typeLabel = it.Kind switch
        {
            "raw" => "RAW",
            "video" => "동영상",
            _ => "사진"
        };
        string extUpper = string.IsNullOrWhiteSpace(it.Extension) ? "FILE" : it.Extension.ToUpperInvariant();

        string expanded = template
            .Replace("{YYYY}", it.TakenAt.ToString("yyyy"), StringComparison.OrdinalIgnoreCase)
            .Replace("{MM}", it.TakenAt.ToString("MM"), StringComparison.OrdinalIgnoreCase)
            .Replace("{DD}", it.TakenAt.ToString("dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{YYYY-MM}", it.TakenAt.ToString("yyyy-MM"), StringComparison.OrdinalIgnoreCase)
            .Replace("{YYYY-MM-DD}", it.TakenAt.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{YYYYMMDD}", it.TakenAt.ToString("yyyyMMdd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{HH}", it.TakenAt.ToString("HH"), StringComparison.OrdinalIgnoreCase)
            .Replace("{mm}", it.TakenAt.ToString("mm"), StringComparison.Ordinal)
            .Replace("{ss}", it.TakenAt.ToString("ss"), StringComparison.OrdinalIgnoreCase)
            .Replace("{HHmmss}", it.TakenAt.ToString("HHmmss"), StringComparison.OrdinalIgnoreCase)
            .Replace("{Camera}", SanitizeSegment(camera), StringComparison.OrdinalIgnoreCase)
            .Replace("{Location}", SanitizeSegment(location), StringComparison.OrdinalIgnoreCase)
            .Replace("{Event}", SanitizeSegment(eventLabel), StringComparison.OrdinalIgnoreCase)
            .Replace("{Type}", SanitizeSegment(typeLabel), StringComparison.OrdinalIgnoreCase)
            .Replace("{Ext}", SanitizeSegment(extUpper), StringComparison.OrdinalIgnoreCase)
            .Replace("{Original}", origStem, StringComparison.OrdinalIgnoreCase)
            .Replace("{Seq3}", seq.ToString("D3"), StringComparison.OrdinalIgnoreCase)
            .Replace("{Seq4}", seq.ToString("D4"), StringComparison.OrdinalIgnoreCase);

        if (!isPath)
            return SanitizeSegment(expanded);

        string[] segments = expanded.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
            segments[i] = SanitizeSegment(segments[i]);

        return Path.Combine(segments);
    }

    private static string SanitizeSegment(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append('_');
            else
                sb.Append(c);
        }
        return sb.ToString().Trim().TrimEnd('.');
    }
}
