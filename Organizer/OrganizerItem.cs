using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;

namespace FlashView.Organizer;

public sealed class OrganizerItem : INotifyPropertyChanged
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required long Size { get; init; }
    public required DateTime TakenAt { get; init; }
    public required string DateSource { get; init; } // "exif" | "mtime"
    public required string Kind { get; init; }       // "image" | "video"
    public required string Sha256 { get; init; }
    public ulong? AHash { get; init; }
    public double Sharpness { get; init; }

    public string Category { get; set; } = "";
    public string Reason { get; set; } = "";
    public List<string> Flags { get; set; } = [];

    public bool IsImage => Kind == "image";
    public bool IsVideo => Kind == "video";
    public bool HasScreenshotFlag => Flags.Contains("screenshot");
    public bool HasLargeVideoFlag => Flags.Contains("large_video");
    public string FormattedSize => Services.ExifService.FormatFileSize(Size);
    public string FormattedDate => TakenAt.ToString("yyyy-MM-dd HH:mm");

    private Bitmap? _thumbnail;
    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!ReferenceEquals(_thumbnail, value))
            {
                _thumbnail = value;
                OnPropertyChanged();
            }
        }
    }

    private bool _isChecked;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked != value)
            {
                _isChecked = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class OrganizerGroupSummary
{
    public required string Category { get; init; }
    public required int Count { get; init; }
    public required long Bytes { get; init; }

    public bool IsDeleteCandidate => Category.StartsWith("_삭제후보", StringComparison.Ordinal);
    public string DisplayTitle => Category.Replace("_삭제후보/", "🗑 ", StringComparison.Ordinal);
    public string DisplayStats => $"{Count}개 · {Services.ExifService.FormatFileSize(Bytes)}";
}

public readonly record struct ScanProgress(int Scanned, int Total);
