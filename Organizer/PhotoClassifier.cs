namespace FlashView.Organizer;

public sealed class ClassificationOptions
{
    /// <summary>Combined dHash/pHash threshold (0..18). Default 8.</summary>
    public int SimilarityThreshold { get; set; } = 8;

    /// <summary>Compare similar/resized photos across different dates too (not just within 24h).</summary>
    public bool CrossDateSimilarity { get; set; } = true;

    /// <summary>Max seconds between consecutive frames to qualify as a continuous burst stack.</summary>
    public double BurstWindowSeconds { get; set; } = 3.0;

    /// <summary>Laplacian variance below this value flags a photo as blurry/out-of-focus.</summary>
    public double BlurryFocusThreshold { get; set; } = 42.0;

    /// <summary>Videos larger than this (MB) receive the large_video flag.</summary>
    public long LargeVideoMb { get; set; } = 500;
}

public sealed class ClassificationResult
{
    public List<DuplicateCluster> ExactClusters { get; init; } = [];
    public List<DuplicateCluster> BurstClusters { get; init; } = [];
    public List<DuplicateCluster> SimilarClusters { get; init; } = [];
    public List<DuplicateCluster> AllClusters { get; init; } = [];
    public List<OrganizerNavNode> NavNodes { get; init; } = [];
}

/// <summary>
/// Pure in-memory classification, multi-band perceptual clustering, burst stacking,
/// junk detection, hero scoring, and multi-dimensional navigation tree generator.
/// Never touches the filesystem.
/// </summary>
public static class PhotoClassifier
{
    public const string ExactDuplicateCategory = "_삭제후보/완전중복";
    public const string SimilarPhotoCategory = "_삭제후보/유사사진";
    public const string BurstPhotoCategory = "_삭제후보/연사후보";

    public static ClassificationResult Classify(
        IList<OrganizerItem> items,
        ClassificationOptions? options = null)
    {
        options ??= new ClassificationOptions();

        // 0) Reset virtual classification state
        foreach (var it in items)
        {
            it.Category = "";
            it.Reason = "";
            it.Flags.Clear();
            it.ClusterId = 0;
            it.ClusterKind = ClusterKind.None;
            it.IsClusterRepresentative = false;
            it.ClusterDistance = 0;
            it.IsChecked = false;
        }

        long largeVideoBytes = options.LargeVideoMb * 1024L * 1024L;

        // 1) Smart Quality & Junk Flags
        foreach (var it in items)
        {
            DetectFlags(it, options, largeVideoBytes);
        }

        int nextClusterId = 1;
        var exactClusters = new List<DuplicateCluster>();
        var burstClusters = new List<DuplicateCluster>();
        var similarClusters = new List<DuplicateCluster>();

        // 2) Exact Duplicates (identical Size + SHA-256)
        var exactGroups = items
            .Where(i => !string.IsNullOrEmpty(i.Sha256) && i.Size > 0)
            .GroupBy(i => (i.Size, i.Sha256))
            .Where(g => g.Count() >= 2);

        var exactDuplicateNonHeroes = new HashSet<OrganizerItem>();

        foreach (var grp in exactGroups)
        {
            var members = grp.ToList();
            OrderByHeroScore(members);
            var hero = members[0];
            int cid = nextClusterId++;

            var cluster = new DuplicateCluster
            {
                ClusterId = cid,
                Kind = ClusterKind.ExactDuplicate,
                Items = members,
                Representative = hero
            };

            ApplyClusterMetadata(cluster, ExactDuplicateCategory, "완전 중복 대표");
            exactClusters.Add(cluster);

            for (int k = 1; k < members.Count; k++)
                exactDuplicateNonHeroes.Add(members[k]);
        }

        // 3) Burst & Perceptual Similar Clustering among non-exact-duplicate visual items
        var visualCandidates = new List<OrganizerItem>(items.Count);
        foreach (var it in items)
        {
            if (exactDuplicateNonHeroes.Contains(it)) continue;
            if (it.DHash.HasValue && it.PHash.HasValue && !it.IsCorrupt)
                visualCandidates.Add(it);
        }

        int n = visualCandidates.Count;
        if (n >= 2)
        {
            int[] parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;

            static int Find(int[] p, int x)
            {
                while (p[x] != x)
                {
                    p[x] = p[p[x]];
                    x = p[x];
                }
                return x;
            }

            static void Union(int[] p, int a, int b)
            {
                int ra = Find(p, a);
                int rb = Find(p, b);
                if (ra != rb) p[rb] = ra;
            }

            // Sort by TakenAt for fast temporal sliding window
            visualCandidates.Sort((a, b) => a.TakenAt.CompareTo(b.TakenAt));

            // 3a) Temporal window pass (catches bursts & same-day similar shots reliably)
            int burstThreshold = Math.Max(options.SimilarityThreshold + 3, 10);
            for (int i = 0; i < n; i++)
            {
                var a = visualCandidates[i];
                for (int j = i + 1; j < n; j++)
                {
                    var b = visualCandidates[j];
                    double dt = (b.TakenAt - a.TakenAt).TotalSeconds;
                    if (dt > 86_400.0) break;

                    int dist = PerceptualHasher.CombinedDistance(
                        a.DHash!.Value, a.PHash!.Value, a.ColorSig,
                        b.DHash!.Value, b.PHash!.Value, b.ColorSig);

                    int limit = dt <= options.BurstWindowSeconds ? burstThreshold : options.SimilarityThreshold;
                    if (dist <= limit)
                    {
                        Union(parent, i, j);
                    }
                }
            }

            // 3b) Cross-date multi-band index pass (catches resized/recompressed copies across any dates in near-O(N))
            if (options.CrossDateSimilarity)
            {
                if (n <= 1800)
                {
                    // Exact all-pairs for small/medium folders (<2ms in .NET 10!)
                    for (int i = 0; i < n; i++)
                    {
                        var a = visualCandidates[i];
                        for (int j = i + 1; j < n; j++)
                        {
                            if (Find(parent, i) == Find(parent, j)) continue;
                            var b = visualCandidates[j];
                            int dist = PerceptualHasher.CombinedDistance(
                                a.DHash!.Value, a.PHash!.Value, a.ColorSig,
                                b.DHash!.Value, b.PHash!.Value, b.ColorSig);
                            if (dist <= options.SimilarityThreshold)
                                Union(parent, i, j);
                        }
                    }
                }
                else
                {
                    // 4-band 16-bit LSH index on both PHash and DHash for 10,000+ photo scalability
                    var buckets = new Dictionary<uint, List<int>>(n * 4);
                    for (int i = 0; i < n; i++)
                    {
                        ulong ph = visualCandidates[i].PHash!.Value;
                        ulong dh = visualCandidates[i].DHash!.Value;
                        for (int band = 0; band < 4; band++)
                        {
                            uint keyP = ((uint)band << 16) | (uint)((ph >> (band * 16)) & 0xFFFF);
                            AddBucket(buckets, keyP, i);
                            uint keyD = ((uint)(band + 4) << 16) | (uint)((dh >> (band * 16)) & 0xFFFF);
                            AddBucket(buckets, keyD, i);
                        }
                    }

                    foreach (var bucket in buckets.Values)
                    {
                        if (bucket.Count < 2 || bucket.Count > 500) continue;
                        for (int bi = 0; bi < bucket.Count; bi++)
                        {
                            int i = bucket[bi];
                            var a = visualCandidates[i];
                            for (int bj = bi + 1; bj < bucket.Count; bj++)
                            {
                                int j = bucket[bj];
                                if (Find(parent, i) == Find(parent, j)) continue;
                                var b = visualCandidates[j];
                                int dist = PerceptualHasher.CombinedDistance(
                                    a.DHash!.Value, a.PHash!.Value, a.ColorSig,
                                    b.DHash!.Value, b.PHash!.Value, b.ColorSig);
                                if (dist <= options.SimilarityThreshold)
                                    Union(parent, i, j);
                            }
                        }
                    }
                }
            }

            // Build connected components
            var compMap = new Dictionary<int, List<OrganizerItem>>();
            for (int i = 0; i < n; i++)
            {
                int root = Find(parent, i);
                if (!compMap.TryGetValue(root, out var list))
                {
                    list = [];
                    compMap[root] = list;
                }
                list.Add(visualCandidates[i]);
            }

            foreach (var members in compMap.Values)
            {
                if (members.Count < 2) continue;

                // Determine if this cluster is a rapid-fire Burst vs general Similar group
                DateTime minT = members.Min(m => m.TakenAt);
                DateTime maxT = members.Max(m => m.TakenAt);
                bool isBurst = (maxT - minT).TotalSeconds <= Math.Max(options.BurstWindowSeconds * members.Count, 10.0)
                               && members.All(m => m.DateSource == "exif");

                OrderByHeroScore(members);
                var hero = members[0];
                int cid = nextClusterId++;
                var kind = isBurst ? ClusterKind.Burst : ClusterKind.Similar;

                // Record distance relative to hero
                foreach (var m in members)
                {
                    m.ClusterDistance = ReferenceEquals(m, hero)
                        ? 0
                        : PerceptualHasher.CombinedDistance(
                            hero.DHash!.Value, hero.PHash!.Value, hero.ColorSig,
                            m.DHash!.Value, m.PHash!.Value, m.ColorSig);
                }

                var cluster = new DuplicateCluster
                {
                    ClusterId = cid,
                    Kind = kind,
                    Items = members,
                    Representative = hero
                };

                if (isBurst)
                {
                    ApplyClusterMetadata(cluster, BurstPhotoCategory, "연사 베스트 컷");
                    burstClusters.Add(cluster);
                }
                else
                {
                    ApplyClusterMetadata(cluster, SimilarPhotoCategory, "유사 그룹 대표");
                    similarClusters.Add(cluster);
                }
            }
        }

        // 4) Remaining standalone items get Year category
        foreach (var it in items)
        {
            if (string.IsNullOrEmpty(it.Category))
            {
                it.Category = $"{it.TakenAt.Year}년";
                it.Reason = it.IsInReferenceFolder ? "마스터 보호 파일" : "대표/단독 파일";
            }
            it.NotifyMetadataChanged();
        }

        exactClusters.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
        burstClusters.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
        similarClusters.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));

        var allClusters = new List<DuplicateCluster>(exactClusters.Count + burstClusters.Count + similarClusters.Count);
        allClusters.AddRange(exactClusters);
        allClusters.AddRange(burstClusters);
        allClusters.AddRange(similarClusters);

        var navNodes = BuildNavigationNodes(items, exactClusters, burstClusters, similarClusters);

        return new ClassificationResult
        {
            ExactClusters = exactClusters,
            BurstClusters = burstClusters,
            SimilarClusters = similarClusters,
            AllClusters = allClusters,
            NavNodes = navNodes
        };
    }

    /// <summary>
    /// Allows the user to swap which item in a duplicate/similar/burst cluster is the Hero (kept representative).
    /// </summary>
    public static void SwapRepresentative(DuplicateCluster cluster, OrganizerItem newHero)
    {
        if (!cluster.Items.Contains(newHero)) return;

        cluster.Items.Remove(newHero);
        cluster.Items.Insert(0, newHero);
        cluster.Representative = newHero;

        string cat = cluster.Kind switch
        {
            ClusterKind.ExactDuplicate => ExactDuplicateCategory,
            ClusterKind.Burst => BurstPhotoCategory,
            _ => SimilarPhotoCategory
        };
        string label = cluster.Kind switch
        {
            ClusterKind.ExactDuplicate => "완전 중복 대표",
            ClusterKind.Burst => "연사 베스트 컷",
            _ => "유사 그룹 대표"
        };

        ApplyClusterMetadata(cluster, cat, label);
        cluster.RefreshSummary();
    }

    private static void ApplyClusterMetadata(DuplicateCluster cluster, string deleteCategory, string repPrefix)
    {
        var hero = cluster.Representative;
        for (int i = 0; i < cluster.Items.Count; i++)
        {
            var item = cluster.Items[i];
            item.ClusterId = cluster.ClusterId;
            item.ClusterKind = cluster.Kind;
            if (ReferenceEquals(item, hero))
            {
                item.IsClusterRepresentative = true;
                item.IsChecked = false;
                item.Category = $"{item.TakenAt.Year}년";
                item.Reason = $"★ {repPrefix} ({cluster.Items.Count}장 중 베스트)";
            }
            else
            {
                item.IsClusterRepresentative = false;
                // Reference folder items are protected from auto-checking
                item.IsChecked = !item.IsInReferenceFolder;
                item.Category = deleteCategory;
                item.Reason = item.IsInReferenceFolder
                    ? $"🔒 기준 폴더 보호 · {repPrefix}: {hero.Name}"
                    : $"{repPrefix}: {hero.Name}";
            }
        }
    }

    private static void OrderByHeroScore(List<OrganizerItem> members)
    {
        members.Sort((a, b) => ComputeHeroScore(b).CompareTo(ComputeHeroScore(a)));
    }

    public static double ComputeHeroScore(OrganizerItem it)
    {
        double score = 0;
        if (it.IsInReferenceFolder) score += 1_000_000;
        if (it.PickStatus == PickStatus.Pick) score += 500_000;
        if (it.PickStatus == PickStatus.Reject) score -= 500_000;
        score += it.Rating * 50_000;
        if (it.IsRaw) score += 20_000;
        if (it.DateSource == "exif") score += 5_000;
        if (it.ExposureIssue != ExposureIssue.None) score -= 3_000;
        if (it.HasBlinkSuspect) score -= 35_000;
        if (it.FaceCount > 0 && it.FaceFocusScore > 0)
            score += Math.Min(it.FaceFocusScore, 5000.0) * 6.0;
        score += Math.Min(it.FocusScore, 5000.0) * 8.0;
        double megapixels = (it.Width * (double)it.Height) / 1_000_000.0;
        score += megapixels * 800.0;
        score += (it.Size / (1024.0 * 1024.0)) * 20.0;
        return score;
    }

    private static void DetectFlags(OrganizerItem it, ClassificationOptions opt, long largeVideoBytes)
    {
        string lower = it.Name.ToLowerInvariant();

        if (it.IsCorrupt)
            it.Flags.Add("corrupt");

        // Screenshot heuristic: filename match OR PNG without camera EXIF matching typical screen sizes
        bool nameScreenshot = lower.Contains("screenshot", StringComparison.Ordinal) ||
                              lower.Contains("스크린샷", StringComparison.Ordinal) ||
                              lower.StartsWith("화면 캡처", StringComparison.Ordinal) ||
                              lower.StartsWith("screen shot", StringComparison.Ordinal);
        bool shapeScreenshot = it.Extension == "png" &&
                               string.IsNullOrEmpty(it.CameraModel) &&
                               it.Width >= 720 && it.Height >= 720 &&
                               (it.Width == 1920 || it.Width == 2560 || it.Width == 1440 || it.Width == 1080 ||
                                it.Height == 1080 || it.Height == 1440 || it.Height == 2340 || it.Height == 2532 || it.Height == 2796);
        if (nameScreenshot || shapeScreenshot)
            it.Flags.Add("screenshot");

        // Messenger recompressed / low-res photo heuristic
        bool messengerName = lower.StartsWith("kakaotalk_", StringComparison.Ordinal) ||
                             lower.StartsWith("line_", StringComparison.Ordinal) ||
                             lower.Contains("whatsapp", StringComparison.Ordinal) ||
                             lower.StartsWith("band_", StringComparison.Ordinal);
        if (messengerName || (it.IsImage && string.IsNullOrEmpty(it.CameraModel) && it.DateSource != "exif" && it.Width > 0 && Math.Max(it.Width, it.Height) <= 1280 && !it.HasScreenshotFlag))
            it.Flags.Add("messenger_lowres");

        if (it.IsVideo && it.Size > largeVideoBytes)
            it.Flags.Add("large_video");

        if (it.IsImageOrRaw && !it.IsCorrupt && it.FocusScore > 0 && it.FocusScore < opt.BlurryFocusThreshold && !it.HasScreenshotFlag)
            it.Flags.Add("blurry");

        if (it.IsImageOrRaw && !it.IsCorrupt && it.ExposureIssue != ExposureIssue.None && !it.HasScreenshotFlag)
            it.Flags.Add("exposure_bad");

        if (it.DateSource != "exif")
            it.Flags.Add("no_exif");
    }

    private static List<OrganizerNavNode> BuildNavigationNodes(
        IList<OrganizerItem> items,
        List<DuplicateCluster> exactClusters,
        List<DuplicateCluster> burstClusters,
        List<DuplicateCluster> similarClusters)
    {
        var nodes = new List<OrganizerNavNode>
        {
            new()
            {
                Key = "all",
                Section = "all",
                Icon = "📚",
                Title = "전체 사진·영상",
                Count = items.Count,
                Bytes = items.Sum(i => i.Size)
            }
        };

        void AddSmart(string key, string icon, string title, Func<OrganizerItem, bool> pred, bool warning = false)
        {
            var matched = items.Where(pred).ToList();
            if (matched.Count == 0) return;
            nodes.Add(new OrganizerNavNode
            {
                Key = key,
                Section = "smart",
                Icon = icon,
                Title = title,
                Count = matched.Count,
                Bytes = matched.Sum(i => i.Size),
                IsWarning = warning
            });
        }

        // Smart Cleanup / Quality Views
        AddSmart("smart:exact", "🗑", "완전 중복 후보", i => i.Category == ExactDuplicateCategory, warning: true);
        AddSmart("smart:similar", "👯", "유사 사진 후보", i => i.Category == SimilarPhotoCategory, warning: true);
        AddSmart("smart:burst", "⚡", "연사(Burst) 후보", i => i.Category == BurstPhotoCategory, warning: true);
        AddSmart("smart:blurry", "🌫", "흐린/초점 불량 의심", i => i.HasBlurryFlag, warning: true);
        AddSmart("smart:exposure", "☀", "노출 불량(어두움/과다)", i => i.HasExposureFlag, warning: true);
        AddSmart("smart:screenshot", "📱", "스크린샷", i => i.HasScreenshotFlag);
        AddSmart("smart:messenger", "💬", "메신저·저화질 수신본", i => i.HasMessengerFlag);
        AddSmart("smart:no_exif", "📅", "EXIF 날짜 누락", i => i.HasNoExifFlag);
        AddSmart("smart:large_video", "🎬", "대용량 동영상", i => i.HasLargeVideoFlag, warning: true);
        AddSmart("smart:corrupt", "⚠", "손상/읽기 실패 파일", i => i.HasCorruptFlag, warning: true);

        // Local AI Views (automatically appear once AI analysis finds faces, blinks, or scene tags)
        AddSmart("ai:faces", "👤", "인물 사진 (AI)", i => i.FaceCount > 0);
        AddSmart("ai:solo", "🧑", "독사진 1인 (AI)", i => i.FaceCount == 1);
        AddSmart("ai:group", "👥", "단체 사진 3인+ (AI)", i => i.FaceCount >= 3);
        AddSmart("ai:blink", "😑", "눈감김 의심 (AI)", i => i.HasBlinkSuspect, warning: true);

        var sceneGroups = items
            .SelectMany(i => i.AiTags
                .Where(t => t is not ("인물" or "독사진" or "단체사진" or "클로즈업" or "눈감김의심"))
                .Select(t => (Tag: t, Item: i)))
            .GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(10);

        foreach (var sg in sceneGroups)
        {
            var matched = sg.Select(x => x.Item).Distinct().ToList();
            nodes.Add(new OrganizerNavNode
            {
                Key = $"aitag:{sg.Key}",
                Section = "ai",
                Icon = "🧠",
                Title = $"AI 장면: {sg.Key}",
                Count = matched.Count,
                Bytes = matched.Sum(i => i.Size)
            });
        }

        // Culling Views
        AddSmart("cull:pick", "✅", "채택됨 (Pick)", i => i.PickStatus == PickStatus.Pick);
        AddSmart("cull:reject", "❌", "제외됨 (Reject)", i => i.PickStatus == PickStatus.Reject, warning: true);
        AddSmart("cull:rated", "⭐", "별점 지정됨 (★1+)", i => i.Rating > 0);
        AddSmart("cull:labeled", "🏷", "컬러 라벨 있음", i => i.ColorLabel != ColorLabel.None);

        // Timeline: Year & Month (newest first)
        foreach (var yr in items.GroupBy(i => i.TakenAt.Year).OrderByDescending(g => g.Key))
        {
            nodes.Add(new OrganizerNavNode
            {
                Key = $"year:{yr.Key}",
                Section = "timeline",
                Icon = "📆",
                Title = $"{yr.Key}년",
                Count = yr.Count(),
                Bytes = yr.Sum(i => i.Size)
            });

            foreach (var mo in yr.GroupBy(i => i.TakenAt.Month).OrderByDescending(g => g.Key))
            {
                nodes.Add(new OrganizerNavNode
                {
                    Key = $"month:{yr.Key:D4}-{mo.Key:D2}",
                    Section = "timeline",
                    Icon = "   └",
                    Title = $"{yr.Key}-{mo.Key:D2}",
                    Count = mo.Count(),
                    Bytes = mo.Sum(i => i.Size)
                });
            }
        }

        // Locations (Offline GPS Reverse Geocoded)
        foreach (var loc in items
            .Where(i => i.HasLocation)
            .GroupBy(i => i.LocationName)
            .OrderByDescending(g => g.Count())
            .Take(20))
        {
            nodes.Add(new OrganizerNavNode
            {
                Key = $"loc:{loc.Key}",
                Section = "location",
                Icon = "📍",
                Title = loc.Key,
                Count = loc.Count(),
                Bytes = loc.Sum(i => i.Size)
            });
        }

        // Cameras
        foreach (var cam in items
            .Where(i => !string.IsNullOrWhiteSpace(i.CameraModel))
            .GroupBy(i => i.CameraModel)
            .OrderByDescending(g => g.Count())
            .Take(15))
        {
            nodes.Add(new OrganizerNavNode
            {
                Key = $"cam:{cam.Key}",
                Section = "camera",
                Icon = "📷",
                Title = cam.Key,
                Count = cam.Count(),
                Bytes = cam.Sum(i => i.Size)
            });
        }

        return nodes;
    }

    public static IEnumerable<OrganizerItem> FilterByNavNode(IEnumerable<OrganizerItem> items, string navKey)
    {
        if (string.IsNullOrEmpty(navKey) || navKey == "all") return items;

        if (navKey == "smart:exact") return items.Where(i => i.Category == ExactDuplicateCategory);
        if (navKey == "smart:similar") return items.Where(i => i.Category == SimilarPhotoCategory);
        if (navKey == "smart:burst") return items.Where(i => i.Category == BurstPhotoCategory);
        if (navKey == "smart:blurry") return items.Where(i => i.HasBlurryFlag);
        if (navKey == "smart:exposure") return items.Where(i => i.HasExposureFlag);
        if (navKey == "smart:screenshot") return items.Where(i => i.HasScreenshotFlag);
        if (navKey == "smart:messenger") return items.Where(i => i.HasMessengerFlag);
        if (navKey == "smart:no_exif") return items.Where(i => i.HasNoExifFlag);
        if (navKey == "smart:large_video") return items.Where(i => i.HasLargeVideoFlag);
        if (navKey == "smart:corrupt") return items.Where(i => i.HasCorruptFlag);

        if (navKey == "ai:faces") return items.Where(i => i.FaceCount > 0);
        if (navKey == "ai:solo") return items.Where(i => i.FaceCount == 1);
        if (navKey == "ai:group") return items.Where(i => i.FaceCount >= 3);
        if (navKey == "ai:blink") return items.Where(i => i.HasBlinkSuspect);
        if (navKey.StartsWith("aitag:", StringComparison.Ordinal))
        {
            string tag = navKey[6..];
            return items.Where(i => i.AiTags.Contains(tag, StringComparer.OrdinalIgnoreCase));
        }

        if (navKey == "cull:pick") return items.Where(i => i.PickStatus == PickStatus.Pick);
        if (navKey == "cull:reject") return items.Where(i => i.PickStatus == PickStatus.Reject);
        if (navKey == "cull:rated") return items.Where(i => i.Rating > 0);
        if (navKey == "cull:labeled") return items.Where(i => i.ColorLabel != ColorLabel.None);

        if (navKey.StartsWith("year:", StringComparison.Ordinal) && int.TryParse(navKey[5..], out int yr))
            return items.Where(i => i.TakenAt.Year == yr);

        if (navKey.StartsWith("month:", StringComparison.Ordinal) && navKey.Length >= 13)
        {
            string ym = navKey[6..];
            return items.Where(i => i.TakenAt.ToString("yyyy-MM") == ym);
        }

        if (navKey.StartsWith("loc:", StringComparison.Ordinal))
        {
            string loc = navKey[4..];
            return items.Where(i => i.LocationName == loc);
        }

        if (navKey.StartsWith("cam:", StringComparison.Ordinal))
        {
            string cam = navKey[4..];
            return items.Where(i => i.CameraModel == cam);
        }

        return items;
    }

    private static void AddBucket(Dictionary<uint, List<int>> buckets, uint key, int index)
    {
        if (!buckets.TryGetValue(key, out var list))
        {
            list = [];
            buckets[key] = list;
        }
        list.Add(index);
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
