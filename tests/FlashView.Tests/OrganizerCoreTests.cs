using FlashView.Organizer;
using ImageMagick;
using ImageMagick.Drawing;
using Xunit;

namespace FlashView.Tests;

public sealed class OrganizerCoreTests
{
    [Theory]
    [InlineData("KakaoTalk_20250312_143022123.jpg", 2025, 3, 12, 14, 30, 22)]
    [InlineData("IMG_20260815_093000.jpg", 2026, 8, 15, 9, 30, 0)]
    [InlineData("Screenshot_2026-08-15.png", 2026, 8, 15, 12, 0, 0)]
    public void FilenameDateParser_ExtractsKnownFormats(
        string fileName, int y, int mo, int d, int h, int mi, int s)
    {
        var parsed = FilenameDateParser.TryParseDateFromFileName(fileName);
        Assert.Equal(new DateTime(y, mo, d, h, mi, s), parsed);
    }

    [Theory]
    [InlineData(37.5665, 126.9780, "대한민국 · 서울")]
    [InlineData(33.4996, 126.5312, "대한민국 · 제주")]
    [InlineData(35.6762, 139.6503, "일본 · 도쿄")]
    [InlineData(48.8566, 2.3522, "프랑스 · 파리")]
    public void OfflineGeocoder_ResolvesMajorCities(double lat, double lon, string expected)
    {
        Assert.Equal(expected, OfflineGeocoder.Resolve(lat, lon));
    }

    [Fact]
    public async Task Scanner_Classifier_Xmp_And_BatchOrganize_FullRoundTrip()
    {
        string workDir = Path.Combine(Path.GetTempPath(), "FlashView_Test_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Path.Combine(workDir, "src");
        string refDir = Path.Combine(srcDir, "master");
        string destDir = Path.Combine(workDir, "organized");
        string dbPath = Path.Combine(workDir, "cache.db");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(refDir);

        try
        {
            string sharpPath = Path.Combine(refDir, "IMG_20250701_100000.jpg");
            string exactDupPath = Path.Combine(srcDir, "IMG_20250701_100000_copy.jpg");
            string blurryPath = Path.Combine(srcDir, "IMG_20250701_100002_blur.jpg");
            string resizedPath = Path.Combine(srcDir, "KakaoTalk_20250705_120000111.jpg");
            string otherScenePath = Path.Combine(srcDir, "Sunset_20250820_183000.jpg");
            string corruptPath = Path.Combine(srcDir, "broken_zero.jpg");

            using (var img = new MagickImage(new MagickColor("#2563EB"), 640, 480))
            {
                img.Draw(new Drawables()
                    .FillColor(new MagickColor("#F59E0B"))
                    .Rectangle(60, 220, 260, 440)
                    .FillColor(new MagickColor("#FFFFFF"))
                    .Rectangle(90, 250, 140, 300)
                    .Rectangle(170, 250, 220, 300)
                    .FillColor(new MagickColor("#10B981"))
                    .Rectangle(320, 160, 580, 440)
                    .StrokeColor(new MagickColor("#111827"))
                    .StrokeWidth(3)
                    .Line(320, 220, 580, 220)
                    .Line(320, 280, 580, 280)
                    .Line(320, 340, 580, 340));
                img.Quality = 92;
                img.Write(sharpPath);

                File.Copy(sharpPath, exactDupPath);

                using (var blur = img.Clone())
                {
                    blur.GaussianBlur(0, 6.0);
                    blur.Write(blurryPath);
                }

                using (var small = img.Clone())
                {
                    small.Resize(320, 240);
                    small.Quality = 75;
                    small.Write(resizedPath);
                }
            }

            using (var other = new MagickImage(new MagickColor("#180808"), 640, 480))
            {
                other.Draw(new Drawables().FillColor(new MagickColor("#DC2626")).Circle(320, 240, 320, 340));
                other.Write(otherScenePath);
            }

            File.WriteAllBytes(corruptPath, []);

            // 1. Incremental Scan & SQLite Cache
            using var db = new OrganizerCacheDb(dbPath);
            var (items1, sum1) = await PhotoScanner.ScanAsync(srcDir, db, referenceFolder: refDir);
            Assert.Equal(6, items1.Count);
            Assert.Equal(0, sum1.CacheHits);

            var (items2, sum2) = await PhotoScanner.ScanAsync(srcDir, db, referenceFolder: refDir);
            Assert.Equal(6, items2.Count);
            Assert.Equal(6, sum2.CacheHits);

            var sharpItem = items2.First(i => i.Path == sharpPath);
            var blurItem = items2.First(i => i.Path == blurryPath);
            var resizedItem = items2.First(i => i.Path == resizedPath);
            var corruptItem = items2.First(i => i.Path == corruptPath);

            Assert.True(sharpItem.FocusScore > blurItem.FocusScore * 2.0);
            Assert.True(sharpItem.IsInReferenceFolder);
            Assert.Equal("filename", resizedItem.DateSource);
            Assert.True(corruptItem.IsCorrupt);

            // 2. Classification + Cross-date similarity + Hero swap
            var cls = PhotoClassifier.Classify(items2, new ClassificationOptions
            {
                SimilarityThreshold = 10,
                CrossDateSimilarity = true
            });
            Assert.Single(cls.ExactClusters);
            Assert.Equal(sharpPath, cls.ExactClusters[0].Representative.Path);

            var simCluster = cls.AllClusters.First(c => c.Items.Any(i => i.Path == resizedPath));
            Assert.Equal(sharpPath, simCluster.Representative.Path);

            PhotoClassifier.SwapRepresentative(simCluster, resizedItem);
            Assert.Equal(resizedPath, simCluster.Representative.Path);
            Assert.True(resizedItem.IsClusterRepresentative);
            Assert.False(resizedItem.IsChecked);
            PhotoClassifier.SwapRepresentative(simCluster, sharpItem);

            // 3. XMP Sidecar round-trip
            sharpItem.PickStatus = PickStatus.Pick;
            sharpItem.Rating = 5;
            sharpItem.ColorLabel = ColorLabel.Green;
            sharpItem.Tags = ["제주", "건축"];
            string xmpPath = XmpSidecarService.WriteSidecar(sharpItem);
            Assert.True(File.Exists(xmpPath));

            var reloaded = new OrganizerItem
            {
                Path = sharpPath,
                Name = Path.GetFileName(sharpPath),
                Size = sharpItem.Size,
                TakenAt = sharpItem.TakenAt,
                DateSource = "exif",
                Kind = "image"
            };
            Assert.True(XmpSidecarService.TryReadIntoItem(reloaded));
            Assert.Equal(5, reloaded.Rating);
            Assert.Equal(ColorLabel.Green, reloaded.ColorLabel);
            Assert.Equal(PickStatus.Pick, reloaded.PickStatus);
            Assert.Contains("제주", reloaded.Tags);

            // 4. Dry-Run -> Move Execute (+ XMP Companion) -> Full Undo Rollback
            var orgItems = items2.Where(i => !i.IsCorrupt).ToList();
            var plan = BatchOrganizeEngine.BuildDryRunPlan(orgItems, new OrganizePlanOptions
            {
                DestinationRoot = destDir,
                Mode = OrganizeMode.Move,
                FolderTemplate = "{YYYY}/{YYYY-MM}",
                FilenameTemplate = "{YYYY}-{MM}-{DD}_{Seq3}",
                IncludeCompanions = true
            });

            Assert.Equal(5, plan.Count);
            Assert.Contains(plan, p => p.CompanionMappings.Count == 1);
            Assert.True(File.Exists(sharpPath));

            var execRes = await BatchOrganizeEngine.ExecutePlanAsync(plan, db, "UnitTest Move");
            Assert.Equal(5, execRes.Succeeded);
            Assert.Equal(0, execRes.Failed);
            Assert.NotNull(execRes.Batch);
            Assert.False(File.Exists(sharpPath));
            Assert.True(File.Exists(sharpItem.Path));
            Assert.True(File.Exists(Path.ChangeExtension(sharpItem.Path, ".xmp")));

            var (restored, undoFailed, _) = await BatchOrganizeEngine.UndoBatchAsync(execRes.Batch!, db, orgItems);
            Assert.Equal(0, undoFailed);
            Assert.True(restored >= 6);
            Assert.True(File.Exists(sharpPath));
            Assert.True(File.Exists(xmpPath));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LocalAiCache_HeroBlinkPenalty_SmartViews_And_Query_WorkEndToEnd()
    {
        string workDir = Path.Combine(Path.GetTempPath(), "FlashView_AiTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);
        string dbPath = Path.Combine(workDir, "ai-cache.db");

        try
        {
            // 1. Graceful fallback when optional ONNX runtime is not installed in empty folder
            OnnxRuntimeLoader.SetCustomModulesRoot(Path.Combine(workDir, "empty-modules"));
            Assert.False(AiModuleManager.IsLocalAiReady);
            Assert.Null(LocalAiAnalyzer.TryCreate(AiModuleManager.ModelsDir));

            // 2. SQLite ai_cache persistence & move path tracking
            using var db = new OrganizerCacheDb(dbPath);
            string pOpen = Path.Combine(workDir, "IMG_001_open.jpg");
            string pBlink = Path.Combine(workDir, "IMG_002_blink.jpg");
            string pDog = Path.Combine(workDir, "IMG_003_dog.jpg");

            db.UpsertAiCacheBatch(
            [
                new CachedAiRecord(pOpen, 1000, 12345L, 3, FaceCount: 1, HasBlinkSuspect: false, FaceFocusScore: 420.0, AiTags: ["인물", "독사진"]),
                new CachedAiRecord(pBlink, 1200, 12345L, 3, FaceCount: 1, HasBlinkSuspect: true, FaceFocusScore: 390.0, AiTags: ["인물", "독사진", "눈감김의심"]),
                new CachedAiRecord(pDog, 1500, 12345L, 3, FaceCount: 0, HasBlinkSuspect: false, FaceFocusScore: 0, AiTags: ["강아지"])
            ]);

            var loadedAi = db.LoadAllAiCacheUnderFolder(workDir);
            Assert.Equal(3, loadedAi.Count);
            Assert.True(loadedAi[pBlink].HasBlinkSuspect);
            Assert.Contains("강아지", loadedAi[pDog].AiTags);

            string pDogMoved = Path.Combine(workDir, "2026", "IMG_003_dog.jpg");
            db.UpdateMovedPaths([(pDog, pDogMoved)]);
            var afterMove = db.LoadAllAiCacheUnderFolder(workDir);
            Assert.True(afterMove.ContainsKey(pDogMoved));

            // 3. Classifier AI Smart Views & Hero Score (Open eyes must beat blinked shot even if blinked file is larger)
            var t0 = new DateTime(2026, 8, 20, 15, 0, 0);
            var itemOpen = new OrganizerItem
            {
                Path = pOpen, Name = "IMG_001_open.jpg", Size = 1_000_000, TakenAt = t0,
                DateSource = "exif", Kind = "image", Width = 1200, Height = 800,
                DHash = 0x1122334455667788UL, PHash = 0xAABBCCDDEEFF0011UL, ColorSig = 0x1234567812345678UL,
                FocusScore = 300, FaceCount = 1, HasBlinkSuspect = false, FaceFocusScore = 450,
                AiTags = ["인물", "독사진"]
            };
            var itemBlink = new OrganizerItem
            {
                Path = pBlink, Name = "IMG_002_blink.jpg", Size = 1_400_000, TakenAt = t0.AddSeconds(1),
                DateSource = "exif", Kind = "image", Width = 1200, Height = 800,
                DHash = 0x1122334455667788UL, PHash = 0xAABBCCDDEEFF0011UL, ColorSig = 0x1234567812345678UL,
                FocusScore = 310, FaceCount = 1, HasBlinkSuspect = true, FaceFocusScore = 400,
                AiTags = ["인물", "독사진", "눈감김의심"]
            };
            var itemDog = new OrganizerItem
            {
                Path = pDogMoved, Name = "IMG_003_dog.jpg", Size = 1_500_000, TakenAt = t0.AddHours(2),
                DateSource = "exif", Kind = "image", Width = 1200, Height = 800,
                DHash = 0xFFFFFFFF00000000UL, PHash = 0x00000000FFFFFFFFUL, ColorSig = 0xF0F0F0F00F0F0F0FUL,
                FocusScore = 500, AiTags = ["강아지"]
            };

            var items = new List<OrganizerItem> { itemBlink, itemOpen, itemDog };
            var cls = PhotoClassifier.Classify(items);

            Assert.Single(cls.BurstClusters);
            Assert.Equal(pOpen, cls.BurstClusters[0].Representative.Path);
            Assert.Contains(cls.NavNodes, n => n.Key == "ai:faces" && n.Count == 2);
            Assert.Contains(cls.NavNodes, n => n.Key == "ai:blink" && n.Count == 1);
            Assert.Contains(cls.NavNodes, n => n.Key == "aitag:강아지" && n.Count == 1);

            // 4. Unified Smart Query search across AI attributes
            Assert.True(AiModuleManager.MatchesSmartQuery(itemOpen, "인물 독사진"));
            Assert.True(AiModuleManager.MatchesSmartQuery(itemBlink, "눈감김"));
            Assert.False(AiModuleManager.MatchesSmartQuery(itemOpen, "눈감김"));
            Assert.True(AiModuleManager.MatchesSmartQuery(itemDog, "강아지"));
        }
        finally
        {
            OnnxRuntimeLoader.SetCustomModulesRoot(null);
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FormatTokens_TypeAndExt_CustomPresets_And_RawEmbeddedPreview_Work()
    {
        string workDir = Path.Combine(Path.GetTempPath(), "FlashView_FmtTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);
        string dbPath = Path.Combine(workDir, "presets.db");

        try
        {
            // 1. Custom Preset SQLite CRUD
            using var db = new OrganizerCacheDb(dbPath);
            var preset = new CustomOrganizePreset("p1", "folder", "출사 RAW 분리", "{YYYY}/{YYYY-MM}/{Ext}");
            db.SaveCustomPreset(preset);
            var loaded = db.LoadCustomPresets("folder");
            Assert.Single(loaded);
            Assert.Equal("출사 RAW 분리", loaded[0].Name);

            db.SaveCustomPreset(preset with { Name = "출사 확장자 분리", Template = "{YYYY}/{Ext}" });
            Assert.Equal("출사 확장자 분리", db.LoadCustomPresets("folder")[0].Name);

            db.DeleteCustomPreset("p1");
            Assert.Empty(db.LoadCustomPresets("folder"));

            // 2. {Ext} folder separation across RAW, Image, Video + XMP sidecar
            string rawPath = Path.Combine(workDir, "ODD04396.ARW");
            string jpgPath = Path.Combine(workDir, "ODD04396.JPG");
            string xmpPath = Path.Combine(workDir, "ODD04396.xmp");
            string movPath = Path.Combine(workDir, "C0001.MP4");
            File.WriteAllBytes(rawPath, [1, 2, 3]);
            File.WriteAllBytes(jpgPath, [1, 2, 3]);
            File.WriteAllBytes(xmpPath, [1, 2, 3]);
            File.WriteAllBytes(movPath, [1, 2, 3]);

            var dt = new DateTime(2026, 1, 21, 8, 35, 0);
            var rawItem = new OrganizerItem
            {
                Path = rawPath, Name = "ODD04396.ARW", Size = 3, TakenAt = dt, DateSource = "exif", Kind = "raw",
                CompanionPaths = [jpgPath, xmpPath]
            };
            var jpgItem = new OrganizerItem
            {
                Path = jpgPath, Name = "ODD04396.JPG", Size = 3, TakenAt = dt, DateSource = "exif", Kind = "image",
                CompanionPaths = [rawPath]
            };
            var vidItem = new OrganizerItem
            {
                Path = movPath, Name = "C0001.MP4", Size = 3, TakenAt = dt, DateSource = "exif", Kind = "video"
            };

            string destRoot = Path.Combine(workDir, "Out");
            var planType = BatchOrganizeEngine.BuildDryRunPlan([rawItem, jpgItem, vidItem], new OrganizePlanOptions
            {
                DestinationRoot = destRoot,
                Mode = OrganizeMode.Move,
                FolderTemplate = "{YYYY}/{YYYY-MM}/{Ext}",
                FilenameTemplate = "{Original}",
                IncludeCompanions = true
            });

            var rawPlan = planType.First(p => p.SourcePath == rawPath);
            var jpgPlan = planType.First(p => p.SourcePath == jpgPath);
            var vidPlan = planType.First(p => p.SourcePath == movPath);

            Assert.Equal(Path.Combine(destRoot, "2026", "2026-01", "ARW", "ODD04396.ARW"), rawPlan.TargetPath);
            Assert.Equal(Path.Combine(destRoot, "2026", "2026-01", "JPG", "ODD04396.JPG"), jpgPlan.TargetPath);
            Assert.Equal(Path.Combine(destRoot, "2026", "2026-01", "MP4", "C0001.MP4"), vidPlan.TargetPath);
            // Only .xmp sidecar follows rawItem into RAW folder; jpgItem stays in JPG folder!
            Assert.Single(rawPlan.CompanionMappings);
            Assert.EndsWith(".xmp", rawPlan.CompanionMappings[0].Target, StringComparison.OrdinalIgnoreCase);

            var planExt = BatchOrganizeEngine.BuildDryRunPlan([rawItem, jpgItem, vidItem], new OrganizePlanOptions
            {
                DestinationRoot = destRoot,
                Mode = OrganizeMode.Copy,
                FolderTemplate = "{YYYY}/{Ext}",
                FilenameTemplate = "{Original}",
                IncludeCompanions = false
            });
            Assert.Equal(Path.Combine(destRoot, "2026", "ARW", "ODD04396.ARW"), planExt.First(p => p.SourcePath == rawPath).TargetPath);
            Assert.Equal(Path.Combine(destRoot, "2026", "JPG", "ODD04396.JPG"), planExt.First(p => p.SourcePath == jpgPath).TargetPath);
            Assert.Equal(Path.Combine(destRoot, "2026", "MP4", "C0001.MP4"), planExt.First(p => p.SourcePath == movPath).TargetPath);

            // 2b. Live Photo (.heic + <=15MB .mov) format-split modes
            string heicPath = Path.Combine(workDir, "IMG_1001.HEIC");
            string liveMovPath = Path.Combine(workDir, "IMG_1001.MOV");
            File.WriteAllBytes(heicPath, [1, 2, 3]);
            File.WriteAllBytes(liveMovPath, [1, 2, 3]);

            var heicItem = new OrganizerItem
            {
                Path = heicPath, Name = "IMG_1001.HEIC", Size = 3, TakenAt = dt, DateSource = "exif", Kind = "image",
                CompanionPaths = [liveMovPath]
            };
            var liveMovItem = new OrganizerItem
            {
                Path = liveMovPath, Name = "IMG_1001.MOV", Size = 3, TakenAt = dt, DateSource = "exif", Kind = "video"
            };

            // Mode A: KeepLivePhotoWithPhotoOnFormatSplit = true -> .MOV travels with .HEIC into 사진 folder
            var planLiveTogether = BatchOrganizeEngine.BuildDryRunPlan([heicItem, liveMovItem], new OrganizePlanOptions
            {
                DestinationRoot = destRoot,
                Mode = OrganizeMode.Copy,
                FolderTemplate = "{YYYY}/{Ext}",
                FilenameTemplate = "{Original}",
                IncludeCompanions = true,
                KeepLivePhotoWithPhotoOnFormatSplit = true
            });
            Assert.Single(planLiveTogether);
            Assert.Equal(Path.Combine(destRoot, "2026", "HEIC", "IMG_1001.HEIC"), planLiveTogether[0].TargetPath);
            Assert.Single(planLiveTogether[0].CompanionMappings);
            Assert.Equal(Path.Combine(destRoot, "2026", "HEIC", "IMG_1001.MOV"), planLiveTogether[0].CompanionMappings[0].Target);

            // Mode B: KeepLivePhotoWithPhotoOnFormatSplit = false -> .MOV splits into MOV folder
            var planLiveSeparate = BatchOrganizeEngine.BuildDryRunPlan([heicItem, liveMovItem], new OrganizePlanOptions
            {
                DestinationRoot = destRoot,
                Mode = OrganizeMode.Copy,
                FolderTemplate = "{YYYY}/{Ext}",
                FilenameTemplate = "{Original}",
                IncludeCompanions = true,
                KeepLivePhotoWithPhotoOnFormatSplit = false
            });
            Assert.Equal(2, planLiveSeparate.Count);
            Assert.Equal(Path.Combine(destRoot, "2026", "HEIC", "IMG_1001.HEIC"), planLiveSeparate.First(p => p.SourcePath == heicPath).TargetPath);
            Assert.Equal(Path.Combine(destRoot, "2026", "MOV", "IMG_1001.MOV"), planLiveSeparate.First(p => p.SourcePath == liveMovPath).TargetPath);

            // 3. Synthetic RAW (.ARW) embedded JPEG preview extraction (>48KB JPEG inside TIFF-like wrapper)
            string fakeArw = Path.Combine(workDir, "sample.ARW");
            byte[] expectedJpgBytes;
            using (var img = new MagickImage(new MagickColor("#2563EB"), 1024, 768))
            {
                img.Draw(new Drawables().FillColor(new MagickColor("#F59E0B")).Circle(512, 384, 512, 520));
                img.AddNoise(NoiseType.Gaussian);
                img.Format = MagickFormat.Jpeg;
                img.Quality = 95;
                expectedJpgBytes = img.ToByteArray();

                using var fs = File.Create(fakeArw);
                fs.Write(new byte[4096]); // Mock TIFF/ARW header
                fs.Write(expectedJpgBytes);
                fs.Write(new byte[2048]); // Mock RAW sensor payload tail
            }

            byte[]? extracted = Services.ImageDecoderService.ExtractLargestEmbeddedJpeg(fakeArw);
            Assert.NotNull(extracted);
            Assert.Equal(expectedJpgBytes.Length, extracted!.Length);
            Assert.Equal(expectedJpgBytes, extracted);

            EnsureAvaloniaInitialized();
            var prevFast = Services.ImageDecoderService.PreferFastRawEmbeddedPreview;
            try
            {
                Services.ImageDecoderService.PreferFastRawEmbeddedPreview = true;
                var decoded = Services.ImageDecoderService.DecodeFull(fakeArw);
                Assert.Equal(1024, decoded.PixelWidth);
                Assert.Equal(768, decoded.PixelHeight);
                Assert.StartsWith("RAW Embedded JPEG", decoded.DecoderUsed);
            }
            finally
            {
                Services.ImageDecoderService.PreferFastRawEmbeddedPreview = prevFast;
            }
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static readonly object _avaloniaLock = new();
    private static bool _avaloniaInitialized;

    private static void EnsureAvaloniaInitialized()
    {
        if (_avaloniaInitialized) return;
        lock (_avaloniaLock)
        {
            if (_avaloniaInitialized) return;
            if (Avalonia.Application.Current is null)
            {
                _avaloniaInitialized = true;
                Avalonia.AppBuilderDesktopExtensions.UsePlatformDetect(
                        Avalonia.AppBuilder.Configure<FlashView.App>())
                    .SetupWithoutStarting();
            }
            else
            {
                _avaloniaInitialized = true;
            }
        }
    }

    [Fact]
    public void DecodeThumbnail_RespectsExifOrientation_ForPortraitJpeg()
    {
        EnsureAvaloniaInitialized();
        string workDir = Path.Combine(Path.GetTempPath(), $"FlashView_Orient_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            // Stored pixels are 400x200 (landscape), EXIF Orientation=6 (90° CW -> portrait 200x400)
            string rotatedJpg = Path.Combine(workDir, "portrait_exif6.jpg");
            using (var img = new MagickImage(new MagickColor("#0EA5E9"), 400, 200))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, (ushort)6); // RightTop (90° CW)
                img.SetProfile(exif);
                img.Orientation = OrientationType.RightTop;
                img.Format = MagickFormat.Jpeg;
                img.Write(rotatedJpg);
            }

            using var thumb = Services.ImageDecoderService.DecodeThumbnail(rotatedJpg, 200);
            Assert.NotNull(thumb);
            Assert.True(thumb!.PixelSize.Height > thumb.PixelSize.Width,
                $"Expected portrait thumbnail (H > W), got {thumb.PixelSize.Width}x{thumb.PixelSize.Height}");

            var full = Services.ImageDecoderService.DecodeFull(rotatedJpg);
            Assert.Equal(200, full.PixelWidth);
            Assert.Equal(400, full.PixelHeight);
            Assert.StartsWith("Skia (Native", full.DecoderUsed);

            // Also verify UPPERCASE .JPG (real camera filenames like DSC05204.JPG / ODD03063.JPG)
            string upperJpg = Path.Combine(workDir, "ODD03063.JPG");
            File.Copy(rotatedJpg, upperJpg);
            var fullUpper = Services.ImageDecoderService.DecodeFull(upperJpg);
            Assert.Equal(200, fullUpper.PixelWidth);
            Assert.Equal(400, fullUpper.PixelHeight);
            Assert.Contains("AutoOrient", fullUpper.DecoderUsed);

            // Verify fast-preview downsampling preserves DisplayOriginalWidth/Height
            string bigJpg = Path.Combine(workDir, "BIG_SAMPLE.JPG");
            using (var big = new MagickImage(new MagickColor("#6366F1"), 3600, 2400))
            {
                big.Format = MagickFormat.Jpeg;
                big.Write(bigJpg);
            }
            var fastBig = Services.ImageDecoderService.DecodeFull(bigJpg, maxDisplayDimension: 2560);
            Assert.True(fastBig.IsDownsampledPreview);
            Assert.True(fastBig.PixelWidth <= 2560);
            Assert.Equal(3600, fastBig.DisplayOriginalWidth);
            Assert.Equal(2400, fastBig.DisplayOriginalHeight);
            var origBig = Services.ImageDecoderService.DecodeFull(bigJpg, maxDisplayDimension: 0);
            Assert.False(origBig.IsDownsampledPreview);
            Assert.Equal(3600, origBig.PixelWidth);
            Assert.Equal(2400, origBig.PixelHeight);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PhotoScanner_MultiFolder_DeduplicatesNestedAndMergesItems()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"FlashView_Multi_{Guid.NewGuid():N}");
        string folderA = Path.Combine(workDir, "FolderA");
        string folderANested = Path.Combine(folderA, "Sub");
        string folderB = Path.Combine(workDir, "FolderB");
        Directory.CreateDirectory(folderANested);
        Directory.CreateDirectory(folderB);

        try
        {
            using (var imgA = new MagickImage(new MagickColor("#EF4444"), 320, 240))
            {
                imgA.Format = MagickFormat.Jpeg;
                imgA.Write(Path.Combine(folderA, "a1.jpg"));
                imgA.Write(Path.Combine(folderANested, "a2.jpg"));
            }
            using (var imgB = new MagickImage(new MagickColor("#10B981"), 320, 240))
            {
                imgB.Format = MagickFormat.Jpeg;
                imgB.Write(Path.Combine(folderB, "b1.jpg"));
            }

            // Passing folderA, its nested child folderANested, and folderB should scan 3 unique files (no duplicates)
            var (items, summary) = await PhotoScanner.ScanAsync([folderANested, folderA, folderB]);
            Assert.Equal(3, summary.TotalFiles);
            Assert.Equal(3, items.Count);
            Assert.Contains(items, i => Path.GetFileName(i.Path) == "a1.jpg");
            Assert.Contains(items, i => Path.GetFileName(i.Path) == "a2.jpg");
            Assert.Contains(items, i => Path.GetFileName(i.Path) == "b1.jpg");

            // Fast metadata-only mode should skip visual hashing & SHA-256 while preserving file/EXIF metadata
            var (fastItems, fastSummary) = await PhotoScanner.ScanAsync([folderA, folderB], fastMetadataOnly: true);
            Assert.Equal(3, fastSummary.TotalFiles);
            Assert.All(fastItems, it =>
            {
                Assert.Null(it.DHash);
                Assert.Null(it.PHash);
                Assert.True(string.IsNullOrEmpty(it.Sha256));
                Assert.Equal("image", it.Kind);
            });

            // Fast scan caches metadata with HasVisual=false; subsequent fast scan hits cache,
            // and subsequent full scan upgrades those records with real visual hashes!
            string tempDbPath = Path.Combine(workDir, "cache.db");
            var db = new OrganizerCacheDb(tempDbPath);
            var (_, s1) = await PhotoScanner.ScanAsync([folderA, folderB], db, fastMetadataOnly: true);
            Assert.Equal(0, s1.CacheHits);
            var (_, s2) = await PhotoScanner.ScanAsync([folderA, folderB], db, fastMetadataOnly: true);
            Assert.Equal(3, s2.CacheHits);
            var (fullUpgraded, _) = await PhotoScanner.ScanAsync([folderA, folderB], db, fastMetadataOnly: false);
            Assert.All(fullUpgraded, it => Assert.NotNull(it.DHash));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ComicReader_Archive_Subfolder_SiblingVolumes_And_ReadingHistory_Work()
    {
        EnsureAvaloniaInitialized();
        string workDir = Path.Combine(Path.GetTempPath(), $"FlashView_Comic_{Guid.NewGuid():N}");
        string vol1Dir = Path.Combine(workDir, "01권");
        string vol10Dir = Path.Combine(workDir, "10권");
        string vol2Cbz = Path.Combine(workDir, "02권.cbz");
        string historyPath = Path.Combine(workDir, "reading_history.json");
        Directory.CreateDirectory(vol1Dir);
        Directory.CreateDirectory(vol10Dir);

        try
        {
            // Create sample images (plus a landscape-stored JPEG with EXIF Orientation=6 saved as UPPERCASE .JPG)
            string tempPortrait = Path.Combine(workDir, "_tmp_portrait.JPG");
            using (var img = new MagickImage(new MagickColor("#3B82F6"), 320, 240))
            {
                img.Format = MagickFormat.Jpeg;
                img.Write(Path.Combine(vol1Dir, "001.jpg"));
                img.Write(Path.Combine(vol1Dir, "002.jpg"));
                img.Write(Path.Combine(vol10Dir, "001.jpg"));
            }
            using (var portrait = new MagickImage(new MagickColor("#10B981"), 400, 200))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, (ushort)6);
                portrait.SetProfile(exif);
                portrait.Orientation = OrientationType.RightTop;
                portrait.Format = MagickFormat.Jpeg;
                portrait.Write(tempPortrait);
            }

            // Create 02권.cbz with 01.jpg and uppercase 02.JPG (portrait EXIF=6)
            using (var zip = System.IO.Compression.ZipFile.Open(vol2Cbz, System.IO.Compression.ZipArchiveMode.Create))
            {
                System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, Path.Combine(vol1Dir, "001.jpg"), "01.jpg");
                System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, tempPortrait, "02.JPG");
            }
            File.Delete(tempPortrait);

            // 1. Recursive subfolder scan preserves natural volume/page order (01권 before 10권)
            var recursive = Services.FolderScannerService.ScanFolder(workDir, includeSubdirectories: true);
            Assert.Equal(3, recursive.Count);
            Assert.Equal("01권", Path.GetFileName(Path.GetDirectoryName(recursive[0].FullPath)));
            Assert.Equal("10권", Path.GetFileName(Path.GetDirectoryName(recursive[2].FullPath)));

            // 2. Archive scan returns 2 natural-sorted entries with IsArchiveEntry=true
            var archEntries = Services.ArchiveImageService.ScanArchive(vol2Cbz);
            Assert.Equal(2, archEntries.Count);
            Assert.All(archEntries, e => Assert.True(e.IsArchiveEntry));
            Assert.Equal("01.jpg", archEntries[0].FileName);
            Assert.Equal("02.JPG", archEntries[1].FileName);

            // 3. Direct in-memory decode & thumbnail from .cbz virtual path (+ uppercase .JPG AutoOrient!)
            var fullPortrait = Services.ImageDecoderService.DecodeFull(archEntries[1].FullPath);
            Assert.Equal(200, fullPortrait.PixelWidth);
            Assert.Equal(400, fullPortrait.PixelHeight);
            Assert.Contains("AutoOrient", fullPortrait.DecoderUsed);

            using var thumbPortrait = Services.ImageDecoderService.DecodeThumbnail(archEntries[1].FullPath, 128);
            Assert.NotNull(thumbPortrait);
            Assert.True(thumbPortrait!.PixelSize.Height > thumbPortrait.PixelSize.Width);

            // 4. Sibling volume natural ordering mixes folders & archives cleanly: 01권 -> 02권.cbz -> 10권
            var siblings = Services.ArchiveImageService.GetSiblingVolumes(vol1Dir);
            Assert.Equal(3, siblings.Count);
            Assert.Equal("01권", Path.GetFileName(siblings[0]));
            Assert.Equal("02권.cbz", Path.GetFileName(siblings[1]));
            Assert.Equal("10권", Path.GetFileName(siblings[2]));

            // 5. ReadingHistoryService round-trip
            Services.ReadingHistoryService.SaveProgress(vol2Cbz, "02.JPG", 1, historyPath);
            Assert.True(Services.ReadingHistoryService.TryGetProgress(vol2Cbz, out var bm, historyPath));
            Assert.NotNull(bm);
            Assert.Equal("02.JPG", bm!.LastFileName);
            Assert.Equal(1, bm.LastIndex);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExifService_ExtractsShootingExif_FromMultiSubIfdOrEmbeddedJpegRaw()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"FlashView_RawExif_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            // Build a JPEG containing rich EXIF shooting metadata (Make, Model, ExposureTime, FNumber, ISO, FocalLength)
            string jpegPath = Path.Combine(workDir, "sample.jpg");
            using (var img = new MagickImage(new MagickColor("#334155"), 320, 240))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Make, "SONY");
                exif.SetValue(ExifTag.Model, "ILCE-7M4");
                exif.SetValue(ExifTag.ExposureTime, new Rational(1, 250));
                exif.SetValue(ExifTag.FNumber, new Rational(28, 10));
                exif.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 400 });
                exif.SetValue(ExifTag.FocalLength, new Rational(50, 1));
                exif.SetValue(ExifTag.DateTimeOriginal, "2026:01:16 12:30:04");
                img.SetProfile(exif);
                img.Format = MagickFormat.Jpeg;
                img.Write(jpegPath);
            }

            // Verify JPEG EXIF extraction
            var jpegInfo = await Services.ExifService.ExtractAsync(new Models.ImageEntry(new FileInfo(jpegPath)), null);
            Assert.Contains(jpegInfo.CameraRows, r => r.Label == "제조사" && r.Value == "SONY");
            Assert.Contains(jpegInfo.CameraRows, r => r.Label == "조리개");
            Assert.Contains(jpegInfo.CameraRows, r => r.Label == "셔터 속도");
            Assert.Contains(jpegInfo.CameraRows, r => r.Label == "ISO");

            // Build a synthetic .ARW file with >= 64KB padding before the embedded EXIF JPEG
            string rawPath = Path.Combine(workDir, "ODD03260.ARW");
            byte[] pad = new byte[96 * 1024];
            byte[] jpgBytes = File.ReadAllBytes(jpegPath);
            // Pad JPEG to >= 48KB so ExtractLargestEmbeddedJpeg picks it up as a full RAW preview
            byte[] rawBytes = new byte[pad.Length + jpgBytes.Length + 60 * 1024];
            Buffer.BlockCopy(jpgBytes, 0, rawBytes, pad.Length, jpgBytes.Length);
            // Copy a valid JPEG header+body >= 48KB by writing a larger high-detail image
            using (var big = new MagickImage(new MagickColor("#0EA5E9"), 1600, 1066))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Make, "SONY");
                exif.SetValue(ExifTag.Model, "ILCE-7M4");
                exif.SetValue(ExifTag.ExposureTime, new Rational(1, 320));
                exif.SetValue(ExifTag.FNumber, new Rational(40, 10));
                exif.SetValue(ExifTag.ISOSpeedRatings, new ushort[] { 800 });
                exif.SetValue(ExifTag.FocalLength, new Rational(85, 1));
                exif.SetValue(ExifTag.DateTimeOriginal, "2026:01:16 12:30:04");
                big.SetProfile(exif);
                big.Format = MagickFormat.Jpeg;
                big.Quality = 100;
                big.AddNoise(NoiseType.Gaussian);
                jpgBytes = big.ToByteArray();
            }
            Assert.True(jpgBytes.Length >= 48 * 1024, $"Expected >=48KB JPEG, got {jpgBytes.Length}");
            using (var fs = File.Create(rawPath))
            {
                fs.Write(pad, 0, pad.Length);
                fs.Write(jpgBytes, 0, jpgBytes.Length);
            }

            var rawInfo = await Services.ExifService.ExtractAsync(new Models.ImageEntry(new FileInfo(rawPath)), null);
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "제조사" && r.Value == "SONY");
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "카메라" && r.Value == "ILCE-7M4");
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "조리개");
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "셔터 속도");
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "ISO");
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "초점 거리");
            Assert.Contains(rawInfo.CameraRows, r => r.Label == "촬영 일시");
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }
}
