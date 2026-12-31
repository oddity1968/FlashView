using ImageMagick;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FlashView.Organizer;

/// <summary>
/// Normalized face bounding box (0..1 relative to image dimensions) + 5 facial landmarks + blink indicator.
/// </summary>
public sealed record DetectedFaceInfo(
    float X,
    float Y,
    float Width,
    float Height,
    float Confidence,
    float RightEyeX,
    float RightEyeY,
    float LeftEyeX,
    float LeftEyeY,
    bool IsBlinkSuspect);

public sealed record LocalAiPhotoResult(
    int FaceCount,
    bool HasBlinkSuspect,
    double FaceFocusScore,
    List<DetectedFaceInfo> Faces,
    List<string> AiTags,
    int ModelMask); // bit 1 = YuNet Face, bit 2 = MobileNetV2 Scene

/// <summary>
/// On-device ONNX inference pipeline for:
/// 1) OpenCV Zoo YuNet (face_detection_yunet_2023mar.onnx): real-time face detection, 5-keypoint landmarks,
///    face-ROI Laplacian focus sharpness, and eye-patch blink/closed-eye suspect analysis.
/// 2) ONNX Model Zoo MobileNetV2 (mobilenetv2-12.onnx): 1000-class ImageNet semantic scene/object auto-tagging.
/// 100% local & private — zero network traffic during photo analysis.
/// </summary>
public sealed class LocalAiAnalyzer : IDisposable
{
    public const int MaskFaceModel = 1;
    public const int MaskSceneModel = 2;

    private const int YuNetInputSize = 640;
    private static readonly int[] YuNetStrides = [8, 16, 32];

    private readonly InferenceSession? _faceSession;
    private readonly InferenceSession? _sceneSession;
    private readonly object _faceLock = new();
    private readonly object _sceneLock = new();

    public bool HasFaceModel => _faceSession is not null;
    public bool HasSceneModel => _sceneSession is not null;
    public bool IsAnyModelReady => HasFaceModel || HasSceneModel;
    public int ActiveModelMask => (HasFaceModel ? MaskFaceModel : 0) | (HasSceneModel ? MaskSceneModel : 0);

    private LocalAiAnalyzer(InferenceSession? faceSession, InferenceSession? sceneSession)
    {
        _faceSession = faceSession;
        _sceneSession = sceneSession;
    }

    public static LocalAiAnalyzer? TryCreate(string modelsDir)
    {
        if (!OnnxRuntimeLoader.EnsureLoaded())
            return null;

        string yunetPath = Path.Combine(modelsDir, AiModuleManager.YuNetModelFileName);
        string scenePath = Path.Combine(modelsDir, AiModuleManager.SceneModelFileName);

        bool hasYunet = File.Exists(yunetPath);
        bool hasScene = File.Exists(scenePath);
        if (!hasYunet && !hasScene)
            return null;

        var opts = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };

        InferenceSession? faceSess = null;
        InferenceSession? sceneSess = null;

        try { if (hasYunet) faceSess = new InferenceSession(yunetPath, opts); } catch { }
        try { if (hasScene) sceneSess = new InferenceSession(scenePath, opts); } catch { }

        if (faceSess is null && sceneSess is null)
        {
            opts.Dispose();
            return null;
        }

        return new LocalAiAnalyzer(faceSess, sceneSess);
    }

    public LocalAiPhotoResult? AnalyzeFile(string filePath)
    {
        if (!IsAnyModelReady || !File.Exists(filePath))
            return null;

        try
        {
            var readSettings = new MagickReadSettings();
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg" or ".jfif")
                readSettings.SetDefine(MagickFormat.Jpeg, "size", "960x960");

            using var img = new MagickImage(filePath, readSettings);
            img.AutoOrient();

            if (img.Width > 960 || img.Height > 960)
            {
                img.FilterType = FilterType.Triangle;
                img.Resize(new MagickGeometry(960, 960) { Greater = true });
            }

            int srcW = (int)img.Width;
            int srcH = (int)img.Height;
            if (srcW < 16 || srcH < 16)
                return null;

            using var px = img.GetPixelsUnsafe();
            byte[]? rgb = px.ToByteArray(PixelMapping.RGB);
            if (rgb is null || rgb.Length < srcW * srcH * 3)
                return null;

            return AnalyzeRgbBuffer(rgb, srcW, srcH);
        }
        catch
        {
            return null;
        }
    }

    public LocalAiPhotoResult AnalyzeRgbBuffer(byte[] rgb, int srcW, int srcH)
    {
        var faces = new List<DetectedFaceInfo>();
        var tags = new List<string>();
        double faceFocusScore = 0;
        bool anyBlink = false;

        if (_faceSession is not null)
        {
            faces = RunYuNetFaceDetection(rgb, srcW, srcH, out faceFocusScore, out anyBlink);
            if (faces.Count == 1)
            {
                tags.Add("인물");
                tags.Add("독사진");
                if (faces[0].Width * faces[0].Height >= 0.08f)
                    tags.Add("클로즈업");
            }
            else if (faces.Count == 2)
            {
                tags.Add("인물");
            }
            else if (faces.Count >= 3)
            {
                tags.Add("인물");
                tags.Add("단체사진");
            }

            if (anyBlink)
                tags.Add("눈감김의심");
        }

        if (_sceneSession is not null)
        {
            var sceneTags = RunMobileNetSceneTagging(rgb, srcW, srcH);
            foreach (string st in sceneTags)
            {
                if (!tags.Contains(st, StringComparer.OrdinalIgnoreCase))
                    tags.Add(st);
            }
        }

        return new LocalAiPhotoResult(
            FaceCount: faces.Count,
            HasBlinkSuspect: anyBlink,
            FaceFocusScore: faceFocusScore,
            Faces: faces,
            AiTags: tags,
            ModelMask: ActiveModelMask);
    }

    #region YuNet ONNX Face, 5-Landmark, Face Focus & Eye-Blink Pipeline

    private List<DetectedFaceInfo> RunYuNetFaceDetection(
        byte[] rgb, int srcW, int srcH,
        out double bestFaceFocus, out bool hasBlink)
    {
        bestFaceFocus = 0;
        hasBlink = false;

        // 1. Letterbox into 640x640 top-left aligned BGR float32 [0..255] tensor
        float scale = MathF.Min((float)YuNetInputSize / srcW, (float)YuNetInputSize / srcH);
        int scaledW = Math.Clamp((int)MathF.Round(srcW * scale), 1, YuNetInputSize);
        int scaledH = Math.Clamp((int)MathF.Round(srcH * scale), 1, YuNetInputSize);

        var inputData = new float[1 * 3 * YuNetInputSize * YuNetInputSize];
        int planeSize = YuNetInputSize * YuNetInputSize;

        for (int dy = 0; dy < scaledH; dy++)
        {
            int sy = Math.Min(srcH - 1, (int)(dy / scale));
            int dstRow = dy * YuNetInputSize;
            int srcRow = sy * srcW;

            for (int dx = 0; dx < scaledW; dx++)
            {
                int sx = Math.Min(srcW - 1, (int)(dx / scale));
                int sp = (srcRow + sx) * 3;
                int dp = dstRow + dx;

                // YuNet expects BGR channel order in [0..255]
                inputData[dp] = rgb[sp + 2];                 // B
                inputData[planeSize + dp] = rgb[sp + 1];     // G
                inputData[2 * planeSize + dp] = rgb[sp];     // R
            }
        }

        var tensor = new DenseTensor<float>(inputData, [1, 3, YuNetInputSize, YuNetInputSize]);
        var inputs = new List<NamedOnnxValue>(1) { NamedOnnxValue.CreateFromTensor("input", tensor) };

        var rawCandidates = new List<RawFaceCandidate>();

        lock (_faceLock)
        {
            using var results = _faceSession!.Run(inputs);
            var map = results.ToDictionary(r => r.Name, r => r.AsTensor<float>());

            foreach (int stride in YuNetStrides)
            {
                if (!map.TryGetValue($"cls_{stride}", out var clsT) ||
                    !map.TryGetValue($"obj_{stride}", out var objT) ||
                    !map.TryGetValue($"bbox_{stride}", out var bboxT) ||
                    !map.TryGetValue($"kps_{stride}", out var kpsT))
                    continue;

                int cols = YuNetInputSize / stride;
                int rows = YuNetInputSize / stride;

                var clsSpan = ((DenseTensor<float>)clsT).Buffer.Span;
                var objSpan = ((DenseTensor<float>)objT).Buffer.Span;
                var bboxSpan = ((DenseTensor<float>)bboxT).Buffer.Span;
                var kpsSpan = ((DenseTensor<float>)kpsT).Buffer.Span;

                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        int idx = r * cols + c;
                        float clsScore = Math.Clamp(clsSpan[idx], 0f, 1f);
                        float objScore = Math.Clamp(objSpan[idx], 0f, 1f);
                        float score = MathF.Sqrt(clsScore * objScore);
                        if (score < 0.62f) continue;

                        int bOff = idx * 4;
                        float cx = (c + bboxSpan[bOff]) * stride;
                        float cy = (r + bboxSpan[bOff + 1]) * stride;
                        float bw = MathF.Exp(bboxSpan[bOff + 2]) * stride;
                        float bh = MathF.Exp(bboxSpan[bOff + 3]) * stride;

                        float x1 = cx - bw * 0.5f;
                        float y1 = cy - bh * 0.5f;

                        // Reject phantom padding detections outside valid scaled image area
                        if (cx > scaledW + 4 || cy > scaledH + 4 || bw < 10 || bh < 10)
                            continue;

                        int kOff = idx * 10;
                        float rex = (c + kpsSpan[kOff]) * stride;
                        float rey = (r + kpsSpan[kOff + 1]) * stride;
                        float lex = (c + kpsSpan[kOff + 2]) * stride;
                        float ley = (r + kpsSpan[kOff + 3]) * stride;
                        float nx = (c + kpsSpan[kOff + 4]) * stride;
                        float ny = (r + kpsSpan[kOff + 5]) * stride;

                        rawCandidates.Add(new RawFaceCandidate(
                            x1 / scale, y1 / scale, bw / scale, bh / scale,
                            score,
                            rex / scale, rey / scale,
                            lex / scale, ley / scale,
                            nx / scale, ny / scale));
                    }
                }
            }
        }

        if (rawCandidates.Count == 0)
            return [];

        var kept = ApplyNms(rawCandidates, iouThreshold: 0.30f, maxDetections: 25);

        // Build grayscale buffer once for accurate Face-ROI Focus & Eye-Blink analysis
        byte[] gray = new byte[srcW * srcH];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 3;
            gray[i] = (byte)((77 * rgb[p] + 150 * rgb[p + 1] + 29 * rgb[p + 2]) >> 8);
        }

        var finalFaces = new List<DetectedFaceInfo>(kept.Count);
        foreach (var f in kept)
        {
            double roiFocus = ComputeRoiLaplacianVariance(gray, srcW, srcH, f.X, f.Y, f.W, f.H);
            if (roiFocus > bestFaceFocus)
                bestFaceFocus = roiFocus;

            bool blink = AnalyzeEyeBlinkSuspect(gray, srcW, srcH, f);
            if (blink) hasBlink = true;

            finalFaces.Add(new DetectedFaceInfo(
                X: Math.Clamp(f.X / srcW, 0f, 1f),
                Y: Math.Clamp(f.Y / srcH, 0f, 1f),
                Width: Math.Clamp(f.W / srcW, 0f, 1f),
                Height: Math.Clamp(f.H / srcH, 0f, 1f),
                Confidence: f.Score,
                RightEyeX: Math.Clamp(f.RightEyeX / srcW, 0f, 1f),
                RightEyeY: Math.Clamp(f.RightEyeY / srcH, 0f, 1f),
                LeftEyeX: Math.Clamp(f.LeftEyeX / srcW, 0f, 1f),
                LeftEyeY: Math.Clamp(f.LeftEyeY / srcH, 0f, 1f),
                IsBlinkSuspect: blink));
        }

        return finalFaces;
    }

    private readonly record struct RawFaceCandidate(
        float X, float Y, float W, float H, float Score,
        float RightEyeX, float RightEyeY,
        float LeftEyeX, float LeftEyeY,
        float NoseX, float NoseY);

    private static List<RawFaceCandidate> ApplyNms(List<RawFaceCandidate> candidates, float iouThreshold, int maxDetections)
    {
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var selected = new List<RawFaceCandidate>();

        foreach (var cand in candidates)
        {
            bool suppressed = false;
            foreach (var sel in selected)
            {
                if (ComputeIoU(cand, sel) > iouThreshold)
                {
                    suppressed = true;
                    break;
                }
            }
            if (!suppressed)
            {
                selected.Add(cand);
                if (selected.Count >= maxDetections)
                    break;
            }
        }
        return selected;
    }

    private static float ComputeIoU(RawFaceCandidate a, RawFaceCandidate b)
    {
        float x1 = MathF.Max(a.X, b.X);
        float y1 = MathF.Max(a.Y, b.Y);
        float x2 = MathF.Min(a.X + a.W, b.X + b.W);
        float y2 = MathF.Min(a.Y + a.H, b.Y + b.H);

        float interW = MathF.Max(0f, x2 - x1);
        float interH = MathF.Max(0f, y2 - y1);
        float inter = interW * interH;
        if (inter <= 0f) return 0f;

        float union = (a.W * a.H) + (b.W * b.H) - inter;
        return union > 0f ? inter / union : 0f;
    }

    private static double ComputeRoiLaplacianVariance(byte[] gray, int w, int h, float rx, float ry, float rw, float rh)
    {
        int x0 = Math.Clamp((int)rx, 1, w - 2);
        int y0 = Math.Clamp((int)ry, 1, h - 2);
        int x1 = Math.Clamp((int)(rx + rw), x0 + 1, w - 2);
        int y1 = Math.Clamp((int)(ry + rh), y0 + 1, h - 2);

        double sum = 0, sumSq = 0;
        long cnt = 0;
        for (int y = y0; y <= y1; y++)
        {
            int row = y * w;
            int up = (y - 1) * w;
            int dn = (y + 1) * w;
            for (int x = x0; x <= x1; x++)
            {
                int lap = gray[up + x] + gray[dn + x] + gray[row + x - 1] + gray[row + x + 1] - 4 * gray[row + x];
                sum += lap;
                sumSq += (double)lap * lap;
                cnt++;
            }
        }
        if (cnt < 16) return 0;
        double mean = sum / cnt;
        return Math.Max(0.0, (sumSq / cnt) - (mean * mean));
    }

    /// <summary>
    /// Inspects inner eye aperture patches around YuNet's Right & Left Eye landmarks.
    /// Open eyes exhibit strong horizontal gradient across the round dark iris/sclera boundaries
    /// plus 2D pupil/catchlight variance; closed eyelids lack horizontal iris edges.
    /// </summary>
    private static bool AnalyzeEyeBlinkSuspect(byte[] gray, int w, int h, RawFaceCandidate f)
    {
        float dx = f.LeftEyeX - f.RightEyeX;
        float dy = f.LeftEyeY - f.RightEyeY;
        float eyeDist = MathF.Sqrt(dx * dx + dy * dy);

        // Require sufficient resolution across eyes (>= 20px) and up to 3/4 portrait yaw (rejecting extreme 90-deg side profiles)
        if (eyeDist < 20f || MathF.Abs(dy) > eyeDist * 0.40f)
            return false;

        float midEyeX = (f.RightEyeX + f.LeftEyeX) * 0.5f;
        if (MathF.Abs(f.NoseX - midEyeX) > eyeDist * 0.58f)
            return false;

        double rOpen = MeasureEyeOpenness(gray, w, h, f.RightEyeX, f.RightEyeY, eyeDist);
        double lOpen = MeasureEyeOpenness(gray, w, h, f.LeftEyeX, f.LeftEyeY, eyeDist);
        if (rOpen < 0 || lOpen < 0)
            return false;

        return rOpen < 8.5 && lOpen < 8.5;
    }

    private static double MeasureEyeOpenness(byte[] gray, int w, int h, float cx, float cy, float eyeDist)
    {
        int halfW = Math.Max(3, (int)MathF.Round(eyeDist * 0.14f));
        int halfH = Math.Max(2, (int)MathF.Round(eyeDist * 0.08f));

        int x0 = (int)MathF.Round(cx) - halfW;
        int x1 = (int)MathF.Round(cx) + halfW;
        int y0 = (int)MathF.Round(cy) - halfH;
        int y1 = (int)MathF.Round(cy) + halfH;
        if (x0 < 1 || y0 < 1 || x1 >= w - 1 || y1 >= h - 1)
            return -1;

        double horizGradSum = 0;
        double sum = 0, sumSq = 0;
        int count = 0;

        for (int y = y0; y <= y1; y++)
        {
            int row = y * w;
            for (int x = x0; x <= x1; x++)
            {
                byte v = gray[row + x];
                sum += v;
                sumSq += (double)v * v;
                // Horizontal derivative specifically responds to vertical iris/pupil-to-sclera edges
                // while ignoring horizontal closed-eyelid lash lines!
                horizGradSum += Math.Abs(gray[row + x + 1] - gray[row + x - 1]);
                count++;
            }
        }

        if (count == 0) return -1;
        double avgHorizGrad = horizGradSum / count;
        double mean = sum / count;
        double stdDev = Math.Sqrt(Math.Max(0.0, (sumSq / count) - (mean * mean)));

        return avgHorizGrad * 0.55 + stdDev * 0.25;
    }

    #endregion

    #region MobileNetV2 ONNX Semantic Scene & Object Auto-Tagger

    private List<string> RunMobileNetSceneTagging(byte[] rgb, int srcW, int srcH)
    {
        const int Size = 224;
        var input = new float[1 * 3 * Size * Size];
        int plane = Size * Size;

        // Center-biased resize to 224x224 with ImageNet mean/std normalization
        float[] mean = [0.485f, 0.456f, 0.406f];
        float[] std = [0.229f, 0.224f, 0.225f];

        int side = Math.Min(srcW, srcH);
        int offX = (srcW - side) / 2;
        int offY = (srcH - side) / 2;

        for (int dy = 0; dy < Size; dy++)
        {
            int sy = Math.Clamp(offY + (dy * side / Size), 0, srcH - 1);
            int srcRow = sy * srcW;
            int dstRow = dy * Size;
            for (int dx = 0; dx < Size; dx++)
            {
                int sx = Math.Clamp(offX + (dx * side / Size), 0, srcW - 1);
                int sp = (srcRow + sx) * 3;
                int dp = dstRow + dx;

                input[dp] = ((rgb[sp] / 255f) - mean[0]) / std[0];
                input[plane + dp] = ((rgb[sp + 1] / 255f) - mean[1]) / std[1];
                input[2 * plane + dp] = ((rgb[sp + 2] / 255f) - mean[2]) / std[2];
            }
        }

        string inputName;
        float[] logits;
        lock (_sceneLock)
        {
            inputName = _sceneSession!.InputMetadata.Keys.First();
            var tensor = new DenseTensor<float>(input, [1, 3, Size, Size]);
            using var res = _sceneSession.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
            logits = res.First().AsEnumerable<float>().ToArray();
        }

        if (logits.Length < 1000)
            return [];

        // Numerically stable softmax
        float maxLogit = logits.Max();
        double expSum = 0;
        var probs = new double[1000];
        for (int i = 0; i < 1000; i++)
        {
            probs[i] = Math.Exp(logits[i] - maxLogit);
            expSum += probs[i];
        }
        for (int i = 0; i < 1000; i++)
            probs[i] /= expSum;

        // Aggregate probability mass over semantic ImageNet-1000 groups
        var categoryScores = new (string Tag, double Mass)[]
        {
            ("강아지", SumRange(probs, 151, 268)),
            ("고양이", SumRange(probs, 281, 287)),
            ("야생동물·새", SumRange(probs, 7, 150) + SumRange(probs, 288, 397)),
            ("음식·카페", SumRange(probs, 923, 969) + SumIndices(probs, 504, 737, 898, 899, 968)),
            ("바다·해변", SumIndices(probs, 973, 974, 975, 978, 449, 510, 628, 724, 780, 814, 833, 914)),
            ("산·자연", SumIndices(probs, 970, 971, 972, 976, 977, 979, 980)),
            ("꽃·식물", SumRange(probs, 985, 998)),
            ("자동차·교통", SumIndices(probs, 407, 436, 468, 511, 555, 569, 609, 627, 654, 656, 675, 705, 717, 734, 751, 757, 817, 829, 864, 867, 404, 895)),
            ("건축·실내", SumIndices(probs, 483, 497, 498, 536, 580, 663, 668, 698, 706, 762, 832, 873, 526, 532, 559, 765, 831, 857)),
            ("문서·화면", SumIndices(probs, 916, 921, 922, 527, 620, 664, 681, 782))
        };

        return categoryScores
            .Where(c => c.Mass >= 0.24)
            .OrderByDescending(c => c.Mass)
            .Take(2)
            .Select(c => c.Tag)
            .ToList();
    }

    private static double SumRange(double[] probs, int startInclusive, int endInclusive)
    {
        double s = 0;
        for (int i = startInclusive; i <= endInclusive && i < probs.Length; i++)
            s += probs[i];
        return s;
    }

    private static double SumIndices(double[] probs, params int[] indices)
    {
        double s = 0;
        foreach (int idx in indices)
            if (idx >= 0 && idx < probs.Length) s += probs[idx];
        return s;
    }

    #endregion

    public void Dispose()
    {
        _faceSession?.Dispose();
        _sceneSession?.Dispose();
    }
}
