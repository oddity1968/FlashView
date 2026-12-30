using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FlashView.Models;
using ImageMagick;
using ImageMagick.Drawing;

namespace FlashView.Services;

public sealed class PreviewBuffer
{
    public required byte[] BgraPixels { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int OriginalWidth { get; init; }
    public required int OriginalHeight { get; init; }
}

public static class PhotoEditEngine
{
    public static Task<PreviewBuffer> LoadPreviewBufferAsync(string filePath, int maxDim = 1280)
    {
        return Task.Run(() =>
        {
            using var img = new MagickImage(filePath);
            img.AutoOrient();
            int origW = (int)img.Width;
            int origH = (int)img.Height;

            if (origW > maxDim || origH > maxDim)
            {
                img.FilterType = FilterType.Triangle;
                img.Resize(new MagickGeometry((uint)maxDim, (uint)maxDim) { Greater = true });
            }

            int w = (int)img.Width;
            int h = (int)img.Height;
            using var pixels = img.GetPixelsUnsafe();
            byte[] bgra = pixels.ToByteArray(PixelMapping.BGRA)
                          ?? throw new InvalidOperationException("픽셀 버퍼를 읽을 수 없습니다.");

            return new PreviewBuffer
            {
                BgraPixels = bgra,
                Width = w,
                Height = h,
                OriginalWidth = origW,
                OriginalHeight = origH
            };
        });
    }

    /// <summary>
    /// Fast parallel tone/color/sharpen/mosaic processor (~3-8ms on 1280px preview).
    /// </summary>
    public static void ProcessPixels(byte[] src, byte[] dst, int width, int height, EditParameters p)
    {
        int stride = width * 4;
        float exposureMul = (float)Math.Pow(2.0, p.Exposure);
        float brightOffset = (float)(p.Brightness / 100.0 * 0.35);
        float contrastFactor = (float)Math.Pow((100.0 + p.Contrast) / 100.0, 2.0);
        float highlights = (float)(p.Highlights / 100.0 * 0.45);
        float shadows = (float)(p.Shadows / 100.0 * 0.45);
        float satFactor = (float)((100.0 + p.Saturation) / 100.0);
        float tempShift = (float)(p.Temperature / 100.0 * 0.16);

        bool hasTone = Math.Abs(p.Exposure) > 0.005 ||
                       Math.Abs(p.Brightness) > 0.1 ||
                       Math.Abs(p.Contrast) > 0.1 ||
                       Math.Abs(p.Highlights) > 0.1 ||
                       Math.Abs(p.Shadows) > 0.1 ||
                       Math.Abs(p.Saturation) > 0.1 ||
                       Math.Abs(p.Temperature) > 0.1;

        if (!hasTone)
        {
            Buffer.BlockCopy(src, 0, dst, 0, src.Length);
        }
        else
        {
            Parallel.For(0, height, y =>
            {
                int row = y * stride;
                for (int x = 0; x < width; x++)
                {
                    int idx = row + (x * 4);
                    float b = src[idx] * (1f / 255f);
                    float g = src[idx + 1] * (1f / 255f);
                    float r = src[idx + 2] * (1f / 255f);
                    byte a = src[idx + 3];

                    // 1. Exposure
                    r *= exposureMul;
                    g *= exposureMul;
                    b *= exposureMul;

                    // 2. Highlights & Shadows (smooth luminance-weighted adjustment)
                    if (Math.Abs(highlights) > 0.001f || Math.Abs(shadows) > 0.001f)
                    {
                        float luma = Math.Clamp(0.2126f * r + 0.7152f * g + 0.0722f * b, 0f, 1f);
                        float shadowMask = (1f - luma) * (1f - luma);
                        float highMask = luma * luma;
                        float delta = (shadows * shadowMask) + (highlights * highMask);
                        r += delta;
                        g += delta;
                        b += delta;
                    }

                    // 3. Brightness & Contrast
                    r = (r - 0.5f) * contrastFactor + 0.5f + brightOffset;
                    g = (g - 0.5f) * contrastFactor + 0.5f + brightOffset;
                    b = (b - 0.5f) * contrastFactor + 0.5f + brightOffset;

                    // 4. Color Temperature (warm: +R/-B, cool: -R/+B)
                    if (Math.Abs(tempShift) > 0.001f)
                    {
                        r += tempShift;
                        g += tempShift * 0.15f;
                        b -= tempShift;
                    }

                    // 5. Saturation (Rec.709 luminance preserving)
                    if (Math.Abs(satFactor - 1f) > 0.005f)
                    {
                        float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                        r = luma + (r - luma) * satFactor;
                        g = luma + (g - luma) * satFactor;
                        b = luma + (b - luma) * satFactor;
                    }

                    dst[idx] = ClampByte(b);
                    dst[idx + 1] = ClampByte(g);
                    dst[idx + 2] = ClampByte(r);
                    dst[idx + 3] = a;
                }
            });
        }

        // 6. Fast 3x3 Unsharp Mask Sharpening
        if (p.Sharpness > 1.0)
        {
            ApplyFastSharpen(dst, width, height, (float)(p.Sharpness / 100.0 * 1.15));
        }

        // 7. Apply Mosaic Annotations directly to pixels
        foreach (var ann in p.Annotations)
        {
            if (ann.Kind == AnnotationKind.Mosaic)
            {
                ApplyMosaic(dst, width, height, ann);
            }
        }
    }

    private static void ApplyFastSharpen(byte[] buf, int width, int height, float amount)
    {
        if (width < 3 || height < 3) return;
        byte[] copy = new byte[buf.Length];
        Buffer.BlockCopy(buf, 0, copy, 0, buf.Length);
        int stride = width * 4;

        Parallel.For(1, height - 1, y =>
        {
            int row = y * stride;
            int rowUp = (y - 1) * stride;
            int rowDn = (y + 1) * stride;

            for (int x = 1; x < width - 1; x++)
            {
                int i = row + (x * 4);
                int iL = i - 4;
                int iR = i + 4;
                int iU = rowUp + (x * 4);
                int iD = rowDn + (x * 4);

                for (int c = 0; c < 3; c++)
                {
                    int center = copy[i + c];
                    int blur = (copy[iL + c] + copy[iR + c] + copy[iU + c] + copy[iD + c]) >> 2;
                    int sharp = (int)(center + (center - blur) * amount);
                    buf[i + c] = (byte)Math.Clamp(sharp, 0, 255);
                }
            }
        });
    }

    private static void ApplyMosaic(byte[] buf, int width, int height, EditAnnotation ann)
    {
        int x1 = Math.Clamp((int)(Math.Min(ann.X1, ann.X2) * width), 0, width - 1);
        int y1 = Math.Clamp((int)(Math.Min(ann.Y1, ann.Y2) * height), 0, height - 1);
        int x2 = Math.Clamp((int)(Math.Max(ann.X1, ann.X2) * width), 0, width);
        int y2 = Math.Clamp((int)(Math.Max(ann.Y1, ann.Y2) * height), 0, height);
        if (x2 <= x1 || y2 <= y1) return;

        int block = Math.Max(6, (int)(Math.Max(width, height) / 72.0));
        int stride = width * 4;

        for (int by = y1; by < y2; by += block)
        {
            int ey = Math.Min(by + block, y2);
            for (int bx = x1; bx < x2; bx += block)
            {
                int ex = Math.Min(bx + block, x2);
                long sumB = 0, sumG = 0, sumR = 0;
                int count = 0;

                for (int y = by; y < ey; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < ex; x++)
                    {
                        int idx = row + x * 4;
                        sumB += buf[idx];
                        sumG += buf[idx + 1];
                        sumR += buf[idx + 2];
                        count++;
                    }
                }

                if (count == 0) continue;
                byte avgB = (byte)(sumB / count);
                byte avgG = (byte)(sumG / count);
                byte avgR = (byte)(sumR / count);

                for (int y = by; y < ey; y++)
                {
                    int row = y * stride;
                    for (int x = bx; x < ex; x++)
                    {
                        int idx = row + x * 4;
                        buf[idx] = avgB;
                        buf[idx + 1] = avgG;
                        buf[idx + 2] = avgR;
                    }
                }
            }
        }
    }

    public static void CopyToWriteableBitmap(byte[] bgra, int width, int height, WriteableBitmap wb)
    {
        using var fb = wb.Lock();
        int srcStride = width * 4;
        if (fb.RowBytes == srcStride)
        {
            Marshal.Copy(bgra, 0, fb.Address, bgra.Length);
        }
        else
        {
            for (int y = 0; y < height; y++)
                Marshal.Copy(bgra, y * srcStride, fb.Address + y * fb.RowBytes, srcStride);
        }
    }

    /// <summary>
    /// Computes histogram-based Auto-Enhance tone parameters in ~2ms.
    /// </summary>
    public static void ApplyAutoEnhance(PreviewBuffer buf, EditParameters p)
    {
        int[] hist = new int[256];
        int total = buf.Width * buf.Height;
        byte[] src = buf.BgraPixels;

        for (int i = 0; i < src.Length; i += 4)
        {
            int luma = (int)(0.2126 * src[i + 2] + 0.7152 * src[i + 1] + 0.0722 * src[i]);
            hist[Math.Clamp(luma, 0, 255)]++;
        }

        int lowCut = (int)(total * 0.02);
        int highCut = (int)(total * 0.98);
        int sum = 0;
        int p2 = 0, p98 = 255;
        double meanSum = 0;

        for (int i = 0; i < 256; i++)
        {
            sum += hist[i];
            meanSum += (double)i * hist[i];
            if (p2 == 0 && sum >= lowCut) p2 = i;
            if (sum >= highCut) { p98 = i; break; }
        }

        double mean = meanSum / Math.Max(1, total);
        double range = Math.Max(30, p98 - p2);

        p.ResetToneAndColor();
        // Gently bring midtone toward ~124
        double evShift = Math.Clamp((124.0 - mean) / 140.0, -0.55, 0.75);
        p.Exposure = Math.Round(evShift, 2);
        // Boost contrast if histogram is narrow
        p.Contrast = Math.Round(Math.Clamp((215.0 - range) * 0.28, 4, 28), 0);
        // Lift shadows gently if dark, recover highlights if bright
        p.Shadows = mean < 105 ? 18 : 8;
        p.Highlights = p98 > 245 ? -15 : -5;
        p.Saturation = 12;
        p.Sharpness = 18;
    }

    public static Task ExportFullResolutionAsync(
        string sourcePath,
        string destinationPath,
        EditParameters p,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var img = new MagickImage(sourcePath);
            img.AutoOrient();

            int w = (int)img.Width;
            int h = (int)img.Height;

            using (var pixels = img.GetPixelsUnsafe())
            {
                byte[] src = pixels.ToByteArray(PixelMapping.BGRA)
                             ?? throw new InvalidOperationException("원본 픽셀을 읽을 수 없습니다.");
                byte[] dst = new byte[src.Length];
                ProcessPixels(src, dst, w, h, p);

                var readSettings = new PixelReadSettings((uint)w, (uint)h, StorageType.Char, PixelMapping.BGRA);
                img.ReadPixels(dst, readSettings);
            }

            ct.ThrowIfCancellationRequested();

            // Draw vector annotations (Rectangle, Arrow, Text) at full resolution
            var vectorAnns = p.Annotations.Where(a => a.Kind != AnnotationKind.Mosaic).ToList();
            if (vectorAnns.Count > 0)
            {
                double scale = Math.Max(w, h) / 1000.0;
                var drawables = new Drawables();
                foreach (var ann in vectorAnns)
                {
                    var color = new MagickColor(ann.ColorHex);
                    double strokeW = Math.Max(2.0, ann.StrokeWidth * scale);
                    double x1 = ann.X1 * w, y1 = ann.Y1 * h;
                    double x2 = ann.X2 * w, y2 = ann.Y2 * h;

                    if (ann.Kind == AnnotationKind.Rectangle)
                    {
                        drawables
                            .StrokeColor(color)
                            .StrokeWidth(strokeW)
                            .FillColor(MagickColors.Transparent)
                            .Rectangle(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
                    }
                    else if (ann.Kind == AnnotationKind.Arrow)
                    {
                        drawables
                            .StrokeColor(color)
                            .StrokeWidth(strokeW)
                            .FillColor(color)
                            .Line(x1, y1, x2, y2);

                        // Arrowhead
                        double angle = Math.Atan2(y2 - y1, x2 - x1);
                        double headLen = Math.Max(14.0, strokeW * 4.5);
                        double ax1 = x2 - headLen * Math.Cos(angle - Math.PI / 6.0);
                        double ay1 = y2 - headLen * Math.Sin(angle - Math.PI / 6.0);
                        double ax2 = x2 - headLen * Math.Cos(angle + Math.PI / 6.0);
                        double ay2 = y2 - headLen * Math.Sin(angle + Math.PI / 6.0);
                        drawables.Polygon(
                            new PointD(x2, y2),
                            new PointD(ax1, ay1),
                            new PointD(ax2, ay2));
                    }
                    else if (ann.Kind == AnnotationKind.Text && !string.IsNullOrWhiteSpace(ann.Text))
                    {
                        double fontSize = Math.Max(20.0, ann.StrokeWidth * 7.5 * scale);
                        drawables
                            .FontPointSize(fontSize)
                            .FillColor(color)
                            .StrokeColor(MagickColors.Black)
                            .StrokeWidth(Math.Max(1.0, scale * 0.8))
                            .Text(x1, y1 + fontSize, ann.Text);
                    }
                }
                drawables.Draw(img);
            }

            // Apply Straighten Rotation
            if (Math.Abs(p.StraightenAngle) > 0.05)
            {
                img.BackgroundColor = MagickColors.Black;
                img.Rotate(p.StraightenAngle);
            }

            // Apply Normalized Crop
            if (!p.Crop.IsFull)
            {
                int cw = (int)img.Width;
                int ch = (int)img.Height;
                int cx = Math.Clamp((int)Math.Round(p.Crop.X * cw), 0, cw - 1);
                int cy = Math.Clamp((int)Math.Round(p.Crop.Y * ch), 0, ch - 1);
                int cropW = Math.Clamp((int)Math.Round(p.Crop.W * cw), 1, cw - cx);
                int cropH = Math.Clamp((int)Math.Round(p.Crop.H * ch), 1, ch - cy);
                img.Crop(new MagickGeometry(cx, cy, (uint)cropW, (uint)cropH));
                img.ResetPage();
            }

            // Apply Integrated Resize (Lanczos)
            ApplyIntegratedResize(img, p);

            if (p.StripMetadata)
                img.Strip();

            var fmt = ResolveFormat(destinationPath, p.OutputFormat);
            var (bytes, _) = EncodeWithQualityOrTarget(img, fmt, p, ct);

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.WriteAllBytes(destinationPath, bytes);
        }, ct);
    }

    public static Task<ResizeEstimateResult> EstimateEditedSizeAsync(
        string sourcePath,
        EditParameters p,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            long origBytes = new FileInfo(sourcePath).Length;
            using var img = new MagickImage(sourcePath);
            img.AutoOrient();

            if (Math.Abs(p.StraightenAngle) > 0.05)
            {
                img.BackgroundColor = MagickColors.Black;
                img.Rotate(p.StraightenAngle);
            }

            if (!p.Crop.IsFull)
            {
                int cw = (int)img.Width;
                int ch = (int)img.Height;
                int cx = Math.Clamp((int)Math.Round(p.Crop.X * cw), 0, cw - 1);
                int cy = Math.Clamp((int)Math.Round(p.Crop.Y * ch), 0, ch - 1);
                int cropW = Math.Clamp((int)Math.Round(p.Crop.W * cw), 1, cw - cx);
                int cropH = Math.Clamp((int)Math.Round(p.Crop.H * ch), 1, ch - cy);
                img.Crop(new MagickGeometry(cx, cy, (uint)cropW, (uint)cropH));
                img.ResetPage();
            }

            ApplyIntegratedResize(img, p);
            if (p.StripMetadata) img.Strip();

            var fmt = ResolveFormat(sourcePath, p.OutputFormat);
            var (bytes, usedQ) = EncodeWithQualityOrTarget(img, fmt, p, ct);

            return new ResizeEstimateResult
            {
                OriginalBytes = origBytes,
                EstimatedBytes = bytes.Length,
                OutputWidth = (int)img.Width,
                OutputHeight = (int)img.Height,
                UsedQuality = usedQ
            };
        }, ct);
    }

    private static void ApplyIntegratedResize(MagickImage img, EditParameters p)
    {
        if (p.ResizeMode == ResizeMode.KeepOriginal) return;

        img.FilterType = FilterType.Lanczos;
        int srcW = (int)img.Width;
        int srcH = (int)img.Height;

        switch (p.ResizeMode)
        {
            case ResizeMode.ByPixels:
            {
                var geo = new MagickGeometry((uint)Math.Max(1, p.ResizeWidth), (uint)Math.Max(1, p.ResizeHeight))
                {
                    IgnoreAspectRatio = !p.ResizeKeepAspectRatio
                };
                img.Resize(geo);
                break;
            }
            case ResizeMode.ByPercent:
            {
                int pct = Math.Clamp(p.ResizePercent, 1, 400);
                if (pct != 100)
                {
                    uint w = (uint)Math.Max(1, (int)Math.Round(srcW * pct / 100.0));
                    uint h = (uint)Math.Max(1, (int)Math.Round(srcH * pct / 100.0));
                    img.Resize(new MagickGeometry(w, h) { IgnoreAspectRatio = true });
                }
                break;
            }
            case ResizeMode.ByMaxDimension:
            {
                int maxDim = Math.Max(16, p.ResizeMaxDimension);
                if (srcW > maxDim || srcH > maxDim)
                {
                    img.Resize(new MagickGeometry((uint)maxDim, (uint)maxDim) { Greater = true });
                }
                break;
            }
        }
    }

    private static MagickFormat ResolveFormat(string path, ResizeOutputFormat format) => format switch
    {
        ResizeOutputFormat.Jpeg => MagickFormat.Jpeg,
        ResizeOutputFormat.WebP => MagickFormat.WebP,
        ResizeOutputFormat.Png => MagickFormat.Png,
        ResizeOutputFormat.Avif => MagickFormat.Avif,
        _ => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => MagickFormat.Png,
            ".webp" => MagickFormat.WebP,
            ".avif" => MagickFormat.Avif,
            ".bmp" => MagickFormat.Bmp,
            ".tif" or ".tiff" => MagickFormat.Tiff,
            _ => MagickFormat.Jpeg
        }
    };

    private static (byte[] Bytes, int UsedQuality) EncodeWithQualityOrTarget(
        MagickImage img,
        MagickFormat fmt,
        EditParameters p,
        CancellationToken ct)
    {
        bool supportsLossy = fmt is MagickFormat.Jpeg or MagickFormat.WebP or MagickFormat.Avif;

        if (!p.UseTargetFileSize || !supportsLossy)
        {
            uint q = (uint)Math.Clamp(p.OutputQuality, 1, 100);
            img.Quality = q;
            using var ms = new MemoryStream();
            img.Write(ms, fmt);
            return (ms.ToArray(), (int)q);
        }

        long targetBytes = Math.Max(10, p.TargetFileSizeKB) * 1024L;
        byte[]? bestBytes = null;
        int bestQ = 10;
        int lo = 10, hi = 95;

        for (int iter = 0; iter < 6; iter++)
        {
            ct.ThrowIfCancellationRequested();
            int mid = (lo + hi) / 2;
            img.Quality = (uint)mid;
            using var ms = new MemoryStream();
            img.Write(ms, fmt);
            byte[] data = ms.ToArray();
            if (data.Length <= targetBytes)
            {
                bestBytes = data;
                bestQ = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (bestBytes is not null)
            return (bestBytes, bestQ);

        img.Quality = 10;
        using var fallback = new MemoryStream();
        img.Write(fallback, fmt);
        return (fallback.ToArray(), 10);
    }

    private static byte ClampByte(float v)
    {
        if (v <= 0f) return 0;
        if (v >= 1f) return 255;
        return (byte)(v * 255f + 0.5f);
    }
}
