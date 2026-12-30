using Avalonia.Media.Imaging;

namespace FlashView.Models;

public sealed class AnimationFrame
{
    public required Bitmap Image { get; init; }
    public required int DelayMs { get; init; }
}

public sealed class DecodedImage
{
    public required string FullPath { get; init; }
    public required Bitmap Image { get; init; }
    public required int PixelWidth { get; init; }
    public required int PixelHeight { get; init; }
    public required long EstimatedMemoryBytes { get; init; }
    public required double DecodeTimeMs { get; init; }
    public required string DecoderUsed { get; init; }
    public List<AnimationFrame>? AnimationFrames { get; init; }
    public bool IsAnimated => AnimationFrames is { Count: > 1 };
}
