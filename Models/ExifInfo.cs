namespace FlashView.Models;

public sealed class ExifRow
{
    public required string Label { get; init; }
    public required string Value { get; init; }
}

public sealed class ExifInfo
{
    public List<ExifRow> BasicRows { get; } = [];
    public List<ExifRow> CameraRows { get; } = [];
    public List<ExifRow> ExtraRows { get; } = [];
}
