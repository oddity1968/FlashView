using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FlashView.Models;
using FlashView.Services;

namespace FlashView.Organizer;

public enum OrganizerViewMode
{
    Explore = 0,
    Compare = 1,
    Cull = 2,
    Organize = 3
}

public partial class OrganizerWindow : Window
{
    private readonly Func<IReadOnlyList<string>, string, Task>? _openInMainViewer;
    private readonly OrganizerCacheDb _cacheDb = new();
    private AppSettings _settings;

    public event Action<AppSettings>? SettingsUpdated;

    private OrganizerViewMode _activeMode = OrganizerViewMode.Explore;
    private List<OrganizerItem> _allItems = [];
    private List<OrganizerItem> _exploreFiltered = [];
    private ClassificationResult _classification = new();
    private string _activeNavKey = "all";
    private string? _scannedFolder;
    private string? _suggestedViewerFolder;
    private string? _referenceFolder;
    private CancellationTokenSource? _scanCts;

    // Compare mode state (synchronized zoom & pan across Hero and Candidate)
    private List<DuplicateCluster> _visibleClusters = [];
    private DuplicateCluster? _activeCluster;
    private OrganizerItem? _activeCandidate;
    private double _compareZoom = 1.0;
    private double _comparePanX;
    private double _comparePanY;
    private bool _compareDragging;
    private Point _compareDragStart;
    private double _compareDragPanStartX;
    private double _compareDragPanStartY;
    private CancellationTokenSource? _compareLoadCts;

    // Culling mode state
    private int _cullIndex = -1;
    private double _cullZoom = 1.0;
    private double _cullPanX;
    private double _cullPanY;
    private bool _cullDragging;
    private Point _cullDragStart;
    private double _cullDragPanStartX;
    private double _cullDragPanStartY;
    private CancellationTokenSource? _cullLoadCts;
    private CancellationTokenSource? _cullUpgradeCts;
    private readonly ImageCacheService _cullImageCache = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _thumbPending = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _thumbGate = new(3, 3);
    private bool _isCullNavBusy;
    private int _pendingCullDelta;
    private int _cullLastDirection = 1;
    private bool _suppressCullSelectionChanged;
    private DecodedImage? _currentCullDecoded;
    private OrganizerItem? _lastSelectedCullItem;

    // High-speed preview LRU cache (up to 40 decoded 1400-1920px bitmaps) so burst/RAW switching is instantaneous
    private const int PreviewCacheCapacity = 40;
    private readonly object _previewCacheLock = new();
    private readonly Dictionary<string, Bitmap> _previewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _previewLru = new();
    private string? _lastRenderedHeroPath;

    // Organize mode state & custom user presets
    private List<OrganizePlanEntry> _currentDryRun = [];
    private List<PresetEntry> _folderPresetEntries = [];
    private List<PresetEntry> _filenamePresetEntries = [];
    private string _editingPresetKind = "folder";
    private string? _editingPresetId;

    private sealed record PresetEntry(string Label, string Template, CustomOrganizePreset? Custom = null)
    {
        public override string ToString() => Label;
    }

    // Pending trash targets (shared across Explore / Compare / Cull)
    private List<OrganizerItem> _pendingTrashTargets = [];

    public OrganizerWindow() : this(null, null, null) { }

    public OrganizerWindow(Func<IReadOnlyList<string>, string, Task>? openInMainViewer, string? currentViewerFolder = null, AppSettings? settings = null)
    {
        InitializeComponent();
        _openInMainViewer = openInMainViewer;
        _settings = settings?.Clone() ?? SettingsService.Load();
        _settings.EnsureAllShortcutsExist();
        _cullImageCache.Configure(_settings.CacheMemoryLimitMB, _settings.PrefetchCount);

        // Populate Organize presets (built-in + persisted user custom presets)
        ReloadPresetDropdowns();
        UpdateTemplateSamplePreview();
        UpdateShortcutHints();

        TxtHardwareNote.Text = AiModuleManager.DetectHardwareAccelerationSummary();
        SetSuggestedViewerFolder(currentViewerFolder);
        RefreshUndoHistory();

        AddHandler(KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, Window_PreviewKeyUp, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);

        Closing += (_, _) =>
        {
            _scanCts?.Cancel();
            _compareLoadCts?.Cancel();
            _cullLoadCts?.Cancel();
            _cullUpgradeCts?.Cancel();
            _cullImageCache.Dispose();
            _thumbGate.Dispose();
            _cacheDb.Dispose();
        };
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings.Clone();
        _settings.EnsureAllShortcutsExist();
        _cullImageCache.Configure(_settings.CacheMemoryLimitMB, _settings.PrefetchCount);
        UpdateShortcutHints();
    }

    private void UpdateShortcutHints()
    {
        string G(string id) => _settings.Shortcuts.TryGetValue(id, out var g) && !string.IsNullOrWhiteSpace(g)
            ? AppSettings.FormatGestureForDisplay(g)
            : "없음";

        if (BtnCullPick is not null) BtnCullPick.Content = $"{G(ShortcutActions.OrgPick)} 채택";
        if (BtnCullReject is not null) BtnCullReject.Content = $"{G(ShortcutActions.OrgReject)} 제외";
        if (BtnCullUnflag is not null) BtnCullUnflag.Content = $"{G(ShortcutActions.OrgUnflag)} 보류";

        if (BtnCullStar1 is not null) ToolTip.SetTip(BtnCullStar1, $"별점 1 ({G(ShortcutActions.OrgRate1)} · 해제: {G(ShortcutActions.OrgRate0)})");
        if (BtnCullStar2 is not null) ToolTip.SetTip(BtnCullStar2, $"별점 2 ({G(ShortcutActions.OrgRate2)} · 해제: {G(ShortcutActions.OrgRate0)})");
        if (BtnCullStar3 is not null) ToolTip.SetTip(BtnCullStar3, $"별점 3 ({G(ShortcutActions.OrgRate3)} · 해제: {G(ShortcutActions.OrgRate0)})");
        if (BtnCullStar4 is not null) ToolTip.SetTip(BtnCullStar4, $"별점 4 ({G(ShortcutActions.OrgRate4)} · 해제: {G(ShortcutActions.OrgRate0)})");
        if (BtnCullStar5 is not null) ToolTip.SetTip(BtnCullStar5, $"별점 5 ({G(ShortcutActions.OrgRate5)} · 해제: {G(ShortcutActions.OrgRate0)})");

        if (BtnCullColorRed is not null) ToolTip.SetTip(BtnCullColorRed, $"빨강 라벨 ({G(ShortcutActions.OrgColorRed)})");
        if (BtnCullColorYellow is not null) ToolTip.SetTip(BtnCullColorYellow, $"노랑 라벨 ({G(ShortcutActions.OrgColorYellow)})");
        if (BtnCullColorGreen is not null) ToolTip.SetTip(BtnCullColorGreen, $"초록 라벨 ({G(ShortcutActions.OrgColorGreen)})");
        if (BtnCullColorBlue is not null) ToolTip.SetTip(BtnCullColorBlue, $"파랑 라벨 ({G(ShortcutActions.OrgColorBlue)})");

        if (BtnCullZoomToggle is not null)
            ToolTip.SetTip(BtnCullZoomToggle, $"초점 확대 토글 ({G(ShortcutActions.OrgToggleZoom)} / Ctrl·Shift+휠 / 더블클릭)");

        if (TxtCullTechHud is not null)
        {
            TxtCullTechHud.Text =
                $"이동: {G(ShortcutActions.OrgPrevPhoto)}/{G(ShortcutActions.OrgNextPhoto)} · 마우스 휠 · {G(ShortcutActions.OrgPick)} 채택 · {G(ShortcutActions.OrgReject)} 제외 · {G(ShortcutActions.OrgUnflag)} 보류 · {G(ShortcutActions.OrgRate0)}~{G(ShortcutActions.OrgRate5)} 별점 · {G(ShortcutActions.OrgColorRed)}~{G(ShortcutActions.OrgColorBlue)} 라벨 · 확대: {G(ShortcutActions.OrgToggleZoom)} / Ctrl·Shift+휠 / 더블클릭";
        }

        if (TxtManualShortcutFooter is not null)
        {
            TxtManualShortcutFooter.Text =
                $"단축키: {G(ShortcutActions.OrgHelp)} 도움말 · Esc 닫기 · 선별({G(ShortcutActions.OrgPrevPhoto)}/{G(ShortcutActions.OrgNextPhoto)}, {G(ShortcutActions.OrgPick)}/{G(ShortcutActions.OrgReject)}/{G(ShortcutActions.OrgUnflag)}, {G(ShortcutActions.OrgRate1)}~{G(ShortcutActions.OrgRate5)}, {G(ShortcutActions.OrgColorRed)}~{G(ShortcutActions.OrgColorBlue)}, {G(ShortcutActions.OrgToggleZoom)})";
        }
    }

    private async void BtnOpenShortcutsSettings_Click(object? sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_settings, startOnShortcutsTab: true);
        bool? saved = await win.ShowDialog<bool?>(this);
        if (saved == true)
        {
            SettingsService.Save(win.ResultSettings);
            ApplySettings(win.ResultSettings);
            SettingsUpdated?.Invoke(win.ResultSettings);
            SetStatus("단축키 설정이 저장되었습니다.");
        }
    }

    public void SetSuggestedViewerFolder(string? folderPath)
    {
        _suggestedViewerFolder = !string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath)
            ? folderPath
            : null;

        if (BtnScanViewerFolder is not null)
        {
            bool show = _suggestedViewerFolder is not null &&
                        !string.Equals(_suggestedViewerFolder, _scannedFolder, StringComparison.OrdinalIgnoreCase);
            BtnScanViewerFolder.IsVisible = show;
            if (show)
            {
                string leaf = Path.GetFileName(_suggestedViewerFolder!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(leaf)) leaf = _suggestedViewerFolder;
                // Escape '_' -> '__' so Avalonia Button doesn't consume '_' as an Alt+key access mnemonic
                BtnScanViewerFolder.Content = $"📂 뷰어 폴더 ({leaf.Replace("_", "__", StringComparison.Ordinal)})";
                ToolTip.SetTip(BtnScanViewerFolder, $"현재 메인 뷰어에 열려 있는 폴더 바로 스캔:\n{_suggestedViewerFolder}");
            }
        }
    }

    #region Deterministic 4-Tab Mode Switching, Drag & Drop, and Keyboard Shortcuts

    private void TabExplore_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeMode != OrganizerViewMode.Explore) SwitchMode(OrganizerViewMode.Explore);
    }

    private void TabCompare_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeMode != OrganizerViewMode.Compare) SwitchMode(OrganizerViewMode.Compare);
    }

    private void TabCull_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeMode != OrganizerViewMode.Cull) SwitchMode(OrganizerViewMode.Cull);
    }

    private void TabOrganize_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeMode != OrganizerViewMode.Organize) SwitchMode(OrganizerViewMode.Organize);
    }

    public void SwitchMode(OrganizerViewMode mode)
    {
        _activeMode = mode;

        if (TabExplore is not null) TabExplore.IsChecked = mode == OrganizerViewMode.Explore;
        if (TabCompare is not null) TabCompare.IsChecked = mode == OrganizerViewMode.Compare;
        if (TabCull is not null) TabCull.IsChecked = mode == OrganizerViewMode.Cull;
        if (TabOrganize is not null) TabOrganize.IsChecked = mode == OrganizerViewMode.Organize;

        PanelExplore.IsVisible = mode == OrganizerViewMode.Explore;
        PanelCompare.IsVisible = mode == OrganizerViewMode.Compare;
        PanelCull.IsVisible = mode == OrganizerViewMode.Cull;
        PanelOrganize.IsVisible = mode == OrganizerViewMode.Organize;

        switch (mode)
        {
            case OrganizerViewMode.Explore:
                Dispatcher.UIThread.Post(RebuildExploreGridRows, DispatcherPriority.Loaded);
                break;
            case OrganizerViewMode.Compare:
                RefreshCompareClusterList(preserveSelection: true);
                break;
            case OrganizerViewMode.Cull:
                SyncCullView();
                break;
            case OrganizerViewMode.Organize:
                UpdateTemplateSamplePreview();
                RefreshUndoHistory();
                break;
        }
    }

    private void Window_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object? sender, DragEventArgs e)
    {
        if (!e.Data.Contains(DataFormats.Files)) return;
        var files = e.Data.GetFiles();
        if (files is null) return;

        var folders = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in files)
        {
            string? local = item.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(local)) continue;
            string? target = Directory.Exists(local)
                ? local
                : File.Exists(local) ? Path.GetDirectoryName(local) : null;
            if (!string.IsNullOrWhiteSpace(target) && seen.Add(target))
                folders.Add(target);
        }

        if (folders.Count > 0)
            await RunScanAsync(folders);
    }

    private void Window_PreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is TextBox)
            return;

        if (_activeMode == OrganizerViewMode.Cull &&
            (e.Key == Key.Space || _settings.Matches(ShortcutActions.OrgToggleZoom, e.Key, e.KeyModifiers)))
        {
            e.Handled = true;
        }
    }

    private void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is TextBox)
            return;

        var key = e.Key;
        var mods = e.KeyModifiers;

        if (_settings.Matches(ShortcutActions.OrgHelp, key, mods))
        {
            ManualOverlay.IsVisible = !ManualOverlay.IsVisible;
            e.Handled = true;
            return;
        }

        if (key == Key.Escape)
        {
            if (ManualOverlay.IsVisible) { ManualOverlay.IsVisible = false; e.Handled = true; return; }
            if (PresetEditorOverlay.IsVisible) { PresetEditorOverlay.IsVisible = false; e.Handled = true; return; }
            if (ConfirmTrashOverlay.IsVisible) { ConfirmTrashOverlay.IsVisible = false; e.Handled = true; return; }
            if (ConfirmOrganizeOverlay.IsVisible) { ConfirmOrganizeOverlay.IsVisible = false; e.Handled = true; return; }
            if (ModulesOverlay.IsVisible) { ModulesOverlay.IsVisible = false; e.Handled = true; return; }
        }

        if (_activeMode == OrganizerViewMode.Cull && _exploreFiltered.Count > 0)
        {
            if (_settings.Matches(ShortcutActions.OrgNextPhoto, key, mods)) { _ = NavigateCullAsync(+1); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgPrevPhoto, key, mods)) { _ = NavigateCullAsync(-1); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgPick, key, mods)) { ApplyCullPick(PickStatus.Pick, advance: true); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgReject, key, mods)) { ApplyCullPick(PickStatus.Reject, advance: true); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgUnflag, key, mods)) { ApplyCullPick(PickStatus.Unflagged, advance: false); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgRate0, key, mods)) { ApplyCullRating(0); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgRate1, key, mods)) { ApplyCullRating(1); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgRate2, key, mods)) { ApplyCullRating(2); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgRate3, key, mods)) { ApplyCullRating(3); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgRate4, key, mods)) { ApplyCullRating(4); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgRate5, key, mods)) { ApplyCullRating(5); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgColorRed, key, mods)) { ApplyCullColor(ColorLabel.Red); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgColorYellow, key, mods)) { ApplyCullColor(ColorLabel.Yellow); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgColorGreen, key, mods)) { ApplyCullColor(ColorLabel.Green); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgColorBlue, key, mods)) { ApplyCullColor(ColorLabel.Blue); e.Handled = true; return; }
            if (_settings.Matches(ShortcutActions.OrgToggleZoom, key, mods)) { ToggleCullZoom(); e.Handled = true; return; }
        }
    }

    #endregion

    #region Folder Scanning & Reference Folder

    private async void BtnScanFolder_Click(object? sender, RoutedEventArgs e)
    {
        await PickAndScanFoldersAsync();
    }

    private async void BtnFullScanStart_Click(object? sender, RoutedEventArgs e)
    {
        if (BtnFastScan is not null)
            BtnFastScan.IsChecked = false;
        await PickAndScanFoldersAsync();
    }

    private async void BtnQuickOrganizeStart_Click(object? sender, RoutedEventArgs e)
    {
        if (BtnFastScan is not null)
            BtnFastScan.IsChecked = true;
        await PickAndScanFoldersAsync();
        if (_allItems.Count > 0)
            SwitchMode(OrganizerViewMode.Organize);
    }

    private async Task PickAndScanFoldersAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "정리할 원본 사진 폴더 선택 (복수 선택 · 하위 폴더 포함)",
            AllowMultiple = true
        });
        if (folders.Count == 0) return;

        var picked = folders
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (picked.Count == 0) return;

        await RunScanAsync(picked);
    }

    private async void BtnScanViewerFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_suggestedViewerFolder) && Directory.Exists(_suggestedViewerFolder))
            await RunScanAsync(_suggestedViewerFolder);
    }

    private async void BtnRefFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "보호할 기준(마스터) 폴더 선택",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;

        string? picked = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(picked)) return;

        _referenceFolder = picked;
        BtnClearRefFolder.IsVisible = true;
        TxtRefFolderBanner.Text = $"🔒 기준 폴더 보호: {picked}";
        TxtRefFolderBanner.IsVisible = true;

        if (_allItems.Count > 0)
        {
            string normRef = Path.GetFullPath(picked).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var it in _allItems)
                it.IsInReferenceFolder = it.Path.StartsWith(normRef, StringComparison.OrdinalIgnoreCase);
            ReclassifyAll(preserveSelection: true);
            SetStatus($"기준 폴더 설정됨: {picked} (이 폴더 파일은 삭제 후보에서 자동 보호됩니다)");
        }
    }

    private void BtnClearRefFolder_Click(object? sender, RoutedEventArgs e)
    {
        _referenceFolder = null;
        BtnClearRefFolder.IsVisible = false;
        TxtRefFolderBanner.IsVisible = false;
        foreach (var it in _allItems) it.IsInReferenceFolder = false;
        if (_allItems.Count > 0) ReclassifyAll(preserveSelection: true);
        SetStatus("기준 폴더 보호가 해제되었습니다.");
    }

    public Task RunScanAsync(string folderPath) => RunScanAsync([folderPath]);

    public async Task RunScanAsync(IReadOnlyList<string> folderPaths)
    {
        var validFolders = folderPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (validFolders.Count == 0) return;

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _cullImageCache.Clear();
        _thumbPending.Clear();
        _lastSelectedCullItem = null;
        _currentCullDecoded = null;
        _pendingCullDelta = 0;
        _scannedFolder = validFolders[0];
        SetSuggestedViewerFolder(_suggestedViewerFolder);

        BtnScanFolder.IsEnabled = false;
        BtnCancelScan.IsVisible = true;
        PnlProgress.IsVisible = true;
        PrgScan.Value = 0;
        TxtScannedFolder.Text = FormatFolderSelectionSummary(validFolders);
        TxtProgress.Text = "파일 목록 수집 중...";

        if (string.IsNullOrWhiteSpace(TxtOrgDest.Text))
            TxtOrgDest.Text = validFolders[0];

        var progress = new Progress<ScanProgress>(p =>
        {
            PrgScan.Value = p.Total > 0 ? (double)p.Scanned / p.Total * 100.0 : 0;
            string hitNote = p.CacheHits > 0 ? $" (캐시 적중 {p.CacheHits:N0})" : "";
            TxtProgress.Text = $"{p.Stage}  {p.Scanned:N0} / {p.Total:N0}{hitNote}";
        });

        bool fastOnly = BtnFastScan?.IsChecked == true;
        try
        {
            var (items, summary) = await PhotoScanner.ScanAsync(
                validFolders, _cacheDb, _referenceFolder, progress, cts.Token, fastMetadataOnly: fastOnly);

            _allItems = items;
            bool hasItems = _allItems.Count > 0;
            if (NavSidebar is not null) NavSidebar.IsVisible = hasItems;
            if (ExploreFilterBar is not null) ExploreFilterBar.IsVisible = hasItems;
            if (NavEmptyHint is not null) NavEmptyHint.IsVisible = !hasItems;
            ReclassifyAll(preserveSelection: false);

            double secs = summary.ElapsedMs / 1000.0;
            int cachePct = summary.TotalFiles > 0 ? (int)Math.Round(summary.CacheHits * 100.0 / summary.TotalFiles) : 0;
            TxtScanStats.Text = fastOnly
                ? $"{summary.TotalFiles:N0}개 · 빠른 정리 · {secs:F1}초"
                : $"{summary.TotalFiles:N0}개 · 캐시 {cachePct}% · {secs:F1}초";
            SetStatus(fastOnly
                ? $"빠른 정리 스캔 완료: 총 {summary.TotalFiles:N0}개 ({secs:F1}초 · 날짜/장소/형식 즉시 정리 가능)"
                : $"스캔 완료: 총 {summary.TotalFiles:N0}개 (중복/유사/연사 {_classification.AllClusters.Count:N0}그룹 감지)");
        }
        catch (OperationCanceledException)
        {
            SetStatus("스캔이 중지되었습니다.");
        }
        catch (Exception ex)
        {
            SetStatus($"스캔 오류: {ex.Message}");
        }
        finally
        {
            BtnScanFolder.IsEnabled = true;
            BtnCancelScan.IsVisible = false;
            PnlProgress.IsVisible = false;
        }
    }

    private static string FormatFolderSelectionSummary(IReadOnlyList<string> folders)
    {
        if (folders.Count == 1)
            return folders[0];

        var names = folders
            .Take(3)
            .Select(f =>
            {
                string trimmed = f.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string name = Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? trimmed : name;
            });
        string suffix = folders.Count > 3 ? " …" : "";
        return $"폴더 {folders.Count}개 ({string.Join(", ", names)}{suffix})";
    }

    private void BtnCancelScan_Click(object? sender, RoutedEventArgs e) => _scanCts?.Cancel();

    private ClassificationOptions BuildClassificationOptions() => new()
    {
        SimilarityThreshold = (int)Math.Round(SldThreshold?.Value ?? 6),
        CrossDateSimilarity = ChkCrossDate?.IsChecked ?? true
    };

    private void ReclassifyAll(bool preserveSelection)
    {
        string prevNav = _activeNavKey;
        _classification = PhotoClassifier.Classify(_allItems, BuildClassificationOptions());

        int cc = _classification.AllClusters.Count;
        TabCompare.Content = cc > 0 ? $"👯 중복 · 유사 비교 ({cc})" : "👯 중복 · 유사 비교";

        NavList.ItemsSource = _classification.NavNodes;
        var targetNav = preserveSelection
            ? _classification.NavNodes.FirstOrDefault(n => n.Key == prevNav) ?? _classification.NavNodes.FirstOrDefault()
            : _classification.NavNodes.FirstOrDefault();

        if (targetNav is not null)
        {
            _activeNavKey = targetNav.Key;
            NavList.SelectedItem = targetNav;
        }
        else
        {
            _activeNavKey = "all";
        }

        RefreshExploreView();
        RefreshCompareClusterList(preserveSelection);
        if (_activeMode == OrganizerViewMode.Cull) SyncCullView();
        UpdateTemplateSamplePreview();
    }

    #endregion

    #region Mode 1: Explore & Smart Filtering (+ Context Menu)

    private void NavList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is OrganizerNavNode node && node.Key != _activeNavKey)
        {
            _activeNavKey = node.Key;
            RefreshExploreView();
        }
    }

    private void TxtSearch_TextChanged(object? sender, TextChangedEventArgs e) => RefreshExploreView();

    private void CmbSort_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_allItems.Count > 0)
            RefreshExploreView();
    }

    private void RefreshExploreView()
    {
        IEnumerable<OrganizerItem> seq = PhotoClassifier.FilterByNavNode(_allItems, _activeNavKey);

        string q = TxtSearch?.Text ?? "";
        if (!string.IsNullOrWhiteSpace(q))
            seq = seq.Where(i => AiModuleManager.MatchesSmartQuery(i, q));

        int sortIdx = CmbSort?.SelectedIndex ?? 0;
        seq = sortIdx switch
        {
            0 => seq.OrderByDescending(i => i.TakenAt),
            1 => seq.OrderBy(i => i.TakenAt),
            2 => seq.OrderByDescending(i => i.Size),
            3 => seq.OrderByDescending(i => i.FocusScore),
            4 => seq.OrderByDescending(i => i.Rating).ThenByDescending(i => i.TakenAt),
            _ => seq.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        };

        _exploreFiltered = seq.ToList();
        ExploreEmptyPanel.IsVisible = _exploreFiltered.Count == 0;

        long totalBytes = _exploreFiltered.Sum(i => i.Size);
        TxtExploreSummary.Text = $"{_exploreFiltered.Count:N0}개 · {ExifService.FormatFileSize(totalBytes)}";

        RebuildExploreGridRows();
        UpdateExploreTrashButton();
    }

    private void ExploreGridList_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_exploreFiltered.Count > 0)
            RebuildExploreGridRows();
    }

    private void RebuildExploreGridRows()
    {
        if (_exploreFiltered.Count == 0)
        {
            ExploreGridList.ItemsSource = null;
            return;
        }

        double listW = ExploreGridList.Bounds.Width;
        if (listW <= 20)
            listW = Math.Max(440, Bounds.Width - 290);

        double availW = Math.Max(222, listW - 36);
        int cols = Math.Max(1, (int)(availW / 222));
        var rows = new List<OrganizerItem[]>(_exploreFiltered.Count / cols + 1);

        for (int i = 0; i < _exploreFiltered.Count; i += cols)
        {
            int count = Math.Min(cols, _exploreFiltered.Count - i);
            var row = new OrganizerItem[count];
            for (int j = 0; j < count; j++)
                row[j] = _exploreFiltered[i + j];
            rows.Add(row);
        }

        ExploreGridList.ItemsSource = rows;
    }

    private void ItemCard_Attached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control ctrl && ctrl.DataContext is OrganizerItem item)
            RequestCardThumbnail(item);
    }

    private void ItemCard_DataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control ctrl && ctrl.DataContext is OrganizerItem item)
            RequestCardThumbnail(item);
    }

    private void RequestCardThumbnail(OrganizerItem item)
    {
        if (item.Thumbnail is not null || item.IsCorrupt) return;
        if (!_thumbPending.TryAdd(item.Path, 0)) return;

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _thumbGate.WaitAsync().ConfigureAwait(false);
                acquired = true;
                if (item.Thumbnail is not null || item.IsCorrupt) return;

                Bitmap? bmp = item.IsImageOrRaw
                    ? ImageDecoderService.DecodeThumbnail(item.Path, 180)
                    : AiModuleManager.TryExtractVideoThumbnail(item.Path, 180);

                if (bmp is not null)
                    Dispatcher.UIThread.Post(() => item.Thumbnail = bmp, DispatcherPriority.Background);
            }
            catch
            {
                // Ignore disposed gate or decode failure
            }
            finally
            {
                if (acquired)
                {
                    try { _thumbGate.Release(); } catch { }
                }
                _thumbPending.TryRemove(item.Path, out _);
            }
        });
    }

    private async void ExploreCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control src && (src is CheckBox || src.Parent is CheckBox))
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (sender is Control ctrl && ctrl.DataContext is OrganizerItem item)
            await OpenItemExternallyOrViewerAsync(item);
    }

    private async Task OpenItemExternallyOrViewerAsync(OrganizerItem item)
    {
        if (item.IsImageOrRaw && _openInMainViewer is not null)
        {
            var imagePaths = _exploreFiltered
                .Where(x => x.IsImageOrRaw && !x.IsCorrupt)
                .Select(x => x.Path)
                .ToList();
            if (imagePaths.Count > 0)
                await _openInMainViewer(imagePaths, item.Path);
        }
        else if (item.IsVideo && File.Exists(item.Path))
        {
            try { Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true }); }
            catch { }
        }
    }

    private async void CtxOpenInViewer_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item })
            await OpenItemExternallyOrViewerAsync(item);
    }

    private void CtxJumpToCull_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item })
        {
            int idx = _exploreFiltered.IndexOf(item);
            if (idx >= 0) _cullIndex = idx;
            SwitchMode(OrganizerViewMode.Cull);
        }
    }

    private void CtxMarkPick_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item })
        {
            item.PickStatus = PickStatus.Pick;
            _cacheDb.SaveCullMetadata(item);
        }
    }

    private void CtxMarkReject_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item })
        {
            item.PickStatus = PickStatus.Reject;
            _cacheDb.SaveCullMetadata(item);
        }
    }

    private void CtxMarkUnflag_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item })
        {
            item.PickStatus = PickStatus.Unflagged;
            _cacheDb.SaveCullMetadata(item);
        }
    }

    private void CtxRevealExplorer_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item } && File.Exists(item.Path))
        {
            try { FileOperationService.RevealInFileManager(item.Path); } catch { }
        }
    }

    private void CtxTrashSingle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: OrganizerItem item })
            PromptSafeTrash([item]);
    }

    private void ExploreCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateExploreTrashButton();
    }

    private void BtnExploreSelectAll_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var it in _exploreFiltered)
            if (!it.IsInReferenceFolder) it.IsChecked = true;
        UpdateExploreTrashButton();
    }

    private void BtnExploreUnselectAll_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var it in _exploreFiltered) it.IsChecked = false;
        UpdateExploreTrashButton();
    }

    private void UpdateExploreTrashButton()
    {
        int cnt = _exploreFiltered.Count(i => i.IsChecked);
        BtnExploreTrash.IsEnabled = cnt > 0;
        BtnExploreTrash.Content = cnt > 0 ? $"🗑 선택 휴지통 ({cnt})" : "🗑 선택 휴지통";
    }

    private void BtnExploreTrash_Click(object? sender, RoutedEventArgs e)
    {
        var targets = _exploreFiltered.Where(i => i.IsChecked).ToList();
        PromptSafeTrash(targets);
    }

    #endregion

    #region Mode 2: Side-by-Side Duplicate / Similar / Burst Comparison

    private void SldThreshold_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (TxtThresholdVal is not null)
            TxtThresholdVal.Text = $"{(int)Math.Round(e.NewValue)}";
        if (_allItems.Count > 0)
            ReclassifyAll(preserveSelection: true);
    }

    private void ChkCrossDate_Changed(object? sender, RoutedEventArgs e)
    {
        if (_allItems.Count > 0)
            ReclassifyAll(preserveSelection: true);
    }

    private void ClusterFilter_Click(object? sender, RoutedEventArgs e)
    {
        if (ClusterList is not null)
            RefreshCompareClusterList(preserveSelection: false);
    }

    private void RefreshCompareClusterList(bool preserveSelection)
    {
        int prevId = _activeCluster?.ClusterId ?? -1;

        IEnumerable<DuplicateCluster> src = _classification.AllClusters;
        if (FltrClusterExact.IsChecked == true) src = _classification.ExactClusters;
        else if (FltrClusterBurst.IsChecked == true) src = _classification.BurstClusters;
        else if (FltrClusterSimilar.IsChecked == true) src = _classification.SimilarClusters;

        _visibleClusters = src.ToList();
        ClusterList.ItemsSource = _visibleClusters;

        if (_visibleClusters.Count == 0)
        {
            _activeCluster = null;
            _activeCandidate = null;
            ClusterMembersList.ItemsSource = null;
            ImgHero.Source = null;
            ImgCand.Source = null;
            TxtCompareHeader.Text = "감지된 중복·유사·연사 그룹이 없습니다.";
            TxtHeroTitle.Text = "★ 대표 컷";
            TxtHeroScore.Text = "";
            TxtHeroSpecs.Text = "—";
            TxtCandTitle.Text = "비교 대상";
            TxtCandDelta.Text = "";
            TxtCandSpecs.Text = "—";
            BtnSwapHero.IsEnabled = false;
            BtnTrashCandidate.IsEnabled = false;
        }
        else
        {
            var sel = preserveSelection
                ? _visibleClusters.FirstOrDefault(c => c.ClusterId == prevId) ?? _visibleClusters[0]
                : _visibleClusters[0];
            ClusterList.SelectedItem = sel;
            LoadClusterForCompare(sel);
        }

        UpdateCompareBatchSummary();
    }

    private void ClusterList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ClusterList.SelectedItem is DuplicateCluster cluster)
            LoadClusterForCompare(cluster);
    }

    private void LoadClusterForCompare(DuplicateCluster cluster)
    {
        _activeCluster = cluster;
        ClusterMembersList.ItemsSource = null;
        ClusterMembersList.ItemsSource = cluster.Items;

        var firstCandidate = cluster.Items.FirstOrDefault(i => !ReferenceEquals(i, cluster.Representative))
                             ?? cluster.Representative;
        _activeCandidate = firstCandidate;
        ClusterMembersList.SelectedItem = firstCandidate;

        ResetCompareZoom();
        RenderComparePairAsync(cluster.Representative, firstCandidate);
    }

    private void ClusterMembersList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_activeCluster is null) return;
        if (ClusterMembersList.SelectedItem is OrganizerItem picked)
        {
            _activeCandidate = picked;
            RenderComparePairAsync(_activeCluster.Representative, picked);
        }
    }

    private void RenderComparePairAsync(OrganizerItem hero, OrganizerItem candidate)
    {
        _compareLoadCts?.Cancel();
        _compareLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _compareLoadCts = cts;

        bool isSame = ReferenceEquals(hero, candidate);
        TxtCompareHeader.Text = _activeCluster is null
            ? ""
            : $"[{_activeCluster.KindBadge}] {_activeCluster.Count}장 그룹 · 절약 가능 {ExifService.FormatFileSize(_activeCluster.ReclaimableBytes)}";

        TxtHeroTitle.Text = $"★ 대표: {hero.Name}" + (hero.IsInReferenceFolder ? " 🔒" : "");
        string heroAi = string.IsNullOrEmpty(hero.AiHudSummary) ? "" : $" · {hero.AiHudSummary}";
        TxtHeroScore.Text = $"초점 {hero.FocusScore:F0}{heroAi} · {hero.FormattedResolution}";
        TxtHeroSpecs.Text = $"{hero.FormattedDate} · {hero.FormattedSize} · {hero.DisplayCamera} · {hero.DirectoryPath}";

        TxtCandTitle.Text = isSame ? "대표 컷과 동일 (하단 목록에서 다른 후보를 선택)" : $"후보: {candidate.Name}";
        double focusDiff = candidate.FocusScore - hero.FocusScore;
        long sizeDiff = candidate.Size - hero.Size;
        string candAi = string.IsNullOrEmpty(candidate.AiHudSummary) ? "" : $" · {candidate.AiHudSummary}";
        TxtCandDelta.Text = isSame
            ? ""
            : $"초점 {(focusDiff >= 0 ? "+" : "")}{focusDiff:F0}{candAi} · 용량 {(sizeDiff >= 0 ? "+" : "-")}{ExifService.FormatFileSize(Math.Abs(sizeDiff))} · 거리 {candidate.ClusterDistance}";
        TxtCandSpecs.Text = $"{candidate.FormattedDate} · {candidate.FormattedSize} · {candidate.DisplayCamera} · {candidate.DirectoryPath}";

        BtnSwapHero.IsEnabled = !isSame && _activeCluster is not null;
        BtnTrashCandidate.IsEnabled = !isSame && !candidate.IsInReferenceFolder && _activeCluster is not null;

        bool heroUnchanged = string.Equals(_lastRenderedHeroPath, hero.Path, StringComparison.OrdinalIgnoreCase) &&
                             ImgHero.Source is not null;

        // Show cached high-res or instant low-res thumbnail immediately so UI never stalls
        var cachedHero = heroUnchanged ? null : TryGetCachedPreview(hero.Path);
        if (!heroUnchanged)
            ImgHero.Source = cachedHero ?? hero.Thumbnail;

        var cachedCand = isSame ? (cachedHero ?? ImgHero.Source as Bitmap) : TryGetCachedPreview(candidate.Path);
        if (cachedCand is not null)
            ImgCand.Source = cachedCand;
        else if (candidate.Thumbnail is not null)
            ImgCand.Source = candidate.Thumbnail;

        // Prefetch next/previous 2 burst/similar candidates in background
        if (_activeCluster is not null)
        {
            int candIdx = _activeCluster.Items.IndexOf(candidate);
            var neighbors = new List<string>(4);
            for (int offset = 1; offset <= 2; offset++)
            {
                if (candIdx + offset < _activeCluster.Items.Count)
                    neighbors.Add(_activeCluster.Items[candIdx + offset].Path);
                if (candIdx - offset >= 0)
                    neighbors.Add(_activeCluster.Items[candIdx - offset].Path);
            }
            PrefetchPreviewsInBackground(neighbors, 1400);
        }

        if (heroUnchanged && cachedCand is not null)
        {
            _lastRenderedHeroPath = hero.Path;
            return;
        }

        _ = Task.Run(() =>
        {
            Bitmap? heroBmp = heroUnchanged ? null : (cachedHero ?? GetOrDecodePreview(hero.Path, 1400, cts.Token));
            Bitmap? candBmp = isSame ? (heroBmp ?? cachedHero) : (cachedCand ?? GetOrDecodePreview(candidate.Path, 1400, cts.Token));
            if (cts.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                if (!heroUnchanged && heroBmp is not null)
                {
                    ImgHero.Source = heroBmp;
                    _lastRenderedHeroPath = hero.Path;
                }
                if (candBmp is not null)
                    ImgCand.Source = candBmp;
            });
        }, cts.Token);
    }

    private void BtnSwapHero_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeCluster is null || _activeCandidate is null || ReferenceEquals(_activeCandidate, _activeCluster.Representative))
            return;

        var oldHero = _activeCluster.Representative;
        PhotoClassifier.SwapRepresentative(_activeCluster, _activeCandidate);
        ClusterMembersList.ItemsSource = null;
        ClusterMembersList.ItemsSource = _activeCluster.Items;
        _activeCandidate = oldHero;
        ClusterMembersList.SelectedItem = oldHero;

        RenderComparePairAsync(_activeCluster.Representative, oldHero);
        UpdateCompareBatchSummary();
        SetStatus($"대표 컷이 '{_activeCluster.Representative.Name}'(으)로 교체되었습니다.");
    }

    private void BtnTrashCandidate_Click(object? sender, RoutedEventArgs e)
    {
        if (_activeCluster is null || _activeCandidate is null || ReferenceEquals(_activeCandidate, _activeCluster.Representative))
            return;
        PromptSafeTrash([_activeCandidate]);
    }

    private void BtnPrevCluster_Click(object? sender, RoutedEventArgs e)
    {
        if (_visibleClusters.Count == 0) return;
        ClusterList.SelectedIndex = Math.Max(0, ClusterList.SelectedIndex - 1);
    }

    private void BtnNextCluster_Click(object? sender, RoutedEventArgs e)
    {
        if (_visibleClusters.Count == 0) return;
        ClusterList.SelectedIndex = Math.Min(_visibleClusters.Count - 1, ClusterList.SelectedIndex + 1);
    }

    private void CompareMemberCheck_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateCompareBatchSummary();
    }

    private void UpdateCompareBatchSummary()
    {
        var checkedItems = _classification.AllClusters
            .SelectMany(c => c.Items)
            .Where(i => i.IsChecked && !i.IsClusterRepresentative)
            .Distinct()
            .ToList();

        long bytes = checkedItems.Sum(i => i.Size);
        TxtCompareBatchSummary.Text = $"체크된 삭제 후보: {checkedItems.Count:N0}개 · {ExifService.FormatFileSize(bytes)}";
        BtnCompareBatchTrash.IsEnabled = checkedItems.Count > 0;
    }

    private void BtnCompareBatchTrash_Click(object? sender, RoutedEventArgs e)
    {
        var targets = _classification.AllClusters
            .SelectMany(c => c.Items)
            .Where(i => i.IsChecked && !i.IsClusterRepresentative)
            .Distinct()
            .ToList();
        PromptSafeTrash(targets);
    }

    private void BtnCompareZoomFit_Click(object? sender, RoutedEventArgs e) => ResetCompareZoom();
    private void BtnCompareZoom100_Click(object? sender, RoutedEventArgs e) { _compareZoom = 2.0; _comparePanX = 0; _comparePanY = 0; ApplyCompareTransform(); }
    private void BtnCompareZoom200_Click(object? sender, RoutedEventArgs e) { _compareZoom = 3.5; _comparePanX = 0; _comparePanY = 0; ApplyCompareTransform(); }

    private void ResetCompareZoom()
    {
        _compareZoom = 1.0;
        _comparePanX = 0;
        _comparePanY = 0;
        ApplyCompareTransform();
    }

    private void ApplyCompareTransform()
    {
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(_compareZoom, _compareZoom));
        tg.Children.Add(new TranslateTransform(_comparePanX, _comparePanY));
        ImgHero.RenderTransform = tg;
        ImgCand.RenderTransform = tg;
    }

    private void CompareViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        double factor = e.Delta.Y > 0 ? 1.25 : 0.8;
        _compareZoom = Math.Clamp(_compareZoom * factor, 1.0, 6.0);
        if (_compareZoom <= 1.01) { _comparePanX = 0; _comparePanY = 0; }
        ApplyCompareTransform();
        e.Handled = true;
    }

    private void CompareViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            if (_compareZoom > 1.05) ResetCompareZoom();
            else { _compareZoom = 2.2; _comparePanX = 0; _comparePanY = 0; ApplyCompareTransform(); }
            return;
        }
        if (_compareZoom <= 1.01) return;
        _compareDragging = true;
        _compareDragStart = e.GetPosition(this);
        _compareDragPanStartX = _comparePanX;
        _compareDragPanStartY = _comparePanY;
    }

    private void CompareViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_compareDragging) return;
        var pos = e.GetPosition(this);
        _comparePanX = _compareDragPanStartX + (pos.X - _compareDragStart.X);
        _comparePanY = _compareDragPanStartY + (pos.Y - _compareDragStart.Y);
        ApplyCompareTransform();
    }

    private void CompareViewport_PointerReleased(object? sender, PointerReleasedEventArgs e) => _compareDragging = false;

    #endregion

    #region Mode 3: High-Speed Keyboard & Mouse Culling

    private void SyncCullView()
    {
        if (_lastSelectedCullItem is not null)
        {
            _lastSelectedCullItem.IsCullSelected = false;
            _lastSelectedCullItem = null;
        }

        _pendingCullDelta = 0;
        _suppressCullSelectionChanged = true;
        CullFilmstripList.ItemsSource = _exploreFiltered;
        _suppressCullSelectionChanged = false;

        if (_exploreFiltered.Count == 0)
        {
            _cullIndex = -1;
            _currentCullDecoded = null;
            ImgCullPreview.Source = null;
            TxtCullIndex.Text = "0 / 0";
            TxtCullFileInfo.Text = "선별할 사진이 없습니다.";
            TxtCullStatusBadge.Text = "대기";
            TxtCullTagsLine.IsVisible = false;
            return;
        }

        if (_cullIndex < 0 || _cullIndex >= _exploreFiltered.Count)
        {
            int firstValid = _exploreFiltered.FindIndex(i => !i.IsCorrupt);
            _cullIndex = firstValid >= 0 ? firstValid : 0;
        }

        _ = ShowCullAtAsync(_cullIndex);
    }

    private void CullFilmstripList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressCullSelectionChanged) return;
        _pendingCullDelta = 0;
        if (CullFilmstripList.SelectedIndex >= 0 && CullFilmstripList.SelectedIndex != _cullIndex)
            _ = ShowCullAtAsync(CullFilmstripList.SelectedIndex);
    }

    private async Task NavigateCullAsync(int delta)
    {
        if (_exploreFiltered.Count == 0) return;

        // BandiView-style render-gated navigation: wait until the current photo is actually painted
        // before advancing on held-down keys or rapid wheel ticks.
        if (_isCullNavBusy)
        {
            _pendingCullDelta = Math.Sign(delta);
            return;
        }

        _isCullNavBusy = true;
        try
        {
            int currentDelta = delta;
            while (true)
            {
                _pendingCullDelta = 0;
                int next = Math.Clamp(_cullIndex + currentDelta, 0, _exploreFiltered.Count - 1);
                if (next != _cullIndex)
                    await ShowCullAtAsync(next);

                var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => rendered.TrySetResult(), DispatcherPriority.Render);
                await rendered.Task;

                if (_pendingCullDelta == 0) break;
                currentDelta = _pendingCullDelta;
            }
        }
        finally
        {
            _isCullNavBusy = false;
        }
    }

    private async Task ShowCullAtAsync(int index)
    {
        if (index < 0 || index >= _exploreFiltered.Count) return;

        _cullLastDirection = index >= _cullIndex ? 1 : -1;
        if (_lastSelectedCullItem is not null)
            _lastSelectedCullItem.IsCullSelected = false;

        var item = _exploreFiltered[index];
        item.IsCullSelected = true;
        _lastSelectedCullItem = item;
        _cullIndex = index;

        _suppressCullSelectionChanged = true;
        CullFilmstripList.SelectedIndex = index;
        _suppressCullSelectionChanged = false;

        Dispatcher.UIThread.Post(() =>
        {
            if (_cullIndex == index && _activeMode == OrganizerViewMode.Cull)
                CullFilmstripList.ScrollIntoView(item);
        }, DispatcherPriority.Background);

        _cullZoom = 1.0;
        _cullPanX = 0;
        _cullPanY = 0;
        ApplyCullTransform();

        TxtCullIndex.Text = $"{_cullIndex + 1:N0} / {_exploreFiltered.Count:N0}";
        string focusPart = item.FocusScore > 0 ? $" · 초점 {item.FocusScore:F0}" : "";
        string locationPart = item.HasLocation ? $" · 📍 {item.LocationName}" : "";
        string infoText = $"{item.Name} · {item.FormattedResolution}{focusPart} · {item.FormattedDate}{locationPart}";
        TxtCullFileInfo.Text = infoText;
        ToolTip.SetTip(TxtCullFileInfo, infoText);
        UpdateCullStatusHud(item);

        _cullLoadCts?.Cancel();
        _cullLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cullLoadCts = cts;
        var ct = cts.Token;

        _cullUpgradeCts?.Cancel();
        _cullUpgradeCts?.Dispose();
        _cullUpgradeCts = null;

        if (item.IsImageOrRaw)
        {
            if (_cullImageCache.TryGetCached(item.Path, out var cached) && cached is not null)
            {
                _currentCullDecoded = cached;
                ImgCullPreview.Source = cached.Image;
                PrefetchCullNeighbors(index);
                return;
            }

            // Thumbnail-First for instant feedback while fast preview decodes
            if (item.Thumbnail is not null)
                ImgCullPreview.Source = item.Thumbnail;

            try
            {
                var decoded = await _cullImageCache.GetOrDecodeAsync(item.Path, ct, preferFastPreview: true);
                if (ct.IsCancellationRequested || _cullIndex != index) return;

                _currentCullDecoded = decoded;
                ImgCullPreview.Source = decoded.Image;
                PrefetchCullNeighbors(index);
            }
            catch (OperationCanceledException)
            {
                // Ignored when navigating quickly
            }
            catch
            {
                if (!ct.IsCancellationRequested && _cullIndex == index && item.Thumbnail is not null)
                    ImgCullPreview.Source = item.Thumbnail;
            }
        }
        else
        {
            _currentCullDecoded = null;
            if (item.Thumbnail is not null)
                ImgCullPreview.Source = item.Thumbnail;

            try
            {
                Bitmap? bmp = await Task.Run(() => AiModuleManager.TryExtractVideoThumbnail(item.Path, 960), ct);
                if (!ct.IsCancellationRequested && _cullIndex == index && bmp is not null)
                    ImgCullPreview.Source = bmp;
            }
            catch (OperationCanceledException)
            {
                // Ignored
            }
        }
    }

    private void PrefetchCullNeighbors(int index)
    {
        if (_exploreFiltered.Count <= 1 || index < 0 || index >= _exploreFiltered.Count) return;

        int windowStart = Math.Max(0, index - 8);
        int windowEnd = Math.Min(_exploreFiltered.Count - 1, index + 8);
        var imagePaths = new List<string>(windowEnd - windowStart + 1);
        int mappedIndex = -1;

        for (int i = windowStart; i <= windowEnd; i++)
        {
            var it = _exploreFiltered[i];
            if (!it.IsImageOrRaw) continue;
            if (i == index) mappedIndex = imagePaths.Count;
            imagePaths.Add(it.Path);
        }

        if (mappedIndex >= 0 && imagePaths.Count > 1)
            _cullImageCache.PrefetchPaths(imagePaths, mappedIndex, _cullLastDirection, preferFastPreview: true);
    }

    private async void UpgradeCullToFullResAsync()
    {
        if (_cullZoom <= 1.05 || _cullIndex < 0 || _cullIndex >= _exploreFiltered.Count) return;
        if (_currentCullDecoded is not { IsDownsampledPreview: true }) return;

        var item = _exploreFiltered[_cullIndex];
        if (!item.IsImageOrRaw) return;
        int targetIndex = _cullIndex;
        string targetPath = item.Path;

        _cullUpgradeCts?.Cancel();
        _cullUpgradeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cullUpgradeCts = cts;
        var ct = cts.Token;

        try
        {
            var full = await _cullImageCache.GetOrDecodeAsync(targetPath, ct, preferFastPreview: false);
            if (ct.IsCancellationRequested || _cullIndex != targetIndex || _cullZoom <= 1.05) return;
            _currentCullDecoded = full;
            ImgCullPreview.Source = full.Image;
        }
        catch (OperationCanceledException)
        {
            // Ignored
        }
        catch
        {
            // Keep preview on failure
        }
    }

    private void UpdateCullStatusHud(OrganizerItem item)
    {
        string pick = item.PickStatus switch
        {
            PickStatus.Pick => "✅ 채택됨 (Pick)",
            PickStatus.Reject => "❌ 제외됨 (Reject)",
            _ => "• 미분류"
        };
        string stars = item.Rating > 0 ? $"  {item.RatingStars}" : "";
        string lbl = item.ColorLabel != ColorLabel.None ? $"  [{item.ColorLabel}]" : "";
        TxtCullStatusBadge.Text = $"{pick}{stars}{lbl}";

        var tagParts = new List<string>();
        if (!string.IsNullOrEmpty(item.AiHudSummary))
            tagParts.Add($"🧠 {item.AiHudSummary}");
        if (item.Tags.Count > 0)
            tagParts.Add($"🏷 {string.Join(", ", item.Tags)}");

        if (tagParts.Count > 0)
        {
            TxtCullTagsLine.Text = string.Join("   |   ", tagParts);
            TxtCullTagsLine.IsVisible = true;
        }
        else
        {
            TxtCullTagsLine.IsVisible = false;
        }
    }

    private void ApplyCullPick(PickStatus status, bool advance)
    {
        if (_cullIndex < 0 || _cullIndex >= _exploreFiltered.Count) return;
        var item = _exploreFiltered[_cullIndex];
        item.PickStatus = status;
        _cacheDb.SaveCullMetadata(item);
        UpdateCullStatusHud(item);
        if (advance && _cullIndex < _exploreFiltered.Count - 1)
            _ = NavigateCullAsync(+1);
    }

    private void ApplyCullRating(int stars)
    {
        if (_cullIndex < 0 || _cullIndex >= _exploreFiltered.Count) return;
        var item = _exploreFiltered[_cullIndex];
        item.Rating = item.Rating == stars ? 0 : stars;
        _cacheDb.SaveCullMetadata(item);
        UpdateCullStatusHud(item);
    }

    private void ApplyCullColor(ColorLabel color)
    {
        if (_cullIndex < 0 || _cullIndex >= _exploreFiltered.Count) return;
        var item = _exploreFiltered[_cullIndex];
        item.ColorLabel = item.ColorLabel == color ? ColorLabel.None : color;
        _cacheDb.SaveCullMetadata(item);
        UpdateCullStatusHud(item);
    }

    private void BtnCullPick_Click(object? sender, RoutedEventArgs e) => ApplyCullPick(PickStatus.Pick, advance: true);
    private void BtnCullReject_Click(object? sender, RoutedEventArgs e) => ApplyCullPick(PickStatus.Reject, advance: true);
    private void BtnCullUnflag_Click(object? sender, RoutedEventArgs e) => ApplyCullPick(PickStatus.Unflagged, advance: false);

    private void BtnCullStar_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int stars))
            ApplyCullRating(stars);
    }

    private void BtnCullColor_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && Enum.TryParse<ColorLabel>(btn.Tag?.ToString(), true, out var color))
            ApplyCullColor(color);
    }

    private void TxtCullQuickTag_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        string raw = (TxtCullQuickTag.Text ?? "").Trim();
        if (string.IsNullOrEmpty(raw) || _cullIndex < 0 || _cullIndex >= _exploreFiltered.Count) return;

        var item = _exploreFiltered[_cullIndex];
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!item.Tags.Contains(part, StringComparer.OrdinalIgnoreCase))
                item.Tags.Add(part);
        }
        item.NotifyMetadataChanged();
        _cacheDb.SaveCullMetadata(item);
        TxtCullQuickTag.Text = "";
        UpdateCullStatusHud(item);
        SetStatus($"'{item.Name}'에 태그 추가됨: {string.Join(", ", item.Tags)}");
        e.Handled = true;
    }

    private void BtnCullZoomToggle_Click(object? sender, RoutedEventArgs e) => ToggleCullZoom();

    private void ToggleCullZoom() => SetCullZoomAround(_cullZoom > 1.05 ? 1.0 : 2.4, null);

    private void SetCullZoomAround(double newZoom, Point? viewportPoint)
    {
        double clamped = Math.Clamp(newZoom, 1.0, 6.0);
        if (clamped <= 1.01)
        {
            _cullZoom = 1.0;
            _cullPanX = 0;
            _cullPanY = 0;
        }
        else
        {
            double oldZoom = _cullZoom;
            _cullZoom = clamped;

            if (viewportPoint is { } pt && CullViewport.Bounds.Width > 0 && CullViewport.Bounds.Height > 0)
            {
                double mx = pt.X - CullViewport.Bounds.Width * 0.5;
                double my = pt.Y - CullViewport.Bounds.Height * 0.5;
                double ratio = clamped / Math.Max(0.01, oldZoom);
                _cullPanX = mx - (mx - _cullPanX) * ratio;
                _cullPanY = my - (my - _cullPanY) * ratio;
            }
            else
            {
                _cullPanX = 0;
                _cullPanY = 0;
            }

            ClampCullPan();
        }

        ApplyCullTransform();
        if (_cullZoom > 1.05)
            UpgradeCullToFullResAsync();
    }

    private void ClampCullPan()
    {
        if (CullViewport.Bounds.Width <= 0 || CullViewport.Bounds.Height <= 0 || _cullZoom <= 1.01)
        {
            _cullPanX = 0;
            _cullPanY = 0;
            return;
        }

        double maxPanX = CullViewport.Bounds.Width * (_cullZoom - 1.0) * 0.5;
        double maxPanY = CullViewport.Bounds.Height * (_cullZoom - 1.0) * 0.5;
        _cullPanX = Math.Clamp(_cullPanX, -maxPanX, maxPanX);
        _cullPanY = Math.Clamp(_cullPanY, -maxPanY, maxPanY);
    }

    private void ApplyCullTransform()
    {
        var tg = new TransformGroup();
        tg.Children.Add(new ScaleTransform(_cullZoom, _cullZoom));
        tg.Children.Add(new TranslateTransform(_cullPanX, _cullPanY));
        ImgCullPreview.RenderTransform = tg;
    }

    private void CullViewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        bool zoomModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (!zoomModifier)
        {
            if (e.Delta.Y > 0) _ = NavigateCullAsync(-1);
            else if (e.Delta.Y < 0) _ = NavigateCullAsync(+1);
            e.Handled = true;
            return;
        }

        double factor = e.Delta.Y > 0 ? 1.25 : 0.8;
        SetCullZoomAround(_cullZoom * factor, e.GetPosition(CullViewport));
        e.Handled = true;
    }

    private void CullViewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsXButton1Pressed) { _ = NavigateCullAsync(-1); e.Handled = true; return; }
        if (props.IsXButton2Pressed) { _ = NavigateCullAsync(+1); e.Handled = true; return; }
        if (!props.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            SetCullZoomAround(_cullZoom > 1.05 ? 1.0 : 2.4, e.GetPosition(CullViewport));
            return;
        }
        if (_cullZoom <= 1.01) return;
        _cullDragging = true;
        _cullDragStart = e.GetPosition(this);
        _cullDragPanStartX = _cullPanX;
        _cullDragPanStartY = _cullPanY;
        e.Pointer.Capture(CullViewport);
    }

    private void CullViewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_cullDragging) return;
        var pos = e.GetPosition(this);
        _cullPanX = _cullDragPanStartX + (pos.X - _cullDragStart.X);
        _cullPanY = _cullDragPanStartY + (pos.Y - _cullDragStart.Y);
        ClampCullPan();
        ApplyCullTransform();
    }

    private void CullViewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_cullDragging)
        {
            _cullDragging = false;
            e.Pointer.Capture(null);
        }
    }

    private async void BtnExportXmp_Click(object? sender, RoutedEventArgs e)
    {
        int count = await Task.Run(() => XmpSidecarService.ExportBatch(_allItems));
        SetStatus(count > 0
            ? $"표준 XMP 사이드카 {count:N0}개 저장 완료 (Lightroom / Bridge / digiKam 호환)"
            : "저장할 별점·채택·라벨·태그 정보가 지정된 파일이 없습니다.");
    }

    private void BtnCullTrashRejected_Click(object? sender, RoutedEventArgs e)
    {
        var rejected = _allItems.Where(i => i.PickStatus == PickStatus.Reject && !i.IsInReferenceFolder).ToList();
        if (rejected.Count == 0)
        {
            SetStatus("제외(X)로 표시된 사진이 없습니다.");
            return;
        }
        PromptSafeTrash(rejected);
    }

    #endregion

    #region Mode 4: Physical Folder Organize, Custom Presets, Batch Rename, Date Fix & Undo

    private void ReloadPresetDropdowns(string? selectFolderId = null, string? selectFilenameId = null)
    {
        int prevFolderIdx = CmbFolderPreset.SelectedIndex;
        int prevFileIdx = CmbFilenamePreset.SelectedIndex;

        _folderPresetEntries = BatchOrganizeEngine.FolderPresets
            .Select(p => new PresetEntry(p.Label, p.Template))
            .Concat(_cacheDb.LoadCustomPresets("folder").Select(c => new PresetEntry(c.DisplayLabel, c.Template, c)))
            .ToList();

        _filenamePresetEntries = BatchOrganizeEngine.FilenamePresets
            .Select(p => new PresetEntry(p.Label, p.Template))
            .Concat(_cacheDb.LoadCustomPresets("filename").Select(c => new PresetEntry(c.DisplayLabel, c.Template, c)))
            .ToList();

        CmbFolderPreset.ItemsSource = _folderPresetEntries;
        CmbFilenamePreset.ItemsSource = _filenamePresetEntries;

        int targetFolderIdx = selectFolderId is not null
            ? _folderPresetEntries.FindIndex(e => e.Custom?.Id == selectFolderId)
            : Math.Clamp(prevFolderIdx, 0, Math.Max(0, _folderPresetEntries.Count - 1));
        CmbFolderPreset.SelectedIndex = targetFolderIdx >= 0 ? targetFolderIdx : 0;

        int targetFileIdx = selectFilenameId is not null
            ? _filenamePresetEntries.FindIndex(e => e.Custom?.Id == selectFilenameId)
            : Math.Clamp(prevFileIdx, 0, Math.Max(0, _filenamePresetEntries.Count - 1));
        CmbFilenamePreset.SelectedIndex = targetFileIdx >= 0 ? targetFileIdx : 0;
    }

    private void CmbFolderPreset_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        int idx = CmbFolderPreset.SelectedIndex;
        if (idx >= 0 && idx < _folderPresetEntries.Count && TxtFolderTemplate is not null)
        {
            var entry = _folderPresetEntries[idx];
            TxtFolderTemplate.Text = entry.Template;
            bool isCustom = entry.Custom is not null;
            if (BtnEditFolderPreset is not null) BtnEditFolderPreset.IsVisible = isCustom;
            if (BtnDelFolderPreset is not null) BtnDelFolderPreset.IsVisible = isCustom;
            UpdateTemplateSamplePreview();
        }
    }

    private void CmbFilenamePreset_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        int idx = CmbFilenamePreset.SelectedIndex;
        if (idx >= 0 && idx < _filenamePresetEntries.Count && TxtFilenameTemplate is not null)
        {
            var entry = _filenamePresetEntries[idx];
            TxtFilenameTemplate.Text = entry.Template;
            bool isCustom = entry.Custom is not null;
            if (BtnEditFilenamePreset is not null) BtnEditFilenamePreset.IsVisible = isCustom;
            if (BtnDelFilenamePreset is not null) BtnDelFilenamePreset.IsVisible = isCustom;
            UpdateTemplateSamplePreview();
        }
    }

    private void BtnAddFolderPreset_Click(object? sender, RoutedEventArgs e) =>
        OpenPresetEditor("folder", null, "", TxtFolderTemplate.Text ?? "");

    private void BtnEditFolderPreset_Click(object? sender, RoutedEventArgs e)
    {
        int idx = CmbFolderPreset.SelectedIndex;
        if (idx >= 0 && idx < _folderPresetEntries.Count && _folderPresetEntries[idx].Custom is { } c)
            OpenPresetEditor("folder", c.Id, c.Name, TxtFolderTemplate.Text ?? c.Template);
    }

    private void BtnDelFolderPreset_Click(object? sender, RoutedEventArgs e)
    {
        int idx = CmbFolderPreset.SelectedIndex;
        if (idx >= 0 && idx < _folderPresetEntries.Count && _folderPresetEntries[idx].Custom is { } c)
        {
            _cacheDb.DeleteCustomPreset(c.Id);
            ReloadPresetDropdowns();
            CmbFolderPreset.SelectedIndex = 0;
            SetStatus($"사용자 폴더 프리셋 '{c.Name}' 삭제됨");
        }
    }

    private void BtnAddFilenamePreset_Click(object? sender, RoutedEventArgs e) =>
        OpenPresetEditor("filename", null, "", TxtFilenameTemplate.Text ?? "");

    private void BtnEditFilenamePreset_Click(object? sender, RoutedEventArgs e)
    {
        int idx = CmbFilenamePreset.SelectedIndex;
        if (idx >= 0 && idx < _filenamePresetEntries.Count && _filenamePresetEntries[idx].Custom is { } c)
            OpenPresetEditor("filename", c.Id, c.Name, TxtFilenameTemplate.Text ?? c.Template);
    }

    private void BtnDelFilenamePreset_Click(object? sender, RoutedEventArgs e)
    {
        int idx = CmbFilenamePreset.SelectedIndex;
        if (idx >= 0 && idx < _filenamePresetEntries.Count && _filenamePresetEntries[idx].Custom is { } c)
        {
            _cacheDb.DeleteCustomPreset(c.Id);
            ReloadPresetDropdowns();
            CmbFilenamePreset.SelectedIndex = 0;
            SetStatus($"사용자 파일명 프리셋 '{c.Name}' 삭제됨");
        }
    }

    private void OpenPresetEditor(string kind, string? editId, string name, string template)
    {
        _editingPresetKind = kind;
        _editingPresetId = editId;
        TxtPresetEditorTitle.Text = editId is null
            ? (kind == "folder" ? "★ 새 폴더 프리셋 저장" : "★ 새 파일명 프리셋 저장")
            : (kind == "folder" ? "✎ 폴더 프리셋 수정" : "✎ 파일명 프리셋 수정");
        TxtPresetName.Text = name;
        TxtPresetTemplate.Text = template;
        PresetEditorOverlay.IsVisible = true;
    }

    private void BtnCancelPresetEditor_Click(object? sender, RoutedEventArgs e) => PresetEditorOverlay.IsVisible = false;

    private void BtnSavePresetEditor_Click(object? sender, RoutedEventArgs e)
    {
        string name = (TxtPresetName.Text ?? "").Trim();
        string tpl = (TxtPresetTemplate.Text ?? "").Trim();
        if (string.IsNullOrEmpty(name))
        {
            SetStatus("프리셋 이름을 입력하세요.");
            return;
        }

        string id = _editingPresetId ?? Guid.NewGuid().ToString("N")[..10];
        var preset = new CustomOrganizePreset(id, _editingPresetKind, name, tpl);
        _cacheDb.SaveCustomPreset(preset);
        PresetEditorOverlay.IsVisible = false;

        if (_editingPresetKind == "folder")
            ReloadPresetDropdowns(selectFolderId: id);
        else
            ReloadPresetDropdowns(selectFilenameId: id);

        SetStatus($"사용자 프리셋 '{name}' 저장 완료 (재실행 후에도 유지됨)");
    }

    private void TemplateTextBox_TextChanged(object? sender, TextChangedEventArgs e) => UpdateTemplateSamplePreview();

    private void UpdateTemplateSamplePreview()
    {
        if (TxtTemplateSample is null || TxtFolderTemplate is null || TxtFilenameTemplate is null)
            return;

        var sampleItem = _allItems.FirstOrDefault(i => !i.IsCorrupt) ?? new OrganizerItem
        {
            Path = "/Photos/DSC04821.JPG",
            Name = "DSC04821.JPG",
            Size = 4_200_000,
            TakenAt = new DateTime(2026, 8, 15, 14, 30, 22),
            DateSource = "exif",
            Kind = "image",
            CameraModel = "A7M4",
            LocationName = "대한민국 · 제주"
        };

        var previewPlan = BatchOrganizeEngine.BuildDryRunPlan([sampleItem], new OrganizePlanOptions
        {
            DestinationRoot = "/Organized",
            Mode = OrganizeMode.Copy,
            FolderTemplate = (TxtFolderTemplate.Text ?? "").Trim(),
            FilenameTemplate = (TxtFilenameTemplate.Text ?? "").Trim(),
            IncludeCompanions = false
        });

        if (previewPlan.Count > 0)
            TxtTemplateSample.Text = $"예시 결과: {previewPlan[0].TargetRelative.Replace('\\', '/')}";
    }

    private async void BtnOrgPickDest_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "정리된 사진을 저장할 대상 루트 폴더 선택",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;
        string? picked = folders[0].TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(picked))
            TxtOrgDest.Text = picked;
    }

    private List<OrganizerItem> GetOrganizeScopeItems() => CmbOrgScope.SelectedIndex switch
    {
        0 => _allItems.Where(i => !i.IsCorrupt && !i.Category.StartsWith("_삭제후보", StringComparison.Ordinal) && i.PickStatus != PickStatus.Reject).ToList(),
        1 => _allItems.Where(i => !i.IsCorrupt && i.PickStatus == PickStatus.Pick).ToList(),
        2 => _exploreFiltered.Where(i => !i.IsCorrupt).ToList(),
        _ => _allItems.Where(i => !i.IsCorrupt).ToList()
    };

    private void BtnBuildDryRun_Click(object? sender, RoutedEventArgs e)
    {
        var scopeItems = GetOrganizeScopeItems();
        if (scopeItems.Count == 0)
        {
            SetStatus("정리할 유효한 대상 파일이 없습니다. 먼저 폴더를 스캔하세요.");
            return;
        }

        string dest = (TxtOrgDest.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(dest))
            dest = _scannedFolder ?? scopeItems[0].DirectoryPath;

        var opts = new OrganizePlanOptions
        {
            DestinationRoot = dest,
            Mode = RadOrgMove.IsChecked == true ? OrganizeMode.Move : OrganizeMode.Copy,
            FolderTemplate = (TxtFolderTemplate.Text ?? "").Trim(),
            FilenameTemplate = (TxtFilenameTemplate.Text ?? "").Trim(),
            IncludeCompanions = ChkIncludeCompanions.IsChecked == true,
            KeepLivePhotoWithPhotoOnFormatSplit = ChkKeepLivePhotoTogether.IsChecked == true
        };

        _currentDryRun = BatchOrganizeEngine.BuildDryRunPlan(scopeItems, opts);
        DryRunList.ItemsSource = _currentDryRun;

        int actionable = _currentDryRun.Count(p => !p.IsNoOp);
        int skipped = _currentDryRun.Count - actionable;
        int collisions = _currentDryRun.Count(p => p.HadCollision);
        int companions = _currentDryRun.Sum(p => p.CompanionMappings.Count);
        string modeStr = opts.Mode == OrganizeMode.Move ? "이동" : "복사";

        TxtDryRunStats.Text = $"{modeStr} {actionable:N0}건 · 쌍 파일 +{companions:N0} · 건너뜀 {skipped:N0} · 충돌 회피 {collisions:N0}";
        BtnExecuteOrganize.IsEnabled = actionable > 0;
        SetStatus($"Dry-Run 미리보기 생성 완료 ({actionable:N0}건 실행 가능)");
    }

    private void BtnExecuteOrganize_Click(object? sender, RoutedEventArgs e)
    {
        int actionable = _currentDryRun.Count(p => !p.IsNoOp);
        if (actionable == 0) return;

        string modeStr = RadOrgMove.IsChecked == true ? "이동" : "복사";
        TxtConfirmOrgDetail.Text =
            $"총 {actionable:N0}개 파일을 '{TxtOrgDest.Text}' 기준으로 {modeStr}·정리합니다.\n계속 진행할까요?";
        ConfirmOrganizeOverlay.IsVisible = true;
    }

    private void BtnCancelOrg_Click(object? sender, RoutedEventArgs e) => ConfirmOrganizeOverlay.IsVisible = false;

    private async void BtnConfirmOrg_Click(object? sender, RoutedEventArgs e)
    {
        ConfirmOrganizeOverlay.IsVisible = false;
        BtnExecuteOrganize.IsEnabled = false;
        PnlProgress.IsVisible = true;
        PrgScan.Value = 0;

        string modeStr = RadOrgMove.IsChecked == true ? "이동 정리" : "복사 정리";
        string desc = $"{modeStr} ({TxtFolderTemplate.Text})";

        var progress = new Progress<(int Done, int Total)>(p =>
        {
            PrgScan.Value = p.Total > 0 ? (double)p.Done / p.Total * 100.0 : 0;
            TxtProgress.Text = $"파일 정리 실행 중… {p.Done:N0} / {p.Total:N0}";
        });

        var result = await BatchOrganizeEngine.ExecutePlanAsync(_currentDryRun, _cacheDb, desc, progress);
        PnlProgress.IsVisible = false;

        _currentDryRun = [];
        DryRunList.ItemsSource = null;
        TxtDryRunStats.Text = $"실행 완료: 성공 {result.Succeeded:N0} · 건너뜀 {result.Skipped:N0} · 오류 {result.Failed:N0}";

        RefreshUndoHistory();
        RefreshExploreView();
        SetStatus($"정리 완료 — 성공 {result.Succeeded:N0}건, 오류 {result.Failed:N0}건 (하단 작업 저널에서 언제든 되돌리기 가능)");
    }

    private void RefreshUndoHistory()
    {
        UndoBatchesList.ItemsSource = _cacheDb.GetRecentBatches(20);
    }

    private async void BtnUndoBatch_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not OperationBatchRecord batch) return;
        btn.IsEnabled = false;
        var origContent = btn.Content;
        btn.Content = "복구 중...";

        PnlProgress.IsVisible = true;
        PrgScan.Value = 0;
        TxtScannedFolder.Text = batch.DisplayTitle;
        TxtProgress.Text = $"↩ 되돌리기 준비 중... 0 / {batch.Entries.Count:N0}";
        SetStatus($"되돌리기 진행 중: {batch.Entries.Count:N0}건");

        var progress = new Progress<(int Done, int Total)>(p =>
        {
            double pct = p.Total > 0 ? (double)p.Done / p.Total * 100.0 : 0;
            PrgScan.Value = pct;
            TxtProgress.Text = $"↩ 되돌리기 진행 중... {p.Done:N0} / {p.Total:N0} ({pct:F0}%)";
        });

        try
        {
            var (restored, failed, _) = await BatchOrganizeEngine.UndoBatchAsync(batch, _cacheDb, _allItems, progress);
            RefreshUndoHistory();
            ReclassifyAll(preserveSelection: true);
            SetStatus($"되돌리기 완료: {restored:N0}건 원상 복구" + (failed > 0 ? $" (오류 {failed}건)" : ""));
        }
        finally
        {
            PnlProgress.IsVisible = false;
            btn.Content = origContent;
        }
    }

    private async void BtnRepairFilenameDates_Click(object? sender, RoutedEventArgs e)
    {
        var targets = _allItems.Where(i => !i.IsCorrupt && i.DateSource == "filename").ToList();
        if (targets.Count == 0)
        {
            SetStatus("파일명에서 날짜가 복구된 대상(카톡·스크린샷 등)이 없습니다.");
            return;
        }

        var res = await BatchOrganizeEngine.RepairOrShiftTimestampsAsync(
            targets, shiftOffset: null, syncParsedFilenameDates: true, _cacheDb);
        RefreshUndoHistory();
        SetStatus($"파일명 날짜 복구 완료: {res.Succeeded:N0}개 파일의 수정시각이 촬영일과 동기화되었습니다.");
    }

    private async void BtnApplyTimeShift_Click(object? sender, RoutedEventArgs e)
    {
        if (!double.TryParse((TxtShiftHours.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double hours) ||
            Math.Abs(hours) < 0.01)
        {
            SetStatus("올바른 시간(예: +9 또는 -7)을 입력하세요.");
            return;
        }

        var targets = GetOrganizeScopeItems();
        if (targets.Count == 0) return;

        var res = await BatchOrganizeEngine.RepairOrShiftTimestampsAsync(
            targets, shiftOffset: TimeSpan.FromHours(hours), syncParsedFilenameDates: false, _cacheDb);
        RefreshUndoHistory();
        ReclassifyAll(preserveSelection: true);
        SetStatus($"시간 시프트 완료 ({(hours >= 0 ? "+" : "")}{hours:F1}시간): {res.Succeeded:N0}개 파일 적용됨");
    }

    #endregion

    #region Safe Recycle Bin Flow (Shared)

    private void PromptSafeTrash(List<OrganizerItem> targets)
    {
        if (targets.Count == 0) return;
        _pendingTrashTargets = targets;
        long bytes = targets.Sum(i => i.Size);
        TxtConfirmTrashDetail.Text =
            $"선택한 {targets.Count:N0}개 파일 (총 {ExifService.FormatFileSize(bytes)})을 휴지통으로 이동할까요?";
        ConfirmTrashOverlay.IsVisible = true;
    }

    private void BtnCancelTrash_Click(object? sender, RoutedEventArgs e) => ConfirmTrashOverlay.IsVisible = false;

    private async void BtnConfirmTrash_Click(object? sender, RoutedEventArgs e)
    {
        ConfirmTrashOverlay.IsVisible = false;
        var targets = _pendingTrashTargets.ToList();
        _pendingTrashTargets = [];
        if (targets.Count == 0) return;

        var movedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await Task.Run(() =>
        {
            foreach (var item in targets)
            {
                try
                {
                    if (File.Exists(item.Path))
                        FileOperationService.DeleteToRecycleBin(item.Path);
                    movedPaths.Add(item.Path);

                    string xmp = XmpSidecarService.GetSidecarPath(item.Path);
                    if (File.Exists(xmp))
                    {
                        try { FileOperationService.DeleteToRecycleBin(xmp); } catch { }
                    }
                }
                catch { }
            }
        });

        _allItems.RemoveAll(it => movedPaths.Contains(it.Path));
        ReclassifyAll(preserveSelection: true);
        SetStatus($"휴지통으로 {movedPaths.Count:N0}개 파일을 안전하게 이동했습니다.");
    }

    #endregion

    #region Optional AI & Add-On Modules Modal + Live AI Inference Trigger

    private async void BtnRunAi_Click(object? sender, RoutedEventArgs e)
    {
        if (!AiModuleManager.IsLocalAiReady)
        {
            RefreshModulesModal();
            TxtModuleActionStatus.Text = "먼저 [⚡ AI 팩 원클릭 설치]를 눌러 로컬 ONNX 추론 엔진과 모델을 활성화하세요.";
            ModulesOverlay.IsVisible = true;
            return;
        }

        if (_allItems.Count == 0)
        {
            SetStatus("먼저 분석할 사진 폴더를 스캔하세요.");
            return;
        }

        BtnRunAi.IsEnabled = false;
        PnlProgress.IsVisible = true;
        PrgScan.Value = 0;

        var progress = new Progress<ScanProgress>(p =>
        {
            PrgScan.Value = p.Total > 0 ? (double)p.Scanned / p.Total * 100.0 : 0;
            string hitNote = p.CacheHits > 0 ? $" (AI 캐시 {p.CacheHits:N0})" : "";
            TxtProgress.Text = $"{p.Stage}  {p.Scanned:N0} / {p.Total:N0}{hitNote}";
        });

        try
        {
            var aiSum = await AiModuleManager.RunBatchAiAnalysisAsync(
                _allItems, _scannedFolder ?? "", _cacheDb, progress);

            ReclassifyAll(preserveSelection: true);
            SetStatus($"로컬 AI 분석 완료 — 인물 사진 {aiSum.PhotosWithFaces:N0}장, 눈감김 의심 {aiSum.BlinkSuspectCount:N0}장, 장면 태깅 {aiSum.SceneTaggedCount:N0}장 (캐시 적중 {aiSum.CacheHits:N0})");
        }
        catch (Exception ex)
        {
            SetStatus($"로컬 AI 분석 오류: {ex.Message}");
        }
        finally
        {
            PnlProgress.IsVisible = false;
            BtnRunAi.IsEnabled = true;
        }
    }

    private void BtnModules_Click(object? sender, RoutedEventArgs e)
    {
        RefreshModulesModal();
        ModulesOverlay.IsVisible = true;
    }

    private void BtnCloseModules_Click(object? sender, RoutedEventArgs e) => ModulesOverlay.IsVisible = false;

    private void RefreshModulesModal()
    {
        TxtHardwareNote.Text = AiModuleManager.DetectHardwareAccelerationSummary();
        TxtModulesHwInfo.Text = $"하드웨어 가속 환경: {AiModuleManager.DetectHardwareAccelerationSummary()}";
        var (cachedFiles, dbBytes) = _cacheDb.GetStats();
        TxtModulesCacheInfo.Text = $"SQLite 캐시: {cachedFiles:N0}개 인덱싱됨 ({ExifService.FormatFileSize(dbBytes)}) · DB 경로: {_cacheDb.DatabasePath}";
        var statuses = AiModuleManager.GetModuleStatuses();
        ModulesList.ItemsSource = statuses;
        BtnInstallAllAi.IsVisible = statuses.Any(s => s.Category == "Local AI" && !s.IsInstalled);
        TxtModuleActionStatus.Text = "";
    }

    private async void BtnInstallAllAi_Click(object? sender, RoutedEventArgs e)
    {
        BtnInstallAllAi.IsEnabled = false;
        var prog = new Progress<string>(msg => TxtModuleActionStatus.Text = msg);
        var (ok, finalMsg) = await AiModuleManager.InstallRecommendedAiPackAsync(prog);
        RefreshModulesModal();
        TxtModuleActionStatus.Text = finalMsg;
        BtnInstallAllAi.IsEnabled = true;
        if (ok && _allItems.Count > 0)
            SetStatus("로컬 AI 팩 설치 완료! 상단 [🧠 AI 분석]을 누르면 즉시 인물·눈감김·장면을 분류합니다.");
    }

    private async void BtnDownloadModule_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not OptionalModuleStatus mod) return;
        btn.IsEnabled = false;
        TxtModuleActionStatus.Text = $"{mod.Name} 다운로드 및 활성화 중...";

        var (ok, msg) = await AiModuleManager.DownloadModuleAsync(mod);
        RefreshModulesModal();
        TxtModuleActionStatus.Text = msg;
        if (!ok) btn.IsEnabled = true;
    }

    private void BtnOpenModelsFolder_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            string dir = AiModuleManager.ModulesRootDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { }
    }

    private void BtnClearCache_Click(object? sender, RoutedEventArgs e)
    {
        _cacheDb.ClearFileCache();
        RefreshModulesModal();
        TxtModuleActionStatus.Text = "SQLite 스캔 캐시가 초기화되었습니다. 다음 스캔 시 새로 분석합니다.";
    }

    #endregion

    #region Built-in Help & Preview LRU Cache / Prefetch Helpers

    private void BtnHelp_Click(object? sender, RoutedEventArgs e) => ManualOverlay.IsVisible = true;
    private void BtnCloseManual_Click(object? sender, RoutedEventArgs e) => ManualOverlay.IsVisible = false;

    private Bitmap? TryGetCachedPreview(string filePath)
    {
        lock (_previewCacheLock)
        {
            if (_previewCache.TryGetValue(filePath, out var bmp))
            {
                _previewLru.Remove(filePath);
                _previewLru.AddLast(filePath);
                return bmp;
            }
        }
        return null;
    }

    private Bitmap? GetOrDecodePreview(string filePath, int maxWidth, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !File.Exists(filePath)) return null;
        if (TryGetCachedPreview(filePath) is { } cached) return cached;

        var bmp = ImageDecoderService.DecodeThumbnail(filePath, maxWidth, ct);
        if (bmp is not null && !ct.IsCancellationRequested)
        {
            lock (_previewCacheLock)
            {
                if (!_previewCache.ContainsKey(filePath))
                {
                    if (_previewCache.Count >= PreviewCacheCapacity && _previewLru.First is { } oldest)
                    {
                        _previewCache.Remove(oldest.Value);
                        _previewLru.RemoveFirst();
                    }
                    _previewCache[filePath] = bmp;
                    _previewLru.AddLast(filePath);
                }
            }
        }
        return bmp;
    }

    private void PrefetchPreviewsInBackground(List<string> paths, int maxWidth)
    {
        if (paths.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (string p in paths)
            {
                if (TryGetCachedPreview(p) is null)
                    GetOrDecodePreview(p, maxWidth, CancellationToken.None);
            }
        });
    }

    private void SetStatus(string text) => TxtBottomStatus.Text = text;

    #endregion
}
