using FlashView.Services;

namespace FlashView.Models;

public enum AnnotationKind
{
    Rectangle,
    Arrow,
    Mosaic,
    Text
}

public sealed class EditAnnotation
{
    public AnnotationKind Kind { get; set; }
    // Normalized 0..1 coordinates relative to the displayed image
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public string ColorHex { get; set; } = "#FF4B4B";
    public double StrokeWidth { get; set; } = 4.0;
    public string Text { get; set; } = "";
    public int MosaicBlockSize { get; set; } = 16;

    public EditAnnotation Clone() => new()
    {
        Kind = Kind,
        X1 = X1,
        Y1 = Y1,
        X2 = X2,
        Y2 = Y2,
        ColorHex = ColorHex,
        StrokeWidth = StrokeWidth,
        Text = Text,
        MosaicBlockSize = MosaicBlockSize
    };

    public bool ValueEquals(EditAnnotation other) =>
        Kind == other.Kind &&
        Math.Abs(X1 - other.X1) < 0.0001 &&
        Math.Abs(Y1 - other.Y1) < 0.0001 &&
        Math.Abs(X2 - other.X2) < 0.0001 &&
        Math.Abs(Y2 - other.Y2) < 0.0001 &&
        ColorHex == other.ColorHex &&
        Math.Abs(StrokeWidth - other.StrokeWidth) < 0.01 &&
        Text == other.Text &&
        MosaicBlockSize == other.MosaicBlockSize;
}

public sealed class NormalizedRect
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; } = 1.0;
    public double H { get; set; } = 1.0;

    public bool IsFull => X <= 0.001 && Y <= 0.001 && W >= 0.999 && H >= 0.999;

    public NormalizedRect Clone() => new() { X = X, Y = Y, W = W, H = H };

    public bool ValueEquals(NormalizedRect other) =>
        Math.Abs(X - other.X) < 0.0001 &&
        Math.Abs(Y - other.Y) < 0.0001 &&
        Math.Abs(W - other.W) < 0.0001 &&
        Math.Abs(H - other.H) < 0.0001;
}

public sealed class EditParameters
{
    // Light & Color
    public double Exposure { get; set; }      // -2.0 .. +2.0 EV
    public double Brightness { get; set; }    // -100 .. +100
    public double Contrast { get; set; }      // -100 .. +100
    public double Highlights { get; set; }    // -100 .. +100
    public double Shadows { get; set; }       // -100 .. +100
    public double Saturation { get; set; }    // -100 .. +100
    public double Temperature { get; set; }   // -100 .. +100
    public double Sharpness { get; set; }     // 0 .. 100

    // Geometry
    public double StraightenAngle { get; set; } // -45 .. +45 deg
    public NormalizedRect Crop { get; set; } = new();

    // Markup & Mosaic
    public List<EditAnnotation> Annotations { get; set; } = [];

    // Resize & Compression (integrated)
    public ResizeMode ResizeMode { get; set; } = ResizeMode.KeepOriginal;
    public int ResizeWidth { get; set; } = 1920;
    public int ResizeHeight { get; set; } = 1080;
    public bool ResizeKeepAspectRatio { get; set; } = true;
    public int ResizePercent { get; set; } = 50;
    public int ResizeMaxDimension { get; set; } = 1920;
    public ResizeOutputFormat OutputFormat { get; set; } = ResizeOutputFormat.KeepOriginal;
    public int OutputQuality { get; set; } = 92;
    public bool UseTargetFileSize { get; set; } = false;
    public int TargetFileSizeKB { get; set; } = 500;
    public bool StripMetadata { get; set; } = false;

    public bool HasAnyEdit =>
        Math.Abs(Exposure) > 0.01 ||
        Math.Abs(Brightness) > 0.5 ||
        Math.Abs(Contrast) > 0.5 ||
        Math.Abs(Highlights) > 0.5 ||
        Math.Abs(Shadows) > 0.5 ||
        Math.Abs(Saturation) > 0.5 ||
        Math.Abs(Temperature) > 0.5 ||
        Sharpness > 0.5 ||
        Math.Abs(StraightenAngle) > 0.05 ||
        !Crop.IsFull ||
        Annotations.Count > 0 ||
        ResizeMode != ResizeMode.KeepOriginal ||
        OutputFormat != ResizeOutputFormat.KeepOriginal ||
        UseTargetFileSize ||
        StripMetadata;

    public void ResetToneAndColor()
    {
        Exposure = 0;
        Brightness = 0;
        Contrast = 0;
        Highlights = 0;
        Shadows = 0;
        Saturation = 0;
        Temperature = 0;
        Sharpness = 0;
    }

    public void ResetResizeAndOutput()
    {
        ResizeMode = ResizeMode.KeepOriginal;
        OutputFormat = ResizeOutputFormat.KeepOriginal;
        OutputQuality = 92;
        UseTargetFileSize = false;
        TargetFileSizeKB = 500;
        StripMetadata = false;
    }

    public void ResetAll()
    {
        ResetToneAndColor();
        ResetResizeAndOutput();
        StraightenAngle = 0;
        Crop = new NormalizedRect();
        Annotations.Clear();
    }

    public EditParameters Clone() => new()
    {
        Exposure = Exposure,
        Brightness = Brightness,
        Contrast = Contrast,
        Highlights = Highlights,
        Shadows = Shadows,
        Saturation = Saturation,
        Temperature = Temperature,
        Sharpness = Sharpness,
        StraightenAngle = StraightenAngle,
        Crop = Crop.Clone(),
        Annotations = Annotations.Select(a => a.Clone()).ToList(),
        ResizeMode = ResizeMode,
        ResizeWidth = ResizeWidth,
        ResizeHeight = ResizeHeight,
        ResizeKeepAspectRatio = ResizeKeepAspectRatio,
        ResizePercent = ResizePercent,
        ResizeMaxDimension = ResizeMaxDimension,
        OutputFormat = OutputFormat,
        OutputQuality = OutputQuality,
        UseTargetFileSize = UseTargetFileSize,
        TargetFileSizeKB = TargetFileSizeKB,
        StripMetadata = StripMetadata
    };

    public void CopyFrom(EditParameters src)
    {
        Exposure = src.Exposure;
        Brightness = src.Brightness;
        Contrast = src.Contrast;
        Highlights = src.Highlights;
        Shadows = src.Shadows;
        Saturation = src.Saturation;
        Temperature = src.Temperature;
        Sharpness = src.Sharpness;
        StraightenAngle = src.StraightenAngle;
        Crop = src.Crop.Clone();
        Annotations = src.Annotations.Select(a => a.Clone()).ToList();
        ResizeMode = src.ResizeMode;
        ResizeWidth = src.ResizeWidth;
        ResizeHeight = src.ResizeHeight;
        ResizeKeepAspectRatio = src.ResizeKeepAspectRatio;
        ResizePercent = src.ResizePercent;
        ResizeMaxDimension = src.ResizeMaxDimension;
        OutputFormat = src.OutputFormat;
        OutputQuality = src.OutputQuality;
        UseTargetFileSize = src.UseTargetFileSize;
        TargetFileSizeKB = src.TargetFileSizeKB;
        StripMetadata = src.StripMetadata;
    }

    public bool ValueEquals(EditParameters other)
    {
        if (Math.Abs(Exposure - other.Exposure) > 0.001 ||
            Math.Abs(Brightness - other.Brightness) > 0.05 ||
            Math.Abs(Contrast - other.Contrast) > 0.05 ||
            Math.Abs(Highlights - other.Highlights) > 0.05 ||
            Math.Abs(Shadows - other.Shadows) > 0.05 ||
            Math.Abs(Saturation - other.Saturation) > 0.05 ||
            Math.Abs(Temperature - other.Temperature) > 0.05 ||
            Math.Abs(Sharpness - other.Sharpness) > 0.05 ||
            Math.Abs(StraightenAngle - other.StraightenAngle) > 0.01 ||
            !Crop.ValueEquals(other.Crop) ||
            ResizeMode != other.ResizeMode ||
            ResizeWidth != other.ResizeWidth ||
            ResizeHeight != other.ResizeHeight ||
            ResizeKeepAspectRatio != other.ResizeKeepAspectRatio ||
            ResizePercent != other.ResizePercent ||
            ResizeMaxDimension != other.ResizeMaxDimension ||
            OutputFormat != other.OutputFormat ||
            OutputQuality != other.OutputQuality ||
            UseTargetFileSize != other.UseTargetFileSize ||
            TargetFileSizeKB != other.TargetFileSizeKB ||
            StripMetadata != other.StripMetadata ||
            Annotations.Count != other.Annotations.Count)
        {
            return false;
        }

        for (int i = 0; i < Annotations.Count; i++)
        {
            if (!Annotations[i].ValueEquals(other.Annotations[i]))
                return false;
        }
        return true;
    }
}
