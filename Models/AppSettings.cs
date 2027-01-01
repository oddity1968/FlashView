using Avalonia.Input;

namespace FlashView.Models;

public enum MouseWheelMode
{
    Zoom,
    Navigate
}

public enum AppTheme
{
    Dark,
    Light
}

public enum RenderQualityMode
{
    Auto,
    AlwaysHigh,
    AlwaysFast
}

public static class ShortcutActions
{
    public const string NextImage = "NextImage";
    public const string PrevImage = "PrevImage";
    public const string FirstImage = "FirstImage";
    public const string LastImage = "LastImage";
    public const string ZoomIn = "ZoomIn";
    public const string ZoomOut = "ZoomOut";
    public const string FitToWindow = "FitToWindow";
    public const string ActualSize = "ActualSize";
    public const string RotateRight = "RotateRight";
    public const string RotateLeft = "RotateLeft";
    public const string FlipHorizontal = "FlipHorizontal";
    public const string FlipVertical = "FlipVertical";
    public const string ToggleGrid = "ToggleGrid";
    public const string ToggleFilmstrip = "ToggleFilmstrip";
    public const string ToggleExif = "ToggleExif";
    public const string ToggleFullscreen = "ToggleFullscreen";
    public const string DeleteFile = "DeleteFile";
    public const string MoveFile = "MoveFile";
    public const string QuickMoveFile = "QuickMoveFile";
    public const string CopyFile = "CopyFile";
    public const string RenameFile = "RenameFile";
    public const string CopyImage = "CopyImage";
    public const string CopyPath = "CopyPath";
    public const string RevealExplorer = "RevealExplorer";
    public const string OpenFile = "OpenFile";
    public const string OpenFolder = "OpenFolder";
    public const string ToggleSpread = "ToggleSpread";
    public const string ToggleRtl = "ToggleRtl";
    public const string ToggleCoverOffset = "ToggleCoverOffset";
    public const string FitToWidth = "FitToWidth";
    public const string NextVolume = "NextVolume";
    public const string PrevVolume = "PrevVolume";
    public const string OpenOrganizer = "OpenOrganizer";
    public const string EditImage = "EditImage";
    public const string ResizeImage = "ResizeImage";
    public const string OpenSettings = "OpenSettings";

    // Organizer (Smart Photo Organizer) shortcuts
    public const string OrgNextPhoto = "OrgNextPhoto";
    public const string OrgPrevPhoto = "OrgPrevPhoto";
    public const string OrgPick = "OrgPick";
    public const string OrgReject = "OrgReject";
    public const string OrgUnflag = "OrgUnflag";
    public const string OrgToggleZoom = "OrgToggleZoom";
    public const string OrgRate0 = "OrgRate0";
    public const string OrgRate1 = "OrgRate1";
    public const string OrgRate2 = "OrgRate2";
    public const string OrgRate3 = "OrgRate3";
    public const string OrgRate4 = "OrgRate4";
    public const string OrgRate5 = "OrgRate5";
    public const string OrgColorRed = "OrgColorRed";
    public const string OrgColorYellow = "OrgColorYellow";
    public const string OrgColorGreen = "OrgColorGreen";
    public const string OrgColorBlue = "OrgColorBlue";
    public const string OrgHelp = "OrgHelp";

    public static readonly (string Id, string Label, string DefaultGesture)[] Definitions =
    [
        (NextImage, "다음 사진", "Right"),
        (PrevImage, "이전 사진", "Left"),
        (FirstImage, "첫 번째 사진", "Home"),
        (LastImage, "마지막 사진", "End"),
        (ZoomIn, "확대", "OemPlus"),
        (ZoomOut, "축소", "OemMinus"),
        (FitToWindow, "창에 맞추기", "F"),
        (ActualSize, "원본 크기 (100%)", "D1"),
        (RotateRight, "시계 방향 90° 회전", "R"),
        (RotateLeft, "반시계 방향 90° 회전", "L"),
        (FlipHorizontal, "좌우 반전", "H"),
        (FlipVertical, "상하 반전", "V"),
        (ToggleGrid, "썸네일 그리드 보기", "G"),
        (ToggleFilmstrip, "하단 필름스트립 토글", "T"),
        (ToggleExif, "EXIF 정보 패널 토글", "I"),
        (ToggleFullscreen, "전체화면 토글", "F11"),
        (DeleteFile, "휴지통으로 삭제", "Delete"),
        (MoveFile, "폴더로 이동", "M"),
        (QuickMoveFile, "직전 폴더로 즉시 이동", "Shift+M"),
        (CopyFile, "폴더로 복사", "C"),
        (RenameFile, "파일 이름 변경", "F2"),
        (CopyImage, "이미지 클립보드 복사", "Ctrl+C"),
        (CopyPath, "파일 경로 복사", "Ctrl+Shift+C"),
        (RevealExplorer, "파일 관리자에서 보기", "Ctrl+E"),
        (OpenFile, "사진 열기", "Ctrl+O"),
        (OpenFolder, "폴더 열기 (하위 폴더 포함)", "Ctrl+Shift+O"),
        (ToggleSpread, "두 장 보기 (만화책 스프레드)", "D"),
        (ToggleRtl, "우→좌 읽기 방향 (일본 만화)", "B"),
        (ToggleCoverOffset, "표지 1장 단독 / 페이지 밀기", "Shift+D"),
        (FitToWidth, "가로 폭 맞춤 (웹툰/만화)", "W"),
        (NextVolume, "다음 권 (다음 폴더/ZIP)", "Ctrl+PageDown"),
        (PrevVolume, "이전 권 (이전 폴더/ZIP)", "Ctrl+PageUp"),
        (OpenOrganizer, "사진 정리 (중복·유사·연도별)", "Ctrl+G"),
        (EditImage, "사진 편집 (노출/자르기/리사이즈)", "E"),
        (ResizeImage, "리사이즈 바로 열기", "Ctrl+R"),
        (OpenSettings, "설정 열기", "Ctrl+OemComma"),
    ];

    public static readonly (string Id, string Label, string DefaultGesture)[] OrganizerDefinitions =
    [
        (OrgNextPhoto, "다음 사진 (선별)", "Right"),
        (OrgPrevPhoto, "이전 사진 (선별)", "Left"),
        (OrgPick, "채택 (Pick)", "P"),
        (OrgReject, "제외 (Reject)", "X"),
        (OrgUnflag, "보류 (Unflag)", "U"),
        (OrgToggleZoom, "100% / 맞춤 확대 전환 (선별)", "Space"),
        (OrgRate0, "별점 해제 (0)", "D0"),
        (OrgRate1, "별점 ★1", "D1"),
        (OrgRate2, "별점 ★2", "D2"),
        (OrgRate3, "별점 ★3", "D3"),
        (OrgRate4, "별점 ★4", "D4"),
        (OrgRate5, "별점 ★5", "D5"),
        (OrgColorRed, "컬러 라벨: 빨강", "D6"),
        (OrgColorYellow, "컬러 라벨: 노랑", "D7"),
        (OrgColorGreen, "컬러 라벨: 초록", "D8"),
        (OrgColorBlue, "컬러 라벨: 파랑", "D9"),
        (OrgHelp, "사용 설명서 / 도움말 열기", "F1"),
    ];
}

public sealed class AppSettings
{
    public MouseWheelMode MouseWheelMode { get; set; } = MouseWheelMode.Zoom;
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool UpscaleSmallImagesInFit { get; set; } = false;
    public bool LoopNavigation { get; set; } = true;
    public bool AutoAdvanceVolume { get; set; } = true;
    public bool RememberLastPage { get; set; } = true;
    public bool ComicSpreadMode { get; set; } = false;
    public bool ComicRtlOrder { get; set; } = false;
    public bool ComicCoverSingle { get; set; } = true;
    public bool ShowFilmstripOnStart { get; set; } = true;
    public bool ShowSpeedBadge { get; set; } = true;
    public bool PreferFastRawPreview { get; set; } = true;
    public bool ConfirmBeforeDelete { get; set; } = false;

    public int CacheMemoryLimitMB { get; set; } = 512;
    public int PrefetchCount { get; set; } = 3;
    public RenderQualityMode RenderQuality { get; set; } = RenderQualityMode.Auto;

    public bool AutoCheckUpdatesOnStartup { get; set; } = true;
    public string UpdateGitHubRepo { get; set; } = "oddity1968/FlashView";

    public Dictionary<string, string> Shortcuts { get; set; } = CreateDefaultShortcuts();

    public static Dictionary<string, string> CreateDefaultShortcuts()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, _, gesture) in ShortcutActions.Definitions)
            dict[id] = gesture;
        foreach (var (id, _, gesture) in ShortcutActions.OrganizerDefinitions)
            dict[id] = gesture;
        return dict;
    }

    public void EnsureAllShortcutsExist()
    {
        Shortcuts ??= [];
        foreach (var (id, _, gesture) in ShortcutActions.Definitions)
        {
            if (!Shortcuts.ContainsKey(id))
                Shortcuts[id] = gesture;
        }
        foreach (var (id, _, gesture) in ShortcutActions.OrganizerDefinitions)
        {
            if (!Shortcuts.ContainsKey(id))
                Shortcuts[id] = gesture;
        }
    }

    public AppSettings Clone()
    {
        return new AppSettings
        {
            MouseWheelMode = MouseWheelMode,
            Theme = Theme,
            UpscaleSmallImagesInFit = UpscaleSmallImagesInFit,
            LoopNavigation = LoopNavigation,
            AutoAdvanceVolume = AutoAdvanceVolume,
            RememberLastPage = RememberLastPage,
            ComicSpreadMode = ComicSpreadMode,
            ComicRtlOrder = ComicRtlOrder,
            ComicCoverSingle = ComicCoverSingle,
            ShowFilmstripOnStart = ShowFilmstripOnStart,
            ShowSpeedBadge = ShowSpeedBadge,
            PreferFastRawPreview = PreferFastRawPreview,
            ConfirmBeforeDelete = ConfirmBeforeDelete,
            CacheMemoryLimitMB = CacheMemoryLimitMB,
            PrefetchCount = PrefetchCount,
            RenderQuality = RenderQuality,
            AutoCheckUpdatesOnStartup = AutoCheckUpdatesOnStartup,
            UpdateGitHubRepo = UpdateGitHubRepo,
            Shortcuts = new Dictionary<string, string>(Shortcuts, StringComparer.Ordinal)
        };
    }

    public static string FormatGesture(Key key, KeyModifiers modifiers)
    {
        var parts = new List<string>(4);
        if (modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    public static string FormatGestureForDisplay(string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return "없음";
        string s = gesture
            .Replace("OemPlus", "+")
            .Replace("OemMinus", "-")
            .Replace("OemComma", ",")
            .Replace("OemPeriod", ".")
            .Replace("OemQuestion", "?")
            .Replace("PageDown", "PgDn")
            .Replace("PageUp", "PgUp")
            .Replace("Right", "→")
            .Replace("Left", "←")
            .Replace("Up", "↑")
            .Replace("Down", "↓")
            .Replace("D0", "0")
            .Replace("D1", "1")
            .Replace("D2", "2")
            .Replace("D3", "3")
            .Replace("D4", "4")
            .Replace("D5", "5")
            .Replace("D6", "6")
            .Replace("D7", "7")
            .Replace("D8", "8")
            .Replace("D9", "9");

        if (OperatingSystem.IsMacOS())
            s = s.Replace("Ctrl+", "⌘+");
        return s;
    }

    public bool Matches(string actionId, Key key, KeyModifiers modifiers)
    {
        if (!Shortcuts.TryGetValue(actionId, out string? saved) || string.IsNullOrWhiteSpace(saved))
            return false;

        string current = FormatGesture(key, modifiers);
        if (string.Equals(saved, current, StringComparison.OrdinalIgnoreCase))
            return true;

        if (saved == "OemPlus" && key == Key.Add && modifiers == KeyModifiers.None) return true;
        if (saved == "OemMinus" && key == Key.Subtract && modifiers == KeyModifiers.None) return true;
        if (saved == "D0" && key == Key.NumPad0 && modifiers == KeyModifiers.None) return true;
        if (saved == "D1" && key == Key.NumPad1 && modifiers == KeyModifiers.None) return true;
        if (saved == "D2" && key == Key.NumPad2 && modifiers == KeyModifiers.None) return true;
        if (saved == "D3" && key == Key.NumPad3 && modifiers == KeyModifiers.None) return true;
        if (saved == "D4" && key == Key.NumPad4 && modifiers == KeyModifiers.None) return true;
        if (saved == "D5" && key == Key.NumPad5 && modifiers == KeyModifiers.None) return true;
        if (saved == "D6" && key == Key.NumPad6 && modifiers == KeyModifiers.None) return true;
        if (saved == "D7" && key == Key.NumPad7 && modifiers == KeyModifiers.None) return true;
        if (saved == "D8" && key == Key.NumPad8 && modifiers == KeyModifiers.None) return true;
        if (saved == "D9" && key == Key.NumPad9 && modifiers == KeyModifiers.None) return true;
        return false;
    }
}
