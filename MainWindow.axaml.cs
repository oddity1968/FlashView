using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FlashView.Models;
using FlashView.Organizer;
using FlashView.Services;
using ImageMagick;

namespace FlashView;

public partial class MainWindow : Window
{
    private readonly string? _initialPath;
    private readonly ImageCacheService _imageCache = new();
    private readonly ThumbnailCacheService _thumbCache = new();
    private AppSettings _settings;

    private readonly ObservableCollection<ImageEntry> _entries = [];
    private int _currentIndex = -1;
    private int _lastDirection = 1;
    private DecodedImage? _currentDecoded;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _exifCts;

    // Transform state
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private int _rotationAngle;
    private bool _flipH;
    private bool _flipV;
    private bool _isFitMode = true;

    // Panning state
    private bool _isDragging;
    private Point _dragStartPoint;
    private double _dragStartPanX;
    private double _dragStartPanY;

    private readonly DispatcherTimer _qualityTimer;
    private readonly DispatcherTimer _animTimer;
    private int _animFrameIndex;
    private readonly DispatcherTimer _toastTimer;

    // UI state
    private bool _isFullscreen;
    private WindowState _prevWindowState = WindowState.Normal;
    private bool _showFilmstrip = true;
    private bool _showExif;
    private bool _showGrid;
    private bool _suppressSelectionChanged;
    private string? _lastDestinationFolder;
    private UpdateCheckResult? _availableUpdate;
    private OrganizerWindow? _organizerWindow;

    public MainWindow() : this(null) { }

    public MainWindow(string? initialPath)
    {
        InitializeComponent();
        _initialPath = initialPath;
        _settings = SettingsService.Load();

        FilmstripList.ItemsSource = _entries;

        _qualityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _qualityTimer.Tick += (_, _) =>
        {
            _qualityTimer.Stop();
            UpdateBitmapScalingMode(isInteracting: false);
        };

        _animTimer = new DispatcherTimer();
        _animTimer.Tick += AnimTimer_Tick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.IsVisible = false;
        };

        AddHandler(KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DropEvent, Window_Drop);

        Opened += Window_Opened;
        Closing += Window_Closing;

        ApplySettings(_settings, isStartup: true);
    }

    private async void Window_Opened(object? sender, EventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_initialPath))
        {
            await OpenPathAsync(_initialPath);
        }

        if (_settings.AutoCheckUpdatesOnStartup && !string.IsNullOrWhiteSpace(_settings.UpdateGitHubRepo))
        {
            _ = CheckUpdatesInBackgroundAsync(_settings.UpdateGitHubRepo);
        }
    }

    private void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        _organizerWindow?.Close();
        _animTimer.Stop();
        _loadCts?.Cancel();
        _exifCts?.Cancel();
        _imageCache.Dispose();
        _thumbCache.Dispose();
    }

    private void ApplySettings(AppSettings settings, bool isStartup)
    {
        bool rawModeChanged = !isStartup && _settings.PreferFastRawPreview != settings.PreferFastRawPreview;
        _settings = settings;
        ImageDecoderService.PreferFastRawEmbeddedPreview = settings.PreferFastRawPreview;
        if (rawModeChanged)
            _imageCache.Clear();
        App.ApplyTheme(settings.Theme);
        _imageCache.Configure(settings.CacheMemoryLimitMB, settings.PrefetchCount);

        if (isStartup)
        {
            _showFilmstrip = settings.ShowFilmstripOnStart;
            BtnToggleFilmstrip.IsChecked = _showFilmstrip;
            RootGrid.RowDefinitions[3].Height = _showFilmstrip ? new GridLength(106) : new GridLength(0);
        }

        if (_currentDecoded is not null)
        {
            UpdateSpeedBadgeVisibility();
            if (_isFitMode) FitImageToViewport();
            else UpdateBitmapScalingMode(isInteracting: false);
        }
        else
        {
            SpeedBadge.IsVisible = false;
        }

        UpdateHelpText();
    }

    private void UpdateHelpText()
    {
        string G(string id) => _settings.Shortcuts.TryGetValue(id, out var v)
            ? AppSettings.FormatGestureForDisplay(v)
            : "없음";

        TxtHelpShortcuts.Text =
            $"• 다음 / 이전 사진:  {G(ShortcutActions.NextImage)} / {G(ShortcutActions.PrevImage)}  (또는 Space / Backspace)\n" +
            $"• 처음 / 마지막 사진:  {G(ShortcutActions.FirstImage)} / {G(ShortcutActions.LastImage)}\n" +
            $"• 확대 / 축소:  마우스 휠 (Shift+휠: 반대 동작)  또는  {G(ShortcutActions.ZoomIn)} / {G(ShortcutActions.ZoomOut)}\n" +
            $"• 창 맞춤 / 100% 원본:  {G(ShortcutActions.FitToWindow)} (또는 0) / {G(ShortcutActions.ActualSize)}  (더블클릭 토글)\n" +
            $"• 회전 / 반전:  {G(ShortcutActions.RotateRight)} (시계) / {G(ShortcutActions.RotateLeft)} (반시계)  /  {G(ShortcutActions.FlipHorizontal)} (좌우) / {G(ShortcutActions.FlipVertical)} (상하)\n" +
            $"• 그리드 / 필름스트립 / EXIF 정보:  {G(ShortcutActions.ToggleGrid)} / {G(ShortcutActions.ToggleFilmstrip)} / {G(ShortcutActions.ToggleExif)}\n" +
            $"• 전체화면 전환:  {G(ShortcutActions.ToggleFullscreen)} (또는 Enter, Esc로 종료)\n" +
            $"• 사진 편집 / 리사이즈 탭 바로 열기:  {G(ShortcutActions.EditImage)} / {G(ShortcutActions.ResizeImage)}\n" +
            $"• 스마트 사진 정리 창 열기:  {G(ShortcutActions.OpenOrganizer)}\n" +
            $"• 휴지통 삭제 / 이동 / 직전 폴더 즉시 이동 / 복사:  {G(ShortcutActions.DeleteFile)} / {G(ShortcutActions.MoveFile)} / {G(ShortcutActions.QuickMoveFile)} / {G(ShortcutActions.CopyFile)}\n" +
            $"• 이름 변경 / 경로 복사 / 파일 관리자 열기:  {G(ShortcutActions.RenameFile)} / {G(ShortcutActions.CopyPath)} / {G(ShortcutActions.RevealExplorer)}\n" +
            $"• 사진 열기 / 설정 / 도움말:  {G(ShortcutActions.OpenFile)} / {G(ShortcutActions.OpenSettings)} / F1\n" +
            $"• 사진 정리 선별 단축키:  {G(ShortcutActions.OrgPrevPhoto)} / {G(ShortcutActions.OrgNextPhoto)} · {G(ShortcutActions.OrgPick)}(채택) / {G(ShortcutActions.OrgReject)}(제외) / {G(ShortcutActions.OrgUnflag)}(보류) · {G(ShortcutActions.OrgToggleZoom)}(확대)  ('⚙ 설정 → 단축키'에서 변경 가능)";
    }

    private async Task CheckUpdatesInBackgroundAsync(string repo)
    {
        try
        {
            await Task.Delay(2000).ConfigureAwait(false);
            var result = await UpdateService.CheckForUpdatesAsync(repo).ConfigureAwait(false);
            if (result.IsUpdateAvailable)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _availableUpdate = result;
                    TxtBannerUpdate.Text = $"🚀 FlashView {result.LatestTag} 새 버전이 출시되었습니다! (현재 v{result.CurrentVersion})";
                    BtnBannerInstall.IsEnabled = !string.IsNullOrWhiteSpace(result.DownloadUrl);
                    UpdateBanner.IsVisible = true;
                });
            }
        }
        catch { }
    }

    #region Opening & Folder Scanning

    public async Task OpenPathAsync(string path)
    {
        if (Directory.Exists(path))
            await LoadFolderAsync(path, targetFile: null);
        else if (File.Exists(path))
        {
            string? folder = Path.GetDirectoryName(path);
            if (folder is not null)
                await LoadFolderAsync(folder, targetFile: path);
        }
    }

    private async Task LoadFolderAsync(string folderPath, string? targetFile)
    {
        _loadCts?.Cancel();
        _animTimer.Stop();
        _imageCache.Clear();
        _thumbCache.Clear();

        var scanned = await Task.Run(() => FolderScannerService.ScanFolder(folderPath));

        _suppressSelectionChanged = true;
        _entries.Clear();
        foreach (var item in scanned)
            _entries.Add(item);
        _suppressSelectionChanged = false;

        if (_entries.Count == 0)
        {
            _currentIndex = -1;
            _currentDecoded = null;
            MainImage.Source = null;
            WelcomePanel.IsVisible = true;
            BtnPrevOverlay.IsVisible = false;
            BtnNextOverlay.IsVisible = false;
            SpeedBadge.IsVisible = false;
            TxtFileName.Text = "지원하는 이미지가 없습니다";
            TxtIndex.Text = "0 / 0";
            RebuildGridRows();
            return;
        }

        WelcomePanel.IsVisible = false;
        BtnPrevOverlay.IsVisible = _entries.Count > 1;
        BtnNextOverlay.IsVisible = _entries.Count > 1;

        int startIdx = 0;
        if (targetFile is not null)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (string.Equals(_entries[i].FullPath, targetFile, StringComparison.OrdinalIgnoreCase))
                {
                    startIdx = i;
                    break;
                }
            }
        }

        if (_showGrid) RebuildGridRows();
        await ShowImageAtAsync(startIdx);
    }

    #endregion

    #region Core Image Display & Prefetching

    private async Task ShowImageAtAsync(int index)
    {
        if (index < 0 || index >= _entries.Count) return;

        int prevIndex = _currentIndex;
        if (prevIndex >= 0 && prevIndex < _entries.Count)
            _entries[prevIndex].IsSelected = false;

        _lastDirection = index >= prevIndex ? 1 : -1;
        _currentIndex = index;
        var entry = _entries[index];
        entry.IsSelected = true;

        _suppressSelectionChanged = true;
        FilmstripList.SelectedIndex = index;
        _suppressSelectionChanged = false;

        Dispatcher.UIThread.Post(() =>
        {
            if (_currentIndex == index && _showFilmstrip && !_isFullscreen)
                FilmstripList.ScrollIntoView(entry);
        }, DispatcherPriority.Background);

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        _animTimer.Stop();

        var sw = Stopwatch.StartNew();
        bool wasCached = _imageCache.TryGetCached(entry.FullPath, out _);

        TxtFileName.Text = entry.FileName;
        Title = $"{entry.FileName} — FlashView";
        TxtIndex.Text = $"{index + 1} / {_entries.Count}";
        TxtFileSize.Text = ExifService.FormatFileSize(entry.FileSize);

        // Thumbnail-First: show existing filmstrip thumbnail instantly (0ms) while full image decodes
        if (!wasCached && entry.Thumbnail is not null)
        {
            _rotationAngle = 0;
            _flipH = false;
            _flipV = false;
            _isFitMode = true;
            var thumb = entry.Thumbnail;
            MainImage.Width = thumb.PixelSize.Width;
            MainImage.Height = thumb.PixelSize.Height;
            MainImage.Source = thumb;
            FitImageToViewportForSize(thumb.PixelSize.Width, thumb.PixelSize.Height);
            UpdateBitmapScalingMode(isInteracting: true);
        }

        if (!wasCached)
            _thumbCache.BeginMainDecode();

        try
        {
            var decoded = await _imageCache.GetOrDecodeAsync(entry.FullPath, ct);
            if (ct.IsCancellationRequested) return;

            sw.Stop();
            _currentDecoded = decoded;

            _rotationAngle = 0;
            _flipH = false;
            _flipV = false;
            _isFitMode = true;

            MainImage.Width = decoded.PixelWidth;
            MainImage.Height = decoded.PixelHeight;
            MainImage.Source = decoded.Image;
            FitImageToViewport(isTransition: !wasCached);

            TxtDimensions.Text = $"{decoded.PixelWidth} × {decoded.PixelHeight}";
            TxtDecoder.Text = decoded.DecoderUsed;
            UpdateSpeedBadgeVisibility();
            TxtSpeedBadge.Text = wasCached
                ? $"캐시 {sw.Elapsed.TotalMilliseconds:F1} ms ⚡"
                : $"{decoded.DecodeTimeMs:F1} ms ⚡";

            if (decoded.IsAnimated && decoded.AnimationFrames is { Count: > 1 })
            {
                _animFrameIndex = 0;
                _animTimer.Interval = TimeSpan.FromMilliseconds(decoded.AnimationFrames[0].DelayMs);
                _animTimer.Start();
            }

            _imageCache.PrefetchAround(_entries, index, _lastDirection);

            if (_showExif)
                _ = LoadExifAsync(entry, decoded);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            MainImage.Source = null;
            ShowToast($"로드 실패: {ex.Message}");
        }
        finally
        {
            if (!wasCached)
                _thumbCache.EndMainDecode();
        }
    }

    private void AnimTimer_Tick(object? sender, EventArgs e)
    {
        var frames = _currentDecoded?.AnimationFrames;
        if (frames is null || frames.Count <= 1)
        {
            _animTimer.Stop();
            return;
        }

        _animFrameIndex = (_animFrameIndex + 1) % frames.Count;
        var frame = frames[_animFrameIndex];
        MainImage.Source = frame.Image;
        _animTimer.Interval = TimeSpan.FromMilliseconds(frame.DelayMs);
    }

    private async Task LoadExifAsync(ImageEntry entry, DecodedImage? decoded)
    {
        _exifCts?.Cancel();
        _exifCts?.Dispose();
        var cts = new CancellationTokenSource();
        _exifCts = cts;

        try
        {
            var info = await ExifService.ExtractAsync(entry, decoded, cts.Token);
            if (cts.Token.IsCancellationRequested) return;

            ExifBasicList.ItemsSource = info.BasicRows;
            ExifCameraList.ItemsSource = info.CameraRows;
            ExifExtraList.ItemsSource = info.ExtraRows;
            HdrCamera.IsVisible = info.CameraRows.Count > 0;
            HdrExtra.IsVisible = info.ExtraRows.Count > 0;
        }
        catch (OperationCanceledException) { }
    }

    #endregion

    #region GPU Zoom, Pan, Rotate & Flip (Exact Pixel-Centering Math)

    private void FitImageToViewportForSize(int imgW, int imgH)
    {
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (vw <= 1 || vh <= 1 || imgW <= 0 || imgH <= 0) return;

        double fitScale = Math.Min(vw / imgW, vh / imgH);
        double zoom = _settings.UpscaleSmallImagesInFit ? fitScale : Math.Min(1.0, fitScale);
        if (zoom <= 0) zoom = 1.0;

        double cx = imgW / 2.0;
        double cy = imgH / 2.0;
        double panX = (vw / 2.0) - (cx * zoom);
        double panY = (vh / 2.0) - (cy * zoom);

        var m = Matrix.CreateScale(zoom, zoom) * Matrix.CreateTranslation(panX, panY);
        MainImage.RenderTransform = new MatrixTransform(m);
    }

    private void FitImageToViewport(bool isTransition = false)
    {
        if (_currentDecoded is null) return;
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (vw <= 1 || vh <= 1) return;

        bool swapped = _rotationAngle is 90 or 270;
        double imgW = swapped ? _currentDecoded.PixelHeight : _currentDecoded.PixelWidth;
        double imgH = swapped ? _currentDecoded.PixelWidth : _currentDecoded.PixelHeight;

        double fitScale = Math.Min(vw / imgW, vh / imgH);
        _zoom = _settings.UpscaleSmallImagesInFit ? fitScale : Math.Min(1.0, fitScale);
        if (_zoom <= 0) _zoom = 1.0;

        _isFitMode = true;
        CenterImage();
        ApplyTransforms(isInteracting: isTransition);
    }

    private void CenterImage()
    {
        if (_currentDecoded is null) return;
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        double cx = _currentDecoded.PixelWidth / 2.0;
        double cy = _currentDecoded.PixelHeight / 2.0;
        _panX = (vw / 2.0) - (cx * _zoom);
        _panY = (vh / 2.0) - (cy * _zoom);
    }

    private void ClampOrCenterPan()
    {
        if (_currentDecoded is null) return;
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (vw <= 1 || vh <= 1) return;

        bool swapped = _rotationAngle is 90 or 270;
        double dispW = (swapped ? _currentDecoded.PixelHeight : _currentDecoded.PixelWidth) * _zoom;
        double dispH = (swapped ? _currentDecoded.PixelWidth : _currentDecoded.PixelHeight) * _zoom;

        double cx = _currentDecoded.PixelWidth / 2.0;
        double cy = _currentDecoded.PixelHeight / 2.0;

        if (dispW <= vw)
            _panX = (vw / 2.0) - (cx * _zoom);
        else
        {
            double screenCx = Math.Clamp((cx * _zoom) + _panX, vw - (dispW / 2.0), dispW / 2.0);
            _panX = screenCx - (cx * _zoom);
        }

        if (dispH <= vh)
            _panY = (vh / 2.0) - (cy * _zoom);
        else
        {
            double screenCy = Math.Clamp((cy * _zoom) + _panY, vh - (dispH / 2.0), dispH / 2.0);
            _panY = screenCy - (cy * _zoom);
        }
    }

    private void ApplyTransforms(bool isInteracting)
    {
        if (_currentDecoded is null) return;

        double cx = _currentDecoded.PixelWidth / 2.0;
        double cy = _currentDecoded.PixelHeight / 2.0;

        // Matrix: translate(-cx,-cy) -> flip -> rotate -> translate(cx,cy) -> scale(zoom) -> translate(panX,panY)
        var m = Matrix.CreateTranslation(-cx, -cy)
                * Matrix.CreateScale(_flipH ? -1 : 1, _flipV ? -1 : 1)
                * Matrix.CreateRotation(_rotationAngle * Math.PI / 180.0)
                * Matrix.CreateTranslation(cx, cy)
                * Matrix.CreateScale(_zoom, _zoom)
                * Matrix.CreateTranslation(_panX, _panY);

        MainImage.RenderTransform = new MatrixTransform(m);
        TxtZoom.Text = $"{Math.Round(_zoom * 100)}%";
        UpdateBitmapScalingMode(isInteracting);
    }

    private void UpdateBitmapScalingMode(bool isInteracting)
    {
        if (_settings.RenderQuality == RenderQualityMode.AlwaysFast)
        {
            RenderOptions.SetBitmapInterpolationMode(MainImage, BitmapInterpolationMode.LowQuality);
            return;
        }
        if (_settings.RenderQuality == RenderQualityMode.AlwaysHigh)
        {
            var highMode = _zoom >= 4.0 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
            RenderOptions.SetBitmapInterpolationMode(MainImage, highMode);
            return;
        }

        if (isInteracting)
        {
            RenderOptions.SetBitmapInterpolationMode(MainImage, BitmapInterpolationMode.LowQuality);
            _qualityTimer.Stop();
            _qualityTimer.Start();
        }
        else
        {
            var mode = _zoom >= 4.0 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
            RenderOptions.SetBitmapInterpolationMode(MainImage, mode);
        }
    }

    private void ZoomAtPoint(double factor, Point viewportPoint)
    {
        if (_currentDecoded is null) return;

        double oldZoom = _zoom;
        double newZoom = Math.Clamp(oldZoom * factor, 0.05, 20.0);
        if (Math.Abs(newZoom - oldZoom) < 0.0001) return;

        double ratio = newZoom / oldZoom;
        _panX = viewportPoint.X - (viewportPoint.X - _panX) * ratio;
        _panY = viewportPoint.Y - (viewportPoint.Y - _panY) * ratio;
        _zoom = newZoom;
        _isFitMode = false;

        ClampOrCenterPan();
        ApplyTransforms(isInteracting: true);
    }

    private void SetActualSize(Point? anchor = null)
    {
        if (_currentDecoded is null) return;
        _isFitMode = false;
        if (anchor.HasValue)
            ZoomAtPoint(1.0 / _zoom, anchor.Value);
        else
        {
            _zoom = 1.0;
            CenterImage();
            ApplyTransforms(isInteracting: false);
        }
        ShowToast("100% 원본 크기");
    }

    private void RotateBy(int deltaDegrees)
    {
        if (_currentDecoded is null) return;
        _rotationAngle = (_rotationAngle + deltaDegrees + 360) % 360;
        if (_isFitMode) FitImageToViewport();
        else { ClampOrCenterPan(); ApplyTransforms(isInteracting: false); }
        ShowToast($"{_rotationAngle}° 회전");
    }

    #endregion

    #region Pointer & Keyboard Handlers

    private void UpdateSpeedBadgeVisibility()
    {
        if (SpeedBadge is null) return;
        double totalW = ToolbarGrid?.Bounds.Width ?? 1360;
        SpeedBadge.IsVisible = _settings.ShowSpeedBadge && _currentDecoded is not null && (totalW <= 0 || totalW >= 760);
    }

    private void Toolbar_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (ToolbarGrid is null || LeftToolbarPanel is null || RightToolbarPanel is null || CenterTitleHost is null)
            return;

        double totalW = ToolbarGrid.Bounds.Width;
        if (totalW > 0)
        {
            bool showFullLabels = totalW >= 1020;
            bool showOpenLabel = totalW >= 740;

            if (LblOrganizer is not null) LblOrganizer.IsVisible = showFullLabels;
            if (LblEdit is not null) LblEdit.IsVisible = showFullLabels;
            if (LblMove is not null) LblMove.IsVisible = showFullLabels;
            if (LblDelete is not null) LblDelete.IsVisible = showFullLabels;
            if (LblGrid is not null) LblGrid.IsVisible = showFullLabels;
            if (LblFilmstrip is not null) LblFilmstrip.IsVisible = showFullLabels;
            if (LblExif is not null) LblExif.IsVisible = showFullLabels;
            if (LblOpen is not null) LblOpen.IsVisible = showOpenLabel;
            UpdateSpeedBadgeVisibility();
        }

        double leftW = LeftToolbarPanel.Bounds.Width;
        double rightW = RightToolbarPanel.Bounds.Width;
        double gapW = Math.Max(0, totalW - leftW - rightW - 16);
        double diff = rightW - leftW;
        const double minTitleRoom = 120.0;

        if (diff > 0.5)
        {
            double padLeft = Math.Clamp(diff, 0, Math.Max(0, gapW - minTitleRoom));
            CenterTitleHost.Padding = new Thickness(padLeft, 0, 0, 0);
        }
        else if (diff < -0.5)
        {
            double padRight = Math.Clamp(-diff, 0, Math.Max(0, gapW - minTitleRoom));
            CenterTitleHost.Padding = new Thickness(0, 0, padRight, 0);
        }
        else
        {
            CenterTitleHost.Padding = default;
        }
    }

    private void Viewport_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_isFitMode && _currentDecoded is not null)
            FitImageToViewport();
    }

    private void Viewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_currentDecoded is null) return;

        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool navigateMode = (_settings.MouseWheelMode == MouseWheelMode.Navigate) ^ shift;

        if (navigateMode)
        {
            if (e.Delta.Y > 0) _ = NavigateAsync(-1);
            else _ = NavigateAsync(1);
            e.Handled = true;
            return;
        }

        double factor = e.Delta.Y > 0 ? 1.18 : (1.0 / 1.18);
        ZoomAtPoint(factor, e.GetPosition(ViewportGrid));
        e.Handled = true;
    }

    private void Viewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_currentDecoded is null) return;
        var props = e.GetCurrentPoint(ViewportGrid).Properties;

        if (props.IsMiddleButtonPressed)
        {
            FitImageToViewport();
            ShowToast("창에 맞춤");
            return;
        }
        if (props.IsXButton1Pressed) { _ = NavigateAsync(-1); return; }
        if (props.IsXButton2Pressed) { _ = NavigateAsync(1); return; }

        if (props.IsLeftButtonPressed)
        {
            _isDragging = true;
            _dragStartPoint = e.GetPosition(ViewportGrid);
            _dragStartPanX = _panX;
            _dragStartPanY = _panY;
            e.Pointer.Capture(ViewportGrid);
            ViewportGrid.Cursor = new Cursor(StandardCursorType.SizeAll);
        }
    }

    private void Viewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_isDragging)
        {
            var pos = e.GetPosition(ViewportGrid);
            _panX = _dragStartPanX + (pos.X - _dragStartPoint.X);
            _panY = _dragStartPanY + (pos.Y - _dragStartPoint.Y);
            _isFitMode = false;
            ClampOrCenterPan();
            ApplyTransforms(isInteracting: true);
        }
    }

    private void Viewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            e.Pointer.Capture(null);
            ViewportGrid.Cursor = Cursor.Default;
            UpdateBitmapScalingMode(isInteracting: false);
        }
    }

    private void Viewport_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_currentDecoded is null) return;
        if (_isFitMode)
            SetActualSize(e.GetPosition(ViewportGrid));
        else
        {
            FitImageToViewport();
            ShowToast("창에 맞춤");
        }
    }

    private void ViewportContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        bool hasImg = _currentDecoded is not null && _currentIndex >= 0 && _currentIndex < _entries.Count;
        CtxFit.IsEnabled = hasImg;
        CtxActualSize.IsEnabled = hasImg;
        CtxRotateRight.IsEnabled = hasImg;
        CtxRotateLeft.IsEnabled = hasImg;
        CtxFlipH.IsEnabled = hasImg;
        CtxFlipV.IsEnabled = hasImg;
        CtxCopyPath.IsEnabled = hasImg;
        CtxEdit.IsEnabled = hasImg;
        CtxResize.IsEnabled = hasImg;
        CtxBatchResize.IsEnabled = hasImg && _entries.Count > 1;
        CtxSaveAs.IsEnabled = hasImg;
        CtxSetWallpaper.IsEnabled = hasImg;
        CtxMove.IsEnabled = hasImg;
        CtxQuickMove.IsEnabled = hasImg && !string.IsNullOrEmpty(_lastDestinationFolder);
        CtxQuickMove.Header = !string.IsNullOrEmpty(_lastDestinationFolder)
            ? $"'{Path.GetFileName(_lastDestinationFolder)}' 폴더로 즉시 이동"
            : "직전 폴더로 즉시 이동";
        CtxCopyFile.IsEnabled = hasImg;
        CtxRename.IsEnabled = hasImg;
        CtxDelete.IsEnabled = hasImg;
        CtxRevealExplorer.IsEnabled = hasImg;
    }

    private async void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // Do not intercept typing when inline dialogs are open
        if (RenameOverlay.IsVisible || DeleteConfirmOverlay.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                RenameOverlay.IsVisible = false;
                DeleteConfirmOverlay.IsVisible = false;
                e.Handled = true;
            }
            return;
        }

        var key = e.Key;
        var mods = e.KeyModifiers;

        if (HelpOverlay.IsVisible)
        {
            if (key is Key.Escape or Key.F1)
            {
                HelpOverlay.IsVisible = false;
                e.Handled = true;
            }
            return;
        }

        if (key == Key.Escape && mods == KeyModifiers.None)
        {
            if (_showGrid) ToggleGridView();
            else if (_isFullscreen) ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if ((key == Key.F1 || key == Key.OemQuestion) && mods == KeyModifiers.None)
        {
            HelpOverlay.IsVisible = true;
            e.Handled = true;
            return;
        }

        if (_settings.Matches(ShortcutActions.OpenSettings, key, mods)) { await OpenSettingsDialogAsync(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.OpenOrganizer, key, mods)) { OpenOrganizerWindow(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.EditImage, key, mods)) { await OpenEditDialogAsync(startOnResizeTab: false); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.ResizeImage, key, mods)) { await OpenEditDialogAsync(startOnResizeTab: true); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.OpenFile, key, mods)) { await OpenFileDialogAsync(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.CopyPath, key, mods)) { await CopyCurrentPathAsync(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.RevealExplorer, key, mods)) { RevealInExplorer(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.QuickMoveFile, key, mods)) { await MoveOrCopyCurrentAsync(isCopy: false, useLastFolder: true); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.MoveFile, key, mods)) { await MoveOrCopyCurrentAsync(isCopy: false, useLastFolder: false); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.CopyFile, key, mods)) { await MoveOrCopyCurrentAsync(isCopy: true, useLastFolder: false); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.DeleteFile, key, mods)) { await RequestDeleteCurrentAsync(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.RenameFile, key, mods)) { OpenRenameOverlay(); e.Handled = true; return; }

        if (_settings.Matches(ShortcutActions.NextImage, key, mods) || (mods == KeyModifiers.None && key is Key.Space or Key.PageDown))
        {
            if (!_showGrid) { await NavigateAsync(1); e.Handled = true; }
            return;
        }
        if (_settings.Matches(ShortcutActions.PrevImage, key, mods) || (mods == KeyModifiers.None && key is Key.Back or Key.PageUp))
        {
            if (!_showGrid) { await NavigateAsync(-1); e.Handled = true; }
            return;
        }
        if (_settings.Matches(ShortcutActions.FirstImage, key, mods)) { if (_entries.Count > 0) { await ShowImageAtAsync(0); e.Handled = true; } return; }
        if (_settings.Matches(ShortcutActions.LastImage, key, mods)) { if (_entries.Count > 0) { await ShowImageAtAsync(_entries.Count - 1); e.Handled = true; } return; }

        if (_settings.Matches(ShortcutActions.ZoomIn, key, mods))
        {
            ZoomAtPoint(1.25, new Point(ViewportGrid.Bounds.Width / 2, ViewportGrid.Bounds.Height / 2));
            e.Handled = true;
            return;
        }
        if (_settings.Matches(ShortcutActions.ZoomOut, key, mods))
        {
            ZoomAtPoint(1.0 / 1.25, new Point(ViewportGrid.Bounds.Width / 2, ViewportGrid.Bounds.Height / 2));
            e.Handled = true;
            return;
        }
        if (_settings.Matches(ShortcutActions.FitToWindow, key, mods) || (mods == KeyModifiers.None && key is Key.D0 or Key.NumPad0))
        {
            FitImageToViewport();
            ShowToast("창에 맞춤");
            e.Handled = true;
            return;
        }
        if (_settings.Matches(ShortcutActions.ActualSize, key, mods)) { SetActualSize(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.RotateRight, key, mods)) { RotateBy(90); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.RotateLeft, key, mods)) { RotateBy(-90); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.FlipHorizontal, key, mods)) { _flipH = !_flipH; ApplyTransforms(false); ShowToast("좌우 반전"); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.FlipVertical, key, mods)) { _flipV = !_flipV; ApplyTransforms(false); ShowToast("상하 반전"); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.ToggleGrid, key, mods)) { ToggleGridView(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.ToggleFilmstrip, key, mods)) { ToggleFilmstrip(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.ToggleExif, key, mods)) { ToggleExifPanel(); e.Handled = true; return; }
        if (_settings.Matches(ShortcutActions.ToggleFullscreen, key, mods) || (mods == KeyModifiers.None && key == Key.Enter))
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    }

    private async Task NavigateAsync(int delta)
    {
        if (_entries.Count == 0) return;
        int next = _currentIndex + delta;
        if (next < 0)
        {
            if (!_settings.LoopNavigation) { ShowToast("첫 번째 사진입니다"); return; }
            next = _entries.Count - 1;
        }
        else if (next >= _entries.Count)
        {
            if (!_settings.LoopNavigation) { ShowToast("마지막 사진입니다"); return; }
            next = 0;
        }
        await ShowImageAtAsync(next);
    }

    #endregion

    #region Filmstrip, Grid, EXIF & Fullscreen

    private void ThumbnailItem_Attached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control ctrl && ctrl.DataContext is ImageEntry entry && entry.Thumbnail is null)
        {
            _thumbCache.RequestThumbnail(entry, (item, bmp) =>
            {
                Dispatcher.UIThread.Post(() => item.Thumbnail = bmp, DispatcherPriority.Background);
            });
        }
    }

    private async void FilmstripList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChanged) return;
        if (FilmstripList.SelectedIndex >= 0 && FilmstripList.SelectedIndex != _currentIndex)
            await ShowImageAtAsync(FilmstripList.SelectedIndex);
    }

    private void ToggleFilmstrip()
    {
        _showFilmstrip = !_showFilmstrip;
        BtnToggleFilmstrip.IsChecked = _showFilmstrip;
        RootGrid.RowDefinitions[3].Height = _showFilmstrip && !_isFullscreen ? new GridLength(106) : new GridLength(0);
    }

    private void ToggleGridView()
    {
        _showGrid = !_showGrid;
        BtnToggleGrid.IsChecked = _showGrid;
        GridViewOverlay.IsVisible = _showGrid;
        if (_showGrid) RebuildGridRows();
    }

    private void GridViewOverlay_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_showGrid) RebuildGridRows();
    }

    private void RebuildGridRows()
    {
        if (_entries.Count == 0)
        {
            GridRowsList.ItemsSource = null;
            return;
        }

        double availableWidth = Math.Max(188, GridViewOverlay.Bounds.Width - 48);
        int cols = Math.Max(1, (int)(availableWidth / 188));

        var rows = new List<ImageEntry[]>(_entries.Count / cols + 1);
        for (int i = 0; i < _entries.Count; i += cols)
        {
            int count = Math.Min(cols, _entries.Count - i);
            var row = new ImageEntry[count];
            for (int j = 0; j < count; j++) row[j] = _entries[i + j];
            rows.Add(row);
        }

        GridRowsList.ItemsSource = rows;
    }

    private async void GridItem_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control ctrl && ctrl.DataContext is ImageEntry entry)
        {
            int idx = _entries.IndexOf(entry);
            if (idx >= 0)
            {
                ToggleGridView();
                await ShowImageAtAsync(idx);
            }
        }
    }

    private void ToggleExifPanel()
    {
        _showExif = !_showExif;
        BtnToggleExif.IsChecked = _showExif;
        ContentGrid.ColumnDefinitions[1].Width = _showExif ? new GridLength(300) : new GridLength(0);

        if (_showExif && _currentIndex >= 0 && _currentIndex < _entries.Count)
            _ = LoadExifAsync(_entries[_currentIndex], _currentDecoded);
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            WindowState = WindowState.FullScreen;
            RootGrid.RowDefinitions[0].Height = new GridLength(0);
            RootGrid.RowDefinitions[3].Height = new GridLength(0);
            RootGrid.RowDefinitions[4].Height = new GridLength(0);
            _isFullscreen = true;
            ShowToast("전체화면 (Esc / F11 종료)");
        }
        else
        {
            WindowState = _prevWindowState;
            RootGrid.RowDefinitions[0].Height = new GridLength(46);
            RootGrid.RowDefinitions[3].Height = _showFilmstrip ? new GridLength(106) : new GridLength(0);
            RootGrid.RowDefinitions[4].Height = new GridLength(28);
            _isFullscreen = false;
        }
    }

    #endregion

    #region File Operations & Dialogs (Cross-Platform StorageProvider)

    private async Task RequestDeleteCurrentAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        if (_settings.ConfirmBeforeDelete)
        {
            TxtDeleteConfirmMsg.Text = $"'{_entries[_currentIndex].FileName}' 파일을 휴지통으로 이동할까요?";
            DeleteConfirmOverlay.IsVisible = true;
            return;
        }
        await ExecuteDeleteCurrentAsync();
    }

    private async Task ExecuteDeleteCurrentAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        var entry = _entries[_currentIndex];

        try
        {
            _animTimer.Stop();
            _imageCache.Invalidate(entry.FullPath);
            _thumbCache.Invalidate(entry.FullPath);
            FileOperationService.DeleteToRecycleBin(entry.FullPath);

            int removedIndex = _currentIndex;
            _suppressSelectionChanged = true;
            _entries.RemoveAt(removedIndex);
            _suppressSelectionChanged = false;

            ShowToast($"휴지통으로 이동됨: {entry.FileName}");

            if (_entries.Count == 0)
            {
                _currentIndex = -1;
                _currentDecoded = null;
                MainImage.Source = null;
                WelcomePanel.IsVisible = true;
                TxtFileName.Text = "폴더가 비어 있습니다";
                TxtIndex.Text = "0 / 0";
            }
            else
            {
                _currentIndex = -1;
                await ShowImageAtAsync(Math.Min(removedIndex, _entries.Count - 1));
            }
            if (_showGrid) RebuildGridRows();
        }
        catch (Exception ex)
        {
            ShowToast($"삭제 실패: {ex.Message}");
        }
    }

    private async Task MoveOrCopyCurrentAsync(bool isCopy, bool useLastFolder)
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        var entry = _entries[_currentIndex];

        string? targetFolder = useLastFolder ? _lastDestinationFolder : null;
        if (string.IsNullOrWhiteSpace(targetFolder) || !Directory.Exists(targetFolder))
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = isCopy ? "사진을 복사할 폴더 선택" : "사진을 이동할 폴더 선택",
                AllowMultiple = false
            });
            if (folders.Count == 0) return;
            targetFolder = folders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(targetFolder)) return;
        }

        _lastDestinationFolder = targetFolder;
        TxtLastMoveFolder.Text = $"빠른 이동 대상: {Path.GetFileName(targetFolder)} (Shift+M)";

        try
        {
            if (isCopy)
            {
                FileOperationService.CopyFile(entry.FullPath, targetFolder);
                ShowToast($"복사 완료 → {Path.GetFileName(targetFolder)}");
            }
            else
            {
                _animTimer.Stop();
                _imageCache.Invalidate(entry.FullPath);
                _thumbCache.Invalidate(entry.FullPath);
                FileOperationService.MoveFile(entry.FullPath, targetFolder);

                int removedIndex = _currentIndex;
                _suppressSelectionChanged = true;
                _entries.RemoveAt(removedIndex);
                _suppressSelectionChanged = false;

                ShowToast($"이동 완료 → {Path.GetFileName(targetFolder)}");

                if (_entries.Count == 0)
                {
                    _currentIndex = -1;
                    _currentDecoded = null;
                    MainImage.Source = null;
                    WelcomePanel.IsVisible = true;
                    TxtFileName.Text = "폴더가 비어 있습니다";
                    TxtIndex.Text = "0 / 0";
                }
                else
                {
                    _currentIndex = -1;
                    await ShowImageAtAsync(Math.Min(removedIndex, _entries.Count - 1));
                }
                if (_showGrid) RebuildGridRows();
            }
        }
        catch (Exception ex)
        {
            ShowToast($"작업 실패: {ex.Message}");
        }
    }

    private void OpenRenameOverlay()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        TxtRenameInput.Text = _entries[_currentIndex].FileName;
        RenameOverlay.IsVisible = true;
        TxtRenameInput.Focus();
        TxtRenameInput.SelectAll();
    }

    private async Task ConfirmRenameAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        var entry = _entries[_currentIndex];
        string newName = (TxtRenameInput.Text ?? "").Trim();
        RenameOverlay.IsVisible = false;

        if (string.IsNullOrWhiteSpace(newName) || newName == entry.FileName) return;

        try
        {
            _imageCache.Invalidate(entry.FullPath);
            _thumbCache.Invalidate(entry.FullPath);
            string newPath = FileOperationService.RenameFile(entry.FullPath, newName);
            var updated = new ImageEntry(new FileInfo(newPath));

            _suppressSelectionChanged = true;
            _entries[_currentIndex] = updated;
            _suppressSelectionChanged = false;

            await ShowImageAtAsync(_currentIndex);
            ShowToast($"이름 변경됨: {updated.FileName}");
        }
        catch (Exception ex)
        {
            ShowToast($"이름 변경 실패: {ex.Message}");
        }
    }

    private async Task CopyCurrentPathAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(_entries[_currentIndex].FullPath);
            ShowToast("파일 경로를 복사했습니다");
        }
    }

    private void RevealInExplorer()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        FileOperationService.RevealInFileManager(_entries[_currentIndex].FullPath);
    }

    private async Task OpenFileDialogAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
            string? currentDir = (_currentIndex >= 0 && _currentIndex < _entries.Count)
                ? Path.GetDirectoryName(_entries[_currentIndex].FullPath)
                : null;

            var hybrid = WindowsHybridOpenDialog.Show(hwnd, currentDir);
            if (hybrid is null) return;

            if (hybrid.FilePaths.Count == 1)
            {
                await OpenPathAsync(hybrid.FilePaths[0]);
            }
            else if (hybrid.FilePaths.Count > 1)
            {
                var sorted = hybrid.FilePaths
                    .OrderBy(p => Path.GetFileName(p), NaturalSortComparer.Instance)
                    .ToList();
                await OpenVirtualGroupInViewerAsync(sorted, sorted[0]);
                ShowToast($"선택한 사진 {sorted.Count}장 열기");
            }
            else if (!string.IsNullOrWhiteSpace(hybrid.FolderPath))
            {
                await OpenPathAsync(hybrid.FolderPath);
            }
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "사진 열기 (여러 장 선택 시 선택한 사진만 모아 보기)",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("모든 지원 이미지")
                {
                    Patterns = FolderScannerService.SupportedExtensions.Select(e => "*" + e).ToArray()
                },
                FilePickerFileTypes.All
            ]
        });

        var selectedPaths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(p => p!)
            .ToList();

        if (selectedPaths.Count == 1)
        {
            await OpenPathAsync(selectedPaths[0]);
        }
        else if (selectedPaths.Count > 1)
        {
            var sorted = selectedPaths
                .OrderBy(p => Path.GetFileName(p), NaturalSortComparer.Instance)
                .ToList();
            await OpenVirtualGroupInViewerAsync(sorted, sorted[0]);
            ShowToast($"선택한 사진 {sorted.Count}장 열기");
        }
    }

    private async Task SaveAsAsync()
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        var entry = _entries[_currentIndex];

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "다른 이름으로 저장",
            SuggestedFileName = entry.FileName,
            FileTypeChoices =
            [
                new FilePickerFileType("PNG 이미지") { Patterns = ["*.png"] },
                new FilePickerFileType("JPEG 이미지") { Patterns = ["*.jpg", "*.jpeg"] },
                new FilePickerFileType("WebP 이미지") { Patterns = ["*.webp"] },
                FilePickerFileTypes.All
            ]
        });

        string? destPath = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(destPath)) return;

        try
        {
            if (string.Equals(Path.GetExtension(destPath), Path.GetExtension(entry.FullPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(entry.FullPath, destPath, overwrite: true);
            }
            else
            {
                await Task.Run(() =>
                {
                    using var img = new MagickImage(entry.FullPath);
                    img.AutoOrient();
                    img.Write(destPath);
                });
            }
            ShowToast($"저장 완료: {Path.GetFileName(destPath)}");
        }
        catch (Exception ex)
        {
            ShowToast($"저장 실패: {ex.Message}");
        }
    }

    private void Window_DragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void Window_Drop(object? sender, DragEventArgs e)
    {
        var dropped = e.Data.GetFiles()
            ?.Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToList();

        if (dropped is null || dropped.Count == 0) return;

        if (dropped.Count == 1 || Directory.Exists(dropped[0]))
        {
            await OpenPathAsync(dropped[0]);
        }
        else
        {
            var validFiles = dropped
                .Where(p => File.Exists(p) && FolderScannerService.IsSupportedImage(p))
                .OrderBy(p => Path.GetFileName(p), NaturalSortComparer.Instance)
                .ToList();
            if (validFiles.Count > 0)
            {
                await OpenVirtualGroupInViewerAsync(validFiles, validFiles[0]);
                ShowToast($"선택한 사진 {validFiles.Count}장 열기");
            }
        }
    }

    private async Task OpenSettingsDialogAsync()
    {
        string? currentPath = (_currentIndex >= 0 && _currentIndex < _entries.Count)
            ? _entries[_currentIndex].FullPath
            : null;
        var win = new SettingsWindow(_settings, currentPath);
        bool? saved = await win.ShowDialog<bool?>(this);
        if (saved == true)
        {
            SettingsService.Save(win.ResultSettings);
            ApplySettings(win.ResultSettings, isStartup: false);
            _organizerWindow?.ApplySettings(win.ResultSettings);
            ShowToast("설정이 저장되었습니다");
        }
    }

    private void ShowToast(string message)
    {
        TxtToast.Text = message;
        ToastBorder.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    #endregion

    #region Button Event Handlers

    public async Task OpenVirtualGroupInViewerAsync(IReadOnlyList<string> imagePaths, string targetFile)
    {
        _loadCts?.Cancel();
        _animTimer.Stop();

        var validEntries = new List<ImageEntry>(imagePaths.Count);
        foreach (string p in imagePaths)
        {
            if (File.Exists(p))
                validEntries.Add(new ImageEntry(new FileInfo(p)));
        }

        if (validEntries.Count == 0) return;

        _suppressSelectionChanged = true;
        _entries.Clear();
        foreach (var item in validEntries)
            _entries.Add(item);
        _suppressSelectionChanged = false;

        if (_showGrid) ToggleGridView();
        WelcomePanel.IsVisible = false;
        BtnPrevOverlay.IsVisible = _entries.Count > 1;
        BtnNextOverlay.IsVisible = _entries.Count > 1;

        int startIdx = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (string.Equals(_entries[i].FullPath, targetFile, StringComparison.OrdinalIgnoreCase))
            {
                startIdx = i;
                break;
            }
        }

        Activate();
        await ShowImageAtAsync(startIdx);
    }

    private void OpenOrganizerWindow()
    {
        string? currentViewerFolder = null;
        if (_currentIndex >= 0 && _currentIndex < _entries.Count)
            currentViewerFolder = Path.GetDirectoryName(_entries[_currentIndex].FullPath);
        else if (_entries.Count > 0)
            currentViewerFolder = Path.GetDirectoryName(_entries[0].FullPath);

        if (_organizerWindow is not null)
        {
            _organizerWindow.SetSuggestedViewerFolder(currentViewerFolder);
            _organizerWindow.ApplySettings(_settings);
            _organizerWindow.Activate();
            return;
        }

        _organizerWindow = new OrganizerWindow(OpenVirtualGroupInViewerAsync, currentViewerFolder, _settings);
        _organizerWindow.SettingsUpdated += updated =>
        {
            ApplySettings(updated, isStartup: false);
        };
        _organizerWindow.Closed += (_, _) => _organizerWindow = null;
        _organizerWindow.Show();
    }

    private void BtnOrganizer_Click(object? sender, RoutedEventArgs e) => OpenOrganizerWindow();

    private async Task OpenEditDialogAsync(bool startOnResizeTab = false)
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count || _currentDecoded is null)
        {
            ShowToast("먼저 이미지를 열어주세요");
            return;
        }

        var entry = _entries[_currentIndex];
        var win = new EditWindow(entry.FullPath, entry, _entries, startOnResizeTab);
        bool? saved = await win.ShowDialog<bool?>(this);
        if (saved == true && !string.IsNullOrWhiteSpace(win.SavedPath))
        {
            if (win.OverwroteOriginal)
            {
                _imageCache.Invalidate(entry.FullPath);
                _thumbCache.Invalidate(entry.FullPath);
                var updated = new ImageEntry(new FileInfo(entry.FullPath));
                _suppressSelectionChanged = true;
                _entries[_currentIndex] = updated;
                _suppressSelectionChanged = false;
                await ShowImageAtAsync(_currentIndex);
                ShowToast($"편집 저장 완료: {updated.FileName}");
            }
            else if (File.Exists(win.SavedPath))
            {
                ShowToast($"편집 사본 저장됨: {Path.GetFileName(win.SavedPath)}");
            }
        }
    }

    private async void BtnEdit_Click(object? sender, RoutedEventArgs e) => await OpenEditDialogAsync(startOnResizeTab: false);

    private async Task OpenResizeDialogAsync(bool startInBatchMode)
    {
        if (!startInBatchMode)
        {
            await OpenEditDialogAsync(startOnResizeTab: true);
            return;
        }

        if (_currentIndex < 0 || _currentIndex >= _entries.Count || _currentDecoded is null)
        {
            ShowToast("먼저 이미지를 열어주세요");
            return;
        }

        var entry = _entries[_currentIndex];
        var win = new ResizeWindow(entry, _entries, _currentDecoded.PixelWidth, _currentDecoded.PixelHeight, startInBatchMode: true);
        bool? done = await win.ShowDialog<bool?>(this);
        if (done == true && !string.IsNullOrWhiteSpace(win.SavedOutputPath) && Directory.Exists(win.SavedOutputPath))
        {
            ShowToast($"일괄 리사이즈 완료: {Path.GetFileName(win.SavedOutputPath)}");
        }
    }

    private async void BtnResize_Click(object? sender, RoutedEventArgs e) => await OpenResizeDialogAsync(startInBatchMode: false);
    private async void BtnBatchResize_Click(object? sender, RoutedEventArgs e) => await OpenResizeDialogAsync(startInBatchMode: true);

    private async void BtnOpenFile_Click(object? sender, RoutedEventArgs e) => await OpenFileDialogAsync();
    private void BtnRotateLeft_Click(object? sender, RoutedEventArgs e) => RotateBy(-90);
    private void BtnRotateRight_Click(object? sender, RoutedEventArgs e) => RotateBy(90);
    private void BtnFlipH_Click(object? sender, RoutedEventArgs e) { _flipH = !_flipH; ApplyTransforms(false); ShowToast("좌우 반전"); }
    private void BtnFlipV_Click(object? sender, RoutedEventArgs e) { _flipV = !_flipV; ApplyTransforms(false); ShowToast("상하 반전"); }
    private void BtnFit_Click(object? sender, RoutedEventArgs e) { FitImageToViewport(); ShowToast("창에 맞춤"); }
    private void BtnActualSize_Click(object? sender, RoutedEventArgs e) => SetActualSize();
    private async void BtnPrev_Click(object? sender, RoutedEventArgs e) => await NavigateAsync(-1);
    private async void BtnNext_Click(object? sender, RoutedEventArgs e) => await NavigateAsync(1);
    private async void BtnMove_Click(object? sender, RoutedEventArgs e) => await MoveOrCopyCurrentAsync(isCopy: false, useLastFolder: false);
    private async void BtnQuickMove_Click(object? sender, RoutedEventArgs e) => await MoveOrCopyCurrentAsync(isCopy: false, useLastFolder: true);
    private async void BtnCopyFile_Click(object? sender, RoutedEventArgs e) => await MoveOrCopyCurrentAsync(isCopy: true, useLastFolder: false);
    private async void BtnDelete_Click(object? sender, RoutedEventArgs e) => await RequestDeleteCurrentAsync();
    private void BtnDeleteCancel_Click(object? sender, RoutedEventArgs e) => DeleteConfirmOverlay.IsVisible = false;
    private async void BtnDeleteConfirm_Click(object? sender, RoutedEventArgs e) { DeleteConfirmOverlay.IsVisible = false; await ExecuteDeleteCurrentAsync(); }
    private void BtnRename_Click(object? sender, RoutedEventArgs e) => OpenRenameOverlay();
    private void BtnRenameCancel_Click(object? sender, RoutedEventArgs e) => RenameOverlay.IsVisible = false;
    private async void BtnRenameConfirm_Click(object? sender, RoutedEventArgs e) => await ConfirmRenameAsync();
    private async void TxtRenameInput_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) await ConfirmRenameAsync(); }
    private async void BtnCopyPath_Click(object? sender, RoutedEventArgs e) => await CopyCurrentPathAsync();
    private async void BtnSaveAs_Click(object? sender, RoutedEventArgs e) => await SaveAsAsync();
    private void BtnRevealExplorer_Click(object? sender, RoutedEventArgs e) => RevealInExplorer();
    private void BtnToggleGrid_Click(object? sender, RoutedEventArgs e) => ToggleGridView();
    private void BtnToggleFilmstrip_Click(object? sender, RoutedEventArgs e) => ToggleFilmstrip();
    private void BtnToggleExif_Click(object? sender, RoutedEventArgs e) => ToggleExifPanel();
    private void BtnFullscreen_Click(object? sender, RoutedEventArgs e) => ToggleFullscreen();
    private async void BtnSettings_Click(object? sender, RoutedEventArgs e) => await OpenSettingsDialogAsync();
    private void BtnHelp_Click(object? sender, RoutedEventArgs e) => HelpOverlay.IsVisible = true;
    private void BtnCloseHelp_Click(object? sender, RoutedEventArgs e) => HelpOverlay.IsVisible = false;
    private void HelpOverlay_PointerPressed(object? sender, PointerPressedEventArgs e) => HelpOverlay.IsVisible = false;
    private void HelpCard_PointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;
    private void HelpTab_Changed(object? sender, RoutedEventArgs e)
    {
        if (PnlHelpFeatures is null) return;
        PnlHelpFeatures.IsVisible = RadHelpFeatures.IsChecked == true;
        PnlHelpShortcuts.IsVisible = RadHelpShortcuts.IsChecked == true;
    }
    private async void BtnOpenSettingsFromHelp_Click(object? sender, RoutedEventArgs e) { HelpOverlay.IsVisible = false; await OpenSettingsDialogAsync(); }

    private void BtnSetWallpaper_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentIndex < 0 || _currentIndex >= _entries.Count) return;
        try
        {
            FileOperationService.SetAsDesktopWallpaper(_entries[_currentIndex].FullPath);
            ShowToast("바탕 화면 배경으로 설정되었습니다");
        }
        catch (Exception ex)
        {
            ShowToast($"배경 설정 실패: {ex.Message}");
        }
    }

    private async void BtnBannerInstall_Click(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null) return;
        BtnBannerInstall.IsEnabled = false;
        PrgBannerUpdate.IsVisible = true;
        PrgBannerUpdate.Value = 0;

        string? currentPath = (_currentIndex >= 0 && _currentIndex < _entries.Count)
            ? _entries[_currentIndex].FullPath
            : null;

        var progress = new Progress<double>(p =>
        {
            PrgBannerUpdate.Value = p;
            TxtBannerUpdate.Text = $"업데이트 다운로드 중... {p:F0}%";
        });

        try
        {
            await UpdateService.DownloadAndInstallAsync(_availableUpdate, currentPath, progress);
            TxtBannerUpdate.Text = "업데이트 적용을 위해 FlashView를 재시작합니다...";
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        }
        catch (Exception ex)
        {
            ShowToast($"업데이트 실패: {ex.Message}");
            BtnBannerInstall.IsEnabled = true;
            PrgBannerUpdate.IsVisible = false;
        }
    }

    private void BtnBannerReleaseNotes_Click(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is not null && !string.IsNullOrWhiteSpace(_availableUpdate.ReleasePageUrl))
            Process.Start(new ProcessStartInfo(_availableUpdate.ReleasePageUrl) { UseShellExecute = true });
    }

    private void BtnBannerDismiss_Click(object? sender, RoutedEventArgs e) => UpdateBanner.IsVisible = false;

    #endregion
}
