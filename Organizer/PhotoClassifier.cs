using System.Numerics;

namespace FlashView.Organizer;

/// <summary>
/// Pure classification logic ported 1:1 from reference-viewerapp/src-tauri/src/classifier.rs.
/// Never touches the filesystem.
/// </summary>
public static class PhotoClassifier
{
    public const string ExactDuplicateCategory = "_삭제후보/완전중복";
    public const string SimilarPhotoCategory = "_삭제후보/유사사진";

    public static void Classify(
        IList<OrganizerItem> items,
        uint similarThreshold = 5,
        long largeVideoMb = 500)
    {
        // Reset previous virtual classification state so re-classification is idempotent
        foreach (var it in items)
        {
            it.Category = "";
            it.Reason = "";
            it.Flags.Clear();
        }

        long largeVideoBytes = largeVideoMb * 1024L * 1024L;

        // 0) Flags: screenshot heuristic & large video (>500MB)
        foreach (var it in items)
        {
            string lower = it.Name.ToLowerInvariant();
            if (lower.Contains("screenshot", StringComparison.Ordinal) ||
                lower.Contains("스크린샷", StringComparison.Ordinal))
            {
                it.Flags.Add("screenshot");
            }

            if (it.Kind == "video" && it.Size > largeVideoBytes)
            {
                it.Flags.Add("large_video");
            }
        }

        // 1) Exact duplicates: identical SHA-256 keeps first item as representative
        var seenSha = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.Sha256))
                continue;

            if (seenSha.TryGetValue(it.Sha256, out string? repName))
            {
                it.Category = ExactDuplicateCategory;
                it.Reason = $"완전 중복 대표: {repName}";
            }
            else
            {
                seenSha[it.Sha256] = it.Name;
            }
        }

        // 2) Similar photos: compare aHash only among photos within 1 day (86,400s) using Union-Find
        var reps = new List<int>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (string.IsNullOrEmpty(items[i].Category) && items[i].AHash.HasValue)
                reps.Add(i);
        }

        var parent = new Dictionary<int, int>(reps.Count);
        foreach (int idx in reps)
            parent[idx] = idx;

        static int Find(Dictionary<int, int> parentMap, int x)
        {
            while (parentMap[x] != x)
            {
                int p = parentMap[parentMap[x]];
                parentMap[x] = p;
                x = p;
            }
            return x;
        }

        var order = new List<int>(reps);
        order.Sort((a, b) => items[a].TakenAt.CompareTo(items[b].TakenAt));

        for (int pos = 0; pos < order.Count; pos++)
        {
            int i = order[pos];
            ulong hashI = items[i].AHash!.Value;
            DateTime timeI = items[i].TakenAt;

            for (int next = pos + 1; next < order.Count; next++)
            {
                int j = order[next];
                if ((items[j].TakenAt - timeI).TotalSeconds > 86_400.0)
                    break;

                uint dist = (uint)BitOperations.PopCount(hashI ^ items[j].AHash!.Value);
                if (dist <= similarThreshold)
                {
                    int pi = Find(parent, i);
                    int pj = Find(parent, j);
                    if (pi != pj)
                        parent[pj] = pi;
                }
            }
        }

        var groups = new Dictionary<int, List<int>>();
        foreach (int idx in reps)
        {
            int root = Find(parent, idx);
            if (!groups.TryGetValue(root, out var list))
            {
                list = [];
                groups[root] = list;
            }
            list.Add(idx);
        }

        foreach (var group in groups.Values)
        {
            if (group.Count < 2)
                continue;

            // Representative: highest sharpness first, then largest file size on tie
            int best = group[0];
            for (int k = 1; k < group.Count; k++)
            {
                int cand = group[k];
                int cmp = items[cand].Sharpness.CompareTo(items[best].Sharpness);
                if (cmp > 0 || (cmp == 0 && items[cand].Size > items[best].Size))
                {
                    best = cand;
                }
            }

            string bestName = items[best].Name;
            foreach (int idx in group)
            {
                if (idx != best)
                {
                    items[idx].Category = SimilarPhotoCategory;
                    items[idx].Reason = $"유사 그룹 대표: {bestName}";
                }
            }
        }

        // 3) Remaining items: virtual year groups
        foreach (var it in items)
        {
            if (!string.IsNullOrEmpty(it.Category))
                continue;

            it.Category = $"{it.TakenAt.Year}년";
            it.Reason = "대표/단독 파일";
        }
    }

    public static List<OrganizerGroupSummary> SummarizeGroups(IEnumerable<OrganizerItem> items)
    {
        var map = new SortedDictionary<string, (int Count, long Bytes)>(StringComparer.Ordinal);
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.Category)) continue;
            if (map.TryGetValue(it.Category, out var cur))
                map[it.Category] = (cur.Count + 1, cur.Bytes + it.Size);
            else
                map[it.Category] = (1, it.Size);
        }

        return map
            .Select(kv => new OrganizerGroupSummary
            {
                Category = kv.Key,
                Count = kv.Value.Count,
                Bytes = kv.Value.Bytes
            })
            .OrderBy(g => g.IsDeleteCandidate ? 1 : 0)
            .ToList();
    }
}
