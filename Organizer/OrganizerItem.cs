using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;

namespace FlashView.Organizer;

public enum PickStatus
{
    Unflagged = 0,
    Pick = 1,
    Reject = 2
}

public enum ColorLabel
{
    None = 0,
    Red = 1,
    Yellow = 2,
    Green = 3,
    Blue = 4,
    Purple = 5
}

public enum ClusterKind
{
    None = 0,
    ExactDuplicate = 1,
    Similar = 2,
    Burst = 3
}

public enum ExposureIssue
{
    None = 0,
    Underexposed = 1,
    Overexposed = 2
}

public sealed class OrganizerItem : INotifyPropertyChanged
{
    private string _path = "";
    public required string Path
    {
        get => _path;
        set
        {
            if (_path != value)
            {
                _path = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DirectoryPath));
            }
        }
    }

    private string _name = "";
    public required string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                OnPropertyChanged();
            }
        }
    }

    public string DirectoryPath => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string Extension => System.IO.Path.GetExtension(Name).TrimStart('.').ToLowerInvariant();

    public required long Size { get; init; }
    public DateTime LastWriteTime { get; init; }
    public DateTime TakenAt { get; set; }
    public required string DateSource { get; set; } // "exif" | "filename" | "mtime"
    public required string Kind { get; init; }       // "image" | "raw" | "video"
    public bool IsCorrupt { get; init; }

    // Media & EXIF metadata
    public int Width { get; init; }
    public int Height { get; init; }
    public string CameraMake { get; init; } = "";
    public string CameraModel { get; init; } = "";
    public string LensModel { get; init; } = "";
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string LocationName { get; init; } = "";

    // Fingerprints & Quality metrics
    public string PartialHash { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public ulong? DHash { get; init; }
    public ulong? PHash { get; init; }
    public ulong? ColorSig { get; init; }
    public double FocusScore { get; init; }       // Laplacian edge variance
    public double BrightnessMean { get; init; }   // 0..255
    public ExposureIssue ExposureIssue { get; init; }

    // Companion files paired with this item (e.g., RAW+JPG, HEIC+MOV Live Photo, .xmp)
    public List<string> CompanionPaths { get; set; } = [];
    public bool IsInReferenceFolder { get; set; }

    // Culling & user metadata (persisted in SQLite & exportable to XMP)
    private PickStatus _pickStatus = PickStatus.Unflagged;
    public PickStatus PickStatus
    {
        get => _pickStatus;
        set
        {
            if (_pickStatus != value)
            {
                _pickStatus = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPicked));
                OnPropertyChanged(nameof(IsRejected));
                OnPropertyChanged(nameof(PickBadgeText));
                OnPropertyChanged(nameof(PickBadgeBg));
            }
        }
    }

    private int _rating;
    public int Rating
    {
        get => _rating;
        set
        {
            int clamped = Math.Clamp(value, 0, 5);
            if (_rating != clamped)
            {
                _rating = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasRating));
                OnPropertyChanged(nameof(RatingStars));
            }
        }
    }

    private ColorLabel _colorLabel = ColorLabel.None;
    public ColorLabel ColorLabel
    {
        get => _colorLabel;
        set
        {
            if (_colorLabel != value)
            {
                _colorLabel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasColorLabel));
                OnPropertyChanged(nameof(ColorLabelHex));
            }
        }
    }

    public List<string> Tags { get; set; } = [];
    public string TagsSummary => Tags.Count == 0 ? "" : string.Join(", ", Tags);

    // Local AI analysis results (persisted in SQLite ai_cache)
    private int _faceCount;
    public int FaceCount
    {
        get => _faceCount;
        set
        {
            if (_faceCount != value)
            {
                _faceCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasFaces));
                OnPropertyChanged(nameof(FaceBadgeText));
            }
        }
    }

    private bool _hasBlinkSuspect;
    public bool HasBlinkSuspect
    {
        get => _hasBlinkSuspect;
        set
        {
            if (_hasBlinkSuspect != value)
            {
                _hasBlinkSuspect = value;
                OnPropertyChanged();
            }
        }
    }

    public double FaceFocusScore { get; set; }
    public List<string> AiTags { get; set; } = [];
    public int AiAnalyzedMask { get; set; }

    public bool HasFaces => FaceCount > 0;
    public string FaceBadgeText => FaceCount > 0 ? $"👤 {FaceCount}" : "";
    public string AiHudSummary
    {
        get
        {
            var parts = new List<string>(3);
            if (FaceCount > 0)
                parts.Add($"인물 {FaceCount}명 (얼굴초점 {FaceFocusScore:F0})");
            if (HasBlinkSuspect)
                parts.Add("⚠ 눈감김 의심");
            var sceneOnly = AiTags.Where(t => t is not ("인물" or "독사진" or "단체사진" or "클로즈업" or "눈감김의심")).ToList();
            if (sceneOnly.Count > 0)
                parts.Add(string.Join("·", sceneOnly));
            return string.Join(" · ", parts);
        }
    }

    // Classification & Cluster assignment
    public int ClusterId { get; set; }
    public ClusterKind ClusterKind { get; set; }
    public int ClusterDistance { get; set; }

    private bool _isClusterRepresentative;
    public bool IsClusterRepresentative
    {
        get => _isClusterRepresentative;
        set
        {
            if (_isClusterRepresentative != value)
            {
                _isClusterRepresentative = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RoleBadgeText));
                OnPropertyChanged(nameof(RoleBadgeBg));
            }
        }
    }

    private string _category = "";
    public string Category
    {
        get => _category;
        set
        {
            if (_category != value)
            {
                _category = value;
                OnPropertyChanged();
            }
        }
    }

    private string _reason = "";
    public string Reason
    {
        get => _reason;
        set
        {
            if (_reason != value)
            {
                _reason = value;
                OnPropertyChanged();
            }
        }
    }

    public List<string> Flags { get; set; } = [];

    // Computed display helpers
    public bool IsImage => Kind == "image";
    public bool IsRaw => Kind == "raw";
    public bool IsImageOrRaw => Kind is "image" or "raw";
    public bool IsVideo => Kind == "video";
    public bool HasCompanions => CompanionPaths.Count > 0;
    public string CompanionBadge => CompanionPaths.Count > 0 ? $"+{CompanionPaths.Count} 쌍" : "";
    public bool HasLocation => !string.IsNullOrWhiteSpace(LocationName);
    public bool HasRating => Rating > 0;
    public string RatingStars => Rating <= 0 ? "" : new string('★', Rating);
    public bool IsPicked => PickStatus == PickStatus.Pick;
    public bool IsRejected => PickStatus == PickStatus.Reject;
    public string PickBadgeText => PickStatus switch
    {
        PickStatus.Pick => "채택",
        PickStatus.Reject => "제외",
        _ => ""
    };
    public string PickBadgeBg => PickStatus switch
    {
        PickStatus.Pick => "#CC16A34A",
        PickStatus.Reject => "#CCDC2626",
        _ => "Transparent"
    };
    public bool HasColorLabel => ColorLabel != ColorLabel.None;
    public string ColorLabelHex => ColorLabel switch
    {
        ColorLabel.Red => "#EF4444",
        ColorLabel.Yellow => "#F59E0B",
        ColorLabel.Green => "#22C55E",
        ColorLabel.Blue => "#3B82F6",
        ColorLabel.Purple => "#A855F7",
        _ => "Transparent"
    };
    public string RoleBadgeText => IsClusterRepresentative ? "★ 대표" : (IsInReferenceFolder ? "🔒 보호" : "후보");
    public string RoleBadgeBg => IsClusterRepresentative ? "#CC16A34A" : (IsInReferenceFolder ? "#CC2563EB" : "#CCDC2626");

    public bool HasScreenshotFlag => Flags.Contains("screenshot");
    public bool HasLargeVideoFlag => Flags.Contains("large_video");
    public bool HasBlurryFlag => Flags.Contains("blurry");
    public bool HasExposureFlag => Flags.Contains("exposure_bad");
    public bool HasNoExifFlag => Flags.Contains("no_exif");
    public bool HasCorruptFlag => IsCorrupt || Flags.Contains("corrupt");
    public bool HasMessengerFlag => Flags.Contains("messenger_lowres");

    public string FormattedSize => Services.ExifService.FormatFileSize(Size);
    public string FormattedDate => TakenAt.ToString("yyyy-MM-dd HH:mm");
    public string FormattedResolution => Width > 0 && Height > 0
        ? $"{Width}×{Height} ({(Width * (double)Height) / 1_000_000.0:F1}MP)"
        : (IsVideo ? "동영상" : "정보 없음");
    public string FormattedFocus => FocusScore > 0 ? $"초점 {FocusScore:F0}" : "";
    public string DisplayCamera => string.IsNullOrWhiteSpace(CameraModel)
        ? (string.IsNullOrWhiteSpace(CameraMake) ? "카메라 정보 없음" : CameraMake)
        : CameraModel;
    public string CardMetaLine => Width > 0 && Height > 0
        ? $"{FormattedDate} · {FormattedSize} · {Width}×{Height}"
        : $"{FormattedDate} · {FormattedSize}";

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

    private bool _isCullSelected;
    public bool IsCullSelected
    {
        get => _isCullSelected;
        set
        {
            if (_isCullSelected != value)
            {
                _isCullSelected = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CullSelectionBorderBrush));
            }
        }
    }

    public string CullSelectionBorderBrush => _isCullSelected ? "#6366F1" : "#262E3D";

    public void NotifyMetadataChanged()
    {
        OnPropertyChanged(nameof(TagsSummary));
        OnPropertyChanged(nameof(FormattedDate));
        OnPropertyChanged(nameof(CardMetaLine));
        OnPropertyChanged(nameof(HasScreenshotFlag));
        OnPropertyChanged(nameof(HasBlurryFlag));
        OnPropertyChanged(nameof(HasExposureFlag));
        OnPropertyChanged(nameof(HasNoExifFlag));
        OnPropertyChanged(nameof(HasCorruptFlag));
        OnPropertyChanged(nameof(HasMessengerFlag));
        OnPropertyChanged(nameof(HasCompanions));
        OnPropertyChanged(nameof(CompanionBadge));
        OnPropertyChanged(nameof(HasFaces));
        OnPropertyChanged(nameof(FaceBadgeText));
        OnPropertyChanged(nameof(HasBlinkSuspect));
        OnPropertyChanged(nameof(AiHudSummary));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DuplicateCluster : INotifyPropertyChanged
{
    public required int ClusterId { get; init; }
    public required ClusterKind Kind { get; init; }
    public required List<OrganizerItem> Items { get; init; }

    private OrganizerItem _representative = null!;
    public required OrganizerItem Representative
    {
        get => _representative;
        set
        {
            if (!ReferenceEquals(_representative, value))
            {
                _representative = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayTitle));
                OnPropertyChanged(nameof(DisplayStats));
                OnPropertyChanged(nameof(ReclaimableBytes));
            }
        }
    }

    public int Count => Items.Count;
    public long ReclaimableBytes => Items.Where(i => !ReferenceEquals(i, Representative)).Sum(i => i.Size);
    public string KindBadge => Kind switch
    {
        ClusterKind.ExactDuplicate => "완전중복",
        ClusterKind.Burst => "연사",
        ClusterKind.Similar => "유사",
        _ => "그룹"
    };
    public string KindColor => Kind switch
    {
        ClusterKind.ExactDuplicate => "#EF4444",
        ClusterKind.Burst => "#F59E0B",
        ClusterKind.Similar => "#3B82F6",
        _ => "#64748B"
    };
    public string DisplayTitle => Representative.Name;
    public string DisplayStats => $"{Count}장 · 절약 가능 {Services.ExifService.FormatFileSize(ReclaimableBytes)}";

    public event PropertyChangedEventHandler? PropertyChanged;
    public void RefreshSummary()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(ReclaimableBytes));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(DisplayStats));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class OrganizerNavNode
{
    public required string Key { get; init; }
    public required string Section { get; init; } // "all" | "timeline" | "smart" | "cull" | "camera" | "location"
    public required string Icon { get; init; }
    public required string Title { get; init; }
    public required int Count { get; init; }
    public required long Bytes { get; init; }
    public bool IsWarning { get; init; }

    public string DisplayTitle => $"{Icon} {Title}";
    public string DisplayStats => $"{Count:N0}개 · {Services.ExifService.FormatFileSize(Bytes)}";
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

public readonly record struct ScanProgress(int Scanned, int Total, int CacheHits = 0, string Stage = "스캔 중");

public sealed class ScanSummary
{
    public int TotalFiles { get; init; }
    public int CacheHits { get; init; }
    public long ElapsedMs { get; init; }
    public int ExactDuplicateClusters { get; init; }
    public int SimilarClusters { get; init; }
    public int BurstClusters { get; init; }
}
