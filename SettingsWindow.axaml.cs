using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using FlashView.Models;
using FlashView.Services;

namespace FlashView;

public partial class SettingsWindow : Window
{
    public sealed class ShortcutRow : INotifyPropertyChanged
    {
        public required string Id { get; init; }
        public required string Label { get; init; }
        public required string Group { get; init; }

        private string _gesture = "";
        public string Gesture
        {
            get => _gesture;
            set
            {
                _gesture = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayGesture));
            }
        }

        private bool _isRecording;
        public bool IsRecording
        {
            get => _isRecording;
            set
            {
                _isRecording = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayGesture));
            }
        }

        public string DisplayGesture => _isRecording
            ? "키를 누르세요..."
            : AppSettings.FormatGestureForDisplay(_gesture);

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public AppSettings ResultSettings { get; private set; }
    private readonly ObservableCollection<ShortcutRow> _shortcutRows = [];
    private readonly ObservableCollection<ShortcutRow> _organizerShortcutRows = [];
    private ShortcutRow? _recordingRow;
    private UpdateCheckResult? _latestUpdateResult;
    private readonly string? _currentImagePath;

    public SettingsWindow() : this(new AppSettings(), null, false) { }

    public SettingsWindow(AppSettings currentSettings, string? currentImagePath = null, bool startOnShortcutsTab = false)
    {
        InitializeComponent();
        _currentImagePath = currentImagePath;
        ResultSettings = currentSettings.Clone();
        ShortcutsList.ItemsSource = _shortcutRows;
        OrganizerShortcutsList.ItemsSource = _organizerShortcutRows;
        CardContextMenu.IsVisible = OperatingSystem.IsWindows();
        PopulateControls();
        RefreshAssociationStatus();

        if (startOnShortcutsTab)
            NavShortcuts.IsChecked = true;

        AddHandler(KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);
    }

    private void PopulateControls()
    {
        SelectComboByTag(CmbTheme, ResultSettings.Theme.ToString());
        SelectComboByTag(CmbWheelMode, ResultSettings.MouseWheelMode.ToString());
        ChkUpscaleFit.IsChecked = ResultSettings.UpscaleSmallImagesInFit;
        ChkLoopNav.IsChecked = ResultSettings.LoopNavigation;
        ChkAutoAdvanceVolume.IsChecked = ResultSettings.AutoAdvanceVolume;
        ChkRememberLastPage.IsChecked = ResultSettings.RememberLastPage;
        ChkFilmstripStart.IsChecked = ResultSettings.ShowFilmstripOnStart;
        ChkSpeedBadge.IsChecked = ResultSettings.ShowSpeedBadge;
        ChkFastRawPreview.IsChecked = ResultSettings.PreferFastRawPreview;
        ChkConfirmDelete.IsChecked = ResultSettings.ConfirmBeforeDelete;

        SelectComboByTag(CmbCacheLimit, ResultSettings.CacheMemoryLimitMB.ToString());
        SelectComboByTag(CmbPrefetchCount, ResultSettings.PrefetchCount.ToString());
        SelectComboByTag(CmbRenderQuality, ResultSettings.RenderQuality.ToString());

        TxtCurrentVersion.Text = $"현재 버전: v{UpdateService.GetCurrentVersion()} ({UpdateService.GetCurrentRid()})";
        TxtGitHubRepo.Text = ResultSettings.UpdateGitHubRepo;
        ChkAutoCheckUpdates.IsChecked = ResultSettings.AutoCheckUpdatesOnStartup;

        _shortcutRows.Clear();
        foreach (var (id, label, def) in ShortcutActions.Definitions)
        {
            string gesture = ResultSettings.Shortcuts.TryGetValue(id, out var g) ? g : def;
            _shortcutRows.Add(new ShortcutRow { Id = id, Label = label, Group = "viewer", Gesture = gesture });
        }

        _organizerShortcutRows.Clear();
        foreach (var (id, label, def) in ShortcutActions.OrganizerDefinitions)
        {
            string gesture = ResultSettings.Shortcuts.TryGetValue(id, out var g) ? g : def;
            _organizerShortcutRows.Add(new ShortcutRow { Id = id, Label = label, Group = "organizer", Gesture = gesture });
        }
    }

    private static void SelectComboByTag(ComboBox cmb, string tag)
    {
        foreach (var item in cmb.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = cbi;
                return;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private static string GetComboTag(ComboBox cmb, string fallback)
    {
        return (cmb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;
    }

    private void Nav_Checked(object? sender, RoutedEventArgs e)
    {
        if (PanelGeneral is null) return;
        CancelRecording();
        PanelGeneral.IsVisible = NavGeneral.IsChecked == true;
        PanelPerformance.IsVisible = NavPerformance.IsChecked == true;
        PanelShortcuts.IsVisible = NavShortcuts.IsChecked == true;
        PanelAssociations.IsVisible = NavAssociations.IsChecked == true;
        PanelUpdates.IsVisible = NavUpdates.IsChecked == true;
    }

    #region Shortcut Recording

    private void BtnRecordShortcut_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string actionId)
        {
            CancelRecording();
            var row = _shortcutRows.FirstOrDefault(r => r.Id == actionId)
                      ?? _organizerShortcutRows.FirstOrDefault(r => r.Id == actionId);
            if (row is not null)
            {
                _recordingRow = row;
                row.IsRecording = true;
                TxtShortcutHint.Text = $"[{row.Label}] 새 단축키를 누르세요 (Esc: 취소, Backspace: 단축키 해제)";
                TxtShortcutHint.IsVisible = true;
            }
        }
    }

    private void CancelRecording()
    {
        if (_recordingRow is not null)
        {
            _recordingRow.IsRecording = false;
            _recordingRow = null;
        }
        if (TxtShortcutHint is not null)
            TxtShortcutHint.IsVisible = false;
    }

    private void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_recordingRow is null)
        {
            if (e.Key == Key.Escape)
            {
                Close(false);
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        var key = e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return;

        if (key == Key.Escape)
        {
            CancelRecording();
            return;
        }

        var mods = e.KeyModifiers;
        string newGesture = (key == Key.Back && mods == KeyModifiers.None)
            ? ""
            : AppSettings.FormatGesture(key, mods);

        if (!string.IsNullOrEmpty(newGesture))
        {
            var groupRows = _recordingRow.Group == "organizer" ? _organizerShortcutRows : _shortcutRows;
            var conflict = groupRows.FirstOrDefault(r =>
                r.Id != _recordingRow.Id &&
                string.Equals(r.Gesture, newGesture, StringComparison.OrdinalIgnoreCase));

            if (conflict is not null)
            {
                conflict.Gesture = "";
                TxtShortcutHint.Text = $"'{AppSettings.FormatGestureForDisplay(newGesture)}'이(가) [{conflict.Label}]에서 해제되어 [{_recordingRow.Label}]에 할당되었습니다.";
                TxtShortcutHint.IsVisible = true;
            }
            else
            {
                TxtShortcutHint.IsVisible = false;
            }
        }

        _recordingRow.Gesture = newGesture;
        _recordingRow.IsRecording = false;
        _recordingRow = null;
    }

    private void BtnResetShortcuts_Click(object? sender, RoutedEventArgs e)
    {
        CancelRecording();
        var defaults = AppSettings.CreateDefaultShortcuts();
        foreach (var row in _shortcutRows)
        {
            if (defaults.TryGetValue(row.Id, out var g))
                row.Gesture = g;
        }
        foreach (var row in _organizerShortcutRows)
        {
            if (defaults.TryGetValue(row.Id, out var g))
                row.Gesture = g;
        }
        TxtShortcutHint.Text = "모든 단축키가 기본값으로 초기화되었습니다.";
        TxtShortcutHint.IsVisible = true;
    }

    #endregion

    #region File Associations

    private void RefreshAssociationStatus()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                TxtAssocStatus.Text = "macOS: Finder에서 이미지 우클릭 → '정보 가져오기' → '다음으로 열기: FlashView' → '모두 변경'을 사용해 주세요.";
                return;
            }

            bool registered = FileAssociationService.IsRegistered();
            var exts = FileAssociationService.GetRegisteredExtensions();
            TxtAssocStatus.Text = registered
                ? (OperatingSystem.IsWindows()
                    ? $"등록됨 ({exts.Count}개 확장자) — Windows 기본 앱 설정에서 FlashView를 선택할 수 있습니다."
                    : "Linux 데스크톱 항목(~/.local/share/applications/flashview.desktop)에 등록됨")
                : "미등록 — 아래에서 확장자를 선택하고 '선택한 확장자 등록'을 눌러주세요.";

            if (exts.Count > 0)
            {
                ChkExtStandard.IsChecked = FileAssociationService.StandardExtensions.Any(e => exts.Contains(e));
                ChkExtModern.IsChecked = FileAssociationService.ModernExtensions.Any(e => exts.Contains(e));
                ChkExtRaw.IsChecked = FileAssociationService.RawExtensions.Any(e => exts.Contains(e));
                ChkExtDesign.IsChecked = FileAssociationService.DesignExtensions.Any(e => exts.Contains(e));
            }

            ChkContextMenu.IsChecked = FileAssociationService.IsContextMenuEnabled();
        }
        catch (Exception ex)
        {
            TxtAssocStatus.Text = $"상태 확인 실패: {ex.Message}";
        }
    }

    private void BtnRegisterAssoc_Click(object? sender, RoutedEventArgs e)
    {
        var selected = new List<string>();
        if (ChkExtStandard.IsChecked == true) selected.AddRange(FileAssociationService.StandardExtensions);
        if (ChkExtModern.IsChecked == true) selected.AddRange(FileAssociationService.ModernExtensions);
        if (ChkExtRaw.IsChecked == true) selected.AddRange(FileAssociationService.RawExtensions);
        if (ChkExtDesign.IsChecked == true) selected.AddRange(FileAssociationService.DesignExtensions);

        if (selected.Count == 0 && OperatingSystem.IsWindows())
        {
            TxtAssocStatus.Text = "최소 하나 이상의 확장자 그룹을 선택하세요.";
            return;
        }

        try
        {
            FileAssociationService.RegisterFileAssociations(selected);
            RefreshAssociationStatus();
            TxtAssocStatus.Text = $"등록 완료! ({selected.Count}개 확장자) 시스템 기본 앱 설정에서 FlashView를 지정할 수 있습니다.";
        }
        catch (Exception ex)
        {
            TxtAssocStatus.Text = ex.Message;
        }
    }

    private void BtnUnregisterAssoc_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            FileAssociationService.UnregisterAll();
            RefreshAssociationStatus();
            TxtAssocStatus.Text = "모든 파일 연결 등록이 해제되었습니다.";
        }
        catch (Exception ex)
        {
            TxtAssocStatus.Text = $"해제 실패: {ex.Message}";
        }
    }

    private void ChkContextMenu_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            FileAssociationService.SetContextMenu(ChkContextMenu.IsChecked == true);
        }
        catch (Exception ex)
        {
            TxtAssocStatus.Text = $"우클릭 메뉴 설정 실패: {ex.Message}";
            RefreshAssociationStatus();
        }
    }

    private void BtnOpenDefaultApps_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            FileAssociationService.OpenSystemDefaultAppsSettings();
        }
        catch (Exception ex)
        {
            TxtAssocStatus.Text = $"시스템 설정을 열 수 없습니다: {ex.Message}";
        }
    }

    #endregion

    #region Auto Updates

    private async void BtnCheckUpdate_Click(object? sender, RoutedEventArgs e)
    {
        string repo = UpdateService.NormalizeGitHubRepo(TxtGitHubRepo.Text ?? "");
        if (string.IsNullOrEmpty(repo))
        {
            TxtUpdateStatus.Text = "올바른 GitHub 저장소(예: oddity1968/FlashView)를 입력해 주세요.";
            UpdateResultCard.IsVisible = false;
            return;
        }

        TxtGitHubRepo.Text = repo;
        BtnCheckUpdate.IsEnabled = false;
        TxtUpdateStatus.Text = $"'{repo}'에서 최신 버전을 확인하는 중...";
        UpdateResultCard.IsVisible = false;

        var result = await UpdateService.CheckForUpdatesAsync(repo);
        BtnCheckUpdate.IsEnabled = true;
        _latestUpdateResult = result;

        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            TxtUpdateStatus.Text = result.ErrorMessage;
            return;
        }

        if (result.IsUpdateAvailable)
        {
            TxtUpdateStatus.Text = $"새 버전 {result.LatestTag}이(가) 출시되었습니다!";
            TxtNewVersionTitle.Text = $"🚀 새 버전 {result.LatestTag} (현재 v{result.CurrentVersion})";
            TxtReleaseNotes.Text = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                ? "변경 내역이 없습니다."
                : result.ReleaseNotes.Trim();
            BtnInstallUpdate.IsEnabled = !string.IsNullOrWhiteSpace(result.DownloadUrl);
            UpdateResultCard.IsVisible = true;
        }
        else
        {
            TxtUpdateStatus.Text = $"현재 최신 버전(v{result.CurrentVersion})을 사용 중입니다.";
        }
    }

    private async void BtnInstallUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_latestUpdateResult is null || !_latestUpdateResult.IsUpdateAvailable) return;

        BtnInstallUpdate.IsEnabled = false;
        BtnCheckUpdate.IsEnabled = false;
        PrgUpdateDownload.IsVisible = true;
        PrgUpdateDownload.Value = 0;

        var progress = new Progress<double>(p =>
        {
            PrgUpdateDownload.Value = p;
            TxtUpdateStatus.Text = $"업데이트 다운로드 중... {p:F0}%";
        });

        try
        {
            await UpdateService.DownloadAndInstallAsync(_latestUpdateResult, _currentImagePath, progress);
            TxtUpdateStatus.Text = "압축 해제 완료! FlashView를 재시작합니다...";
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        }
        catch (Exception ex)
        {
            TxtUpdateStatus.Text = $"업데이트 실패: {ex.Message}";
            BtnInstallUpdate.IsEnabled = true;
            BtnCheckUpdate.IsEnabled = true;
            PrgUpdateDownload.IsVisible = false;
        }
    }

    private void BtnOpenReleasePage_Click(object? sender, RoutedEventArgs e)
    {
        if (_latestUpdateResult is not null && !string.IsNullOrWhiteSpace(_latestUpdateResult.ReleasePageUrl))
        {
            Process.Start(new ProcessStartInfo(_latestUpdateResult.ReleasePageUrl) { UseShellExecute = true });
        }
    }

    #endregion

    #region Save / Cancel / Reset

    private void BtnResetAll_Click(object? sender, RoutedEventArgs e)
    {
        CancelRecording();
        ResultSettings = new AppSettings();
        PopulateControls();
    }

    private void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        CancelRecording();

        ResultSettings.Theme = Enum.TryParse<AppTheme>(GetComboTag(CmbTheme, "Dark"), out var theme) ? theme : AppTheme.Dark;
        ResultSettings.MouseWheelMode = Enum.TryParse<MouseWheelMode>(GetComboTag(CmbWheelMode, "Zoom"), out var wheel) ? wheel : MouseWheelMode.Zoom;
        ResultSettings.UpscaleSmallImagesInFit = ChkUpscaleFit.IsChecked == true;
        ResultSettings.LoopNavigation = ChkLoopNav.IsChecked == true;
        ResultSettings.AutoAdvanceVolume = ChkAutoAdvanceVolume.IsChecked == true;
        ResultSettings.RememberLastPage = ChkRememberLastPage.IsChecked == true;
        ResultSettings.ShowFilmstripOnStart = ChkFilmstripStart.IsChecked == true;
        ResultSettings.ShowSpeedBadge = ChkSpeedBadge.IsChecked == true;
        ResultSettings.PreferFastRawPreview = ChkFastRawPreview.IsChecked == true;
        ResultSettings.ConfirmBeforeDelete = ChkConfirmDelete.IsChecked == true;

        if (int.TryParse(GetComboTag(CmbCacheLimit, "512"), out int cacheMb))
            ResultSettings.CacheMemoryLimitMB = cacheMb;
        if (int.TryParse(GetComboTag(CmbPrefetchCount, "3"), out int prefetch))
            ResultSettings.PrefetchCount = prefetch;
        ResultSettings.RenderQuality = Enum.TryParse<RenderQualityMode>(GetComboTag(CmbRenderQuality, "Auto"), out var rq) ? rq : RenderQualityMode.Auto;

        ResultSettings.AutoCheckUpdatesOnStartup = ChkAutoCheckUpdates.IsChecked == true;
        ResultSettings.UpdateGitHubRepo = UpdateService.NormalizeGitHubRepo(TxtGitHubRepo.Text ?? "");

        ResultSettings.Shortcuts.Clear();
        foreach (var row in _shortcutRows)
            ResultSettings.Shortcuts[row.Id] = row.Gesture;
        foreach (var row in _organizerShortcutRows)
            ResultSettings.Shortcuts[row.Id] = row.Gesture;

        Close(true);
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    #endregion
}
