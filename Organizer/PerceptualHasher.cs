using System.Numerics;

namespace FlashView.Organizer;

public readonly record struct ImageFeatureMetrics(
    ulong DHash,
    ulong PHash,
    ulong ColorSig,
    double FocusScore,
    double BrightnessMean,
    ExposureIssue ExposureIssue);

/// <summary>
/// Pure-C# perceptual hashing (64-bit dHash + 64-bit 2D-DCT pHash + 64-bit spatial color signature),
/// center-weighted Laplacian focus sharpness, and exposure clipping analysis.
/// Operates on compact RGB buffers for high speed and low memory footprint.
/// </summary>
public static class PerceptualHasher
{
    private const int DctSize = 32;
    private static readonly double[,] CosTable = BuildCosTable();

    private static double[,] BuildCosTable()
    {
        var t = new double[8, DctSize];
        for (int u = 0; u < 8; u++)
        {
            double factor = u == 0 ? Math.Sqrt(1.0 / DctSize) : Math.Sqrt(2.0 / DctSize);
            for (int x = 0; x < DctSize; x++)
            {
                t[u, x] = factor * Math.Cos(((2 * x + 1) * u * Math.PI) / (2.0 * DctSize));
            }
        }
        return t;
    }

    /// <summary>
    /// Computes all perceptual hashes and quality metrics from an interleaved RGB24 buffer.
    /// </summary>
    public static ImageFeatureMetrics ComputeFromRgb24(ReadOnlySpan<byte> rgb, int width, int height)
    {
        if (width < 4 || height < 4 || rgb.Length < width * height * 3)
            return default;

        // 1. Convert to grayscale buffer once + compute exposure statistics
        int totalPixels = width * height;
        byte[] gray = new byte[totalPixels];
        long lumaSum = 0;
        int darkClipped = 0;
        int brightClipped = 0;

        for (int i = 0; i < totalPixels; i++)
        {
            int idx = i * 3;
            byte r = rgb[idx];
            byte g = rgb[idx + 1];
            byte b = rgb[idx + 2];
            int y = (77 * r + 150 * g + 29 * b) >> 8;
            gray[i] = (byte)y;
            lumaSum += y;
            if (y <= 12) darkClipped++;
            else if (y >= 243) brightClipped++;
        }

        double meanBright = lumaSum / (double)totalPixels;
        double darkRatio = darkClipped / (double)totalPixels;
        double brightRatio = brightClipped / (double)totalPixels;

        var exposure = ExposureIssue.None;
        if (meanBright < 32.0 || darkRatio > 0.65)
            exposure = ExposureIssue.Underexposed;
        else if (meanBright > 228.0 || brightRatio > 0.60)
            exposure = ExposureIssue.Overexposed;

        // 2. 64-bit dHash (9x8 horizontal gradient)
        ulong dHash = ComputeDHash(gray, width, height);

        // 3. 64-bit pHash (32x32 -> 8x8 2D DCT low frequencies)
        ulong pHash = ComputePHash(gray, width, height);

        // 4. 64-bit spatial color signature (4x4 grid, 4 bits per cell: R/G/B dominant + luma)
        ulong colorSig = ComputeColorSignature(rgb, width, height);

        // 5. Center-weighted Laplacian focus sharpness (variance of 3x3 Laplacian response)
        double focusScore = ComputeLaplacianFocusScore(gray, width, height);

        return new ImageFeatureMetrics(dHash, pHash, colorSig, focusScore, meanBright, exposure);
    }

    private static ulong ComputeDHash(ReadOnlySpan<byte> gray, int w, int h)
    {
        Span<double> small = stackalloc double[9 * 8];
        DownsampleArea(gray, w, h, small, 9, 8);

        ulong hash = 0;
        for (int y = 0; y < 8; y++)
        {
            int row = y * 9;
            for (int x = 0; x < 8; x++)
            {
                hash = (hash << 1) | (small[row + x] > small[row + x + 1] ? 1UL : 0UL);
            }
        }
        return hash;
    }

    private static ulong ComputePHash(ReadOnlySpan<byte> gray, int w, int h)
    {
        double[] small = new double[DctSize * DctSize];
        DownsampleArea(gray, w, h, small, DctSize, DctSize);

        // Separable 2D DCT: keep only top-left 8x8 low-frequency block
        Span<double> tmp = stackalloc double[DctSize * 8]; // [y, u]
        for (int y = 0; y < DctSize; y++)
        {
            int rowOffset = y * DctSize;
            for (int u = 0; u < 8; u++)
            {
                double sum = 0;
                for (int x = 0; x < DctSize; x++)
                    sum += small[rowOffset + x] * CosTable[u, x];
                tmp[y * 8 + u] = sum;
            }
        }

        Span<double> dct = stackalloc double[64];
        for (int v = 0; v < 8; v++)
        {
            for (int u = 0; u < 8; u++)
            {
                double sum = 0;
                for (int y = 0; y < DctSize; y++)
                    sum += tmp[y * 8 + u] * CosTable[v, y];
                dct[v * 8 + u] = sum;
            }
        }

        // Median of the 63 AC coefficients (excluding DC at index 0)
        Span<double> ac = stackalloc double[63];
        dct.Slice(1, 63).CopyTo(ac);
        ac.Sort();
        double median = ac[31];

        ulong hash = 0;
        for (int i = 0; i < 64; i++)
        {
            bool bit = i == 0 ? dct[0] > 0 : dct[i] > median;
            hash = (hash << 1) | (bit ? 1UL : 0UL);
        }
        return hash;
    }

    /// <summary>
    /// 4x4 grid color signature: packs 4-bit quantized RGB/chroma fingerprint per block into 64 bits.
    /// Used to reject false-positive perceptual hash collisions between differently colored photos.
    /// </summary>
    private static ulong ComputeColorSignature(ReadOnlySpan<byte> rgb, int w, int h)
    {
        ulong sig = 0;
        for (int gy = 0; gy < 4; gy++)
        {
            int y0 = gy * h / 4;
            int y1 = Math.Max(y0 + 1, (gy + 1) * h / 4);
            for (int gx = 0; gx < 4; gx++)
            {
                int x0 = gx * w / 4;
                int x1 = Math.Max(x0 + 1, (gx + 1) * w / 4);

                long sr = 0, sg = 0, sb = 0;
                int cnt = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * w;
                    for (int x = x0; x < x1; x++)
                    {
                        int p = (row + x) * 3;
                        sr += rgb[p];
                        sg += rgb[p + 1];
                        sb += rgb[p + 2];
                        cnt++;
                    }
                }

                int r = (int)(sr / cnt);
                int g = (int)(sg / cnt);
                int b = (int)(sb / cnt);
                // 4 bits per cell: R-high(1), G-high(1), B-high(1), warm/cool(1)
                ulong nibble =
                    ((r >= 128 ? 1UL : 0UL) << 3) |
                    ((g >= 128 ? 1UL : 0UL) << 2) |
                    ((b >= 128 ? 1UL : 0UL) << 1) |
                    (r > b + 16 ? 1UL : 0UL);
                sig = (sig << 4) | nibble;
            }
        }
        return sig;
    }

    /// <summary>
    /// Computes center-weighted Laplacian variance (classic Pech-Pacheco focus measure).
    /// Higher values indicate sharper edges / better focus; blurry photos yield very low scores.
    /// </summary>
    private static double ComputeLaplacianFocusScore(ReadOnlySpan<byte> gray, int w, int h)
    {
        if (w < 6 || h < 6) return 0.0;

        // Emphasize central 70% region where subjects usually reside while still sampling full frame
        int xMin = w / 8;
        int xMax = w - 1 - w / 8;
        int yMin = h / 8;
        int yMax = h - 1 - h / 8;
        if (xMax <= xMin || yMax <= yMin)
        {
            xMin = 1; xMax = w - 2;
            yMin = 1; yMax = h - 2;
        }

        double sum = 0;
        double sumSq = 0;
        long count = 0;

        for (int y = yMin; y <= yMax; y++)
        {
            int row = y * w;
            int up = (y - 1) * w;
            int down = (y + 1) * w;
            for (int x = xMin; x <= xMax; x++)
            {
                int lap = gray[up + x] + gray[down + x] + gray[row + x - 1] + gray[row + x + 1] - (4 * gray[row + x]);
                sum += lap;
                sumSq += (double)lap * lap;
                count++;
            }
        }

        if (count == 0) return 0.0;
        double mean = sum / count;
        double variance = (sumSq / count) - (mean * mean);
        return Math.Max(0.0, variance);
    }

    private static void DownsampleArea(ReadOnlySpan<byte> src, int srcW, int srcH, Span<double> dst, int dstW, int dstH)
    {
        for (int dy = 0; dy < dstH; dy++)
        {
            int y0 = dy * srcH / dstH;
            int y1 = Math.Max(y0 + 1, (dy + 1) * srcH / dstH);
            for (int dx = 0; dx < dstW; dx++)
            {
                int x0 = dx * srcW / dstW;
                int x1 = Math.Max(x0 + 1, (dx + 1) * srcW / dstW);
                long sum = 0;
                int cnt = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * srcW;
                    for (int x = x0; x < x1; x++)
                    {
                        sum += src[row + x];
                        cnt++;
                    }
                }
                dst[dy * dstW + dx] = sum / (double)cnt;
            }
        }
    }

    public static int HammingDistance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>
    /// Combined perceptual distance (0 = identical, lower = more similar).
    /// Returns int.MaxValue if color signatures diverge dramatically (prevents false matches).
    /// </summary>
    public static int CombinedDistance(
        ulong dHashA, ulong pHashA, ulong? colorA,
        ulong dHashB, ulong pHashB, ulong? colorB)
    {
        int dDist = HammingDistance(dHashA, dHashB);
        int pDist = HammingDistance(pHashA, pHashB);

        if (colorA.HasValue && colorB.HasValue)
        {
            int cDist = HammingDistance(colorA.Value, colorB.Value);
            // Reject scenes with distinct color palettes even if geometric layout looks similar
            if (cDist > 16)
                return int.MaxValue;
        }

        // Minimum-weighted average favors strong agreement on either DCT pHash or gradient dHash
        return (dDist + pDist + Math.Min(dDist, pDist)) / 3;
    }
}
