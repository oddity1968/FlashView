using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FlashView.Models;
using FlashView.Services;
using Path = System.IO.Path;

namespace FlashView;

public partial class EditWindow : Window
{
    private readonly string _sourcePath;
    private readonly ImageEntry? _currentEntry;
    private readonly IReadOnlyList<ImageEntry> _allEntries;
    private readonly bool _startOnResizeTab;
    private readonly EditParameters _params = new();
    private PreviewBuffer? _previewBuf;
    private byte[]? _workingBgra;
    private WriteableBitmap? _previewBitmap;

    private readonly DispatcherTimer _estimateDebounce;
    private readonly DispatcherTimer _historyCommitTimer;
    private readonly Stack<EditParameters> _undoStack = new();
    private readonly Stack<EditParameters> _redoStack = new();
    private EditParameters _committedSnapshot = new();
    private CancellationTokenSource? _estimateCts;
    private bool _suppressSliderEvents;
    private bool _suppressResizeSync;
    private bool _suppressCropTextSync;
    private bool _isSaving;
    private string _selectedColorHex = "#FF4B4B";

    private enum CropHitZone
    {
        None,
        Move,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight,
        Left,
        Right,
        Top,
        Bottom
    }

    // Interactive drawing state (crop / annotation)
    private bool _isPointerDown;
    private Point _dragStartNorm;
    private NormalizedRect _cropStartRect = new();
    private CropHitZone _activeCropZone = CropHitZone.None;
    private bool _hasMovedDuringCropDrag;
    private EditAnnotation? _activeAnnotation;

    public string? SavedPath { get; private set; }
    public bool OverwroteOriginal { get; private set; }

    public EditWindow() : this("", null, [], false) { }

    public EditWindow(
        string sourcePath,
        ImageEntry? currentEntry = null,
        IReadOnlyList<ImageEntry>? allEntries = null,
        bool startOnResizeTab = false)
    {
        InitializeComponent();
        _sourcePath = sourcePath;
        _currentEntry = currentEntry;
        _allEntries = allEntries ?? [];
        _startOnResizeTab = startOnResizeTab;
        TxtEditFileName.Text = Path.GetFileName(sourcePath);

        _suppressResizeSync = true;
        CmbResizeMode.SelectedIndex = 0;   // KeepOriginal
        CmbOutputFormat.SelectedIndex = 0; // KeepOriginal
        _suppressResizeSync = false;

        BtnOpenBatchResize.IsVisible = _allEntries.Count > 1 && _currentEntry is not null;

        _estimateDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _estimateDebounce.Tick += (_, _) =>
        {
            _estimateDebounce.Stop();
            _ = RunSizeEstimateAsync();
        };

        _historyCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _historyCommitTimer.Tick += (_, _) =>
        {
            _historyCommitTimer.Stop();
            CommitHistoryIfChanged();
        };

        if (_startOnResizeTab)
            TabResize.IsChecked = true;

        Opened += EditWindow_Opened;
        AddHandler(KeyDownEvent, EditWindow_KeyDown, RoutingStrategies.Tunnel);
    }

    private async void EditWindow_Opened(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_sourcePath) || !File.Exists(_sourcePath)) return;

        TxtEditStatus.Text = "이미지 로드 중...";
        try
        {
            _previewBuf = await PhotoEditEngine.LoadPreviewBufferAsync(_sourcePath, 1280);
            _workingBgra = new byte[_previewBuf.BgraPixels.Length];
            _previewBitmap = new WriteableBitmap(
                new PixelSize(_previewBuf.Width, _previewBuf.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Unpremul);

            CanvasHost.Width = _previewBuf.Width;
            CanvasHost.Height = _previewBuf.Height;
            EditImage.Width = _previewBuf.Width;
            EditImage.Height = _previewBuf.Height;
            OverlayCanvas.Width = _previewBuf.Width;
            OverlayCanvas.Height = _previewBuf.Height;

            EditImage.Source = _previewBitmap;
            _suppressResizeSync = true;
            TxtResizeW.Text = _previewBuf.OriginalWidth.ToString();
            TxtResizeH.Text = _previewBuf.OriginalHeight.ToString();
            _suppressResizeSync = false;

            _params.ResizeWidth = _previewBuf.OriginalWidth;
            _params.ResizeHeight = _previewBuf.OriginalHeight;
            UpdateCropInfoLabel(syncTextBoxes: true);
            _committedSnapshot = _params.Clone();
            _undoStack.Clear();
            _redoStack.Clear();
            UpdateHistoryButtons();

            TxtEditStatus.Text = $"원본 {_previewBuf.OriginalWidth} × {_previewBuf.OriginalHeight} — 저장 시 원본 고해상도에 최종 적용됩니다.";
            RenderPreviewNow();
            if (_startOnResizeTab) TriggerSizeEstimate();
        }
        catch (Exception ex)
        {
            TxtEditStatus.Text = $"로드 실패: {ex.Message}";
        }
    }

    private void EditWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close(false);
            e.Handled = true;
            return;
        }

        bool ctrlOrCmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrlOrCmd && e.Key == Key.Z)
        {
            if (shift)
                RedoStep();
            else
                UndoStep();
            e.Handled = true;
        }
        else if (ctrlOrCmd && e.Key == Key.Y)
        {
            RedoStep();
            e.Handled = true;
        }
    }

    private void RenderPreviewNow()
    {
        if (_previewBuf is null || _workingBgra is null || _previewBitmap is null) return;

        var sw = Stopwatch.StartNew();
        bool showOriginal = BtnCompare.IsChecked == true;

        if (showOriginal)
        {
            PhotoEditEngine.CopyToWriteableBitmap(_previewBuf.BgraPixels, _previewBuf.Width, _previewBuf.Height, _previewBitmap);
            EditImage.RenderTransform = null;
        }
        else
        {
            PhotoEditEngine.ProcessPixels(_previewBuf.BgraPixels, _workingBgra, _previewBuf.Width, _previewBuf.Height, _params);
            PhotoEditEngine.CopyToWriteableBitmap(_workingBgra, _previewBuf.Width, _previewBuf.Height, _previewBitmap);
            EditImage.RenderTransform = Math.Abs(_params.StraightenAngle) > 0.05
                ? new RotateTransform(_params.StraightenAngle)
                : null;
        }

        // Force Avalonia Image repaint of updated WriteableBitmap
        EditImage.InvalidateVisual();
        sw.Stop();
        TxtRenderMs.Text = showOriginal ? "원본 보기" : $"{sw.Elapsed.TotalMilliseconds:F1} ms ⚡";

        RedrawOverlay(showOriginal);
    }

    private void RedrawOverlay(bool hideForCompare = false)
    {
        OverlayCanvas.Children.Clear();
        if (_previewBuf is null || hideForCompare) return;

        int w = _previewBuf.Width;
        int h = _previewBuf.Height;

        // 1. Vector annotations (Rect, Arrow, Text)
        foreach (var ann in _params.Annotations)
        {
            if (ann.Kind == AnnotationKind.Mosaic) continue;
            DrawAnnotationOnOverlay(ann, w, h);
        }
        if (_activeAnnotation is not null && _activeAnnotation.Kind != AnnotationKind.Mosaic)
        {
            DrawAnnotationOnOverlay(_activeAnnotation, w, h);
        }

        // 2. Crop Overlay (darkened outer mask + white border + thirds)
        if (!_params.Crop.IsFull)
        {
            double cx = _params.Crop.X * w;
            double cy = _params.Crop.Y * h;
            double cw = _params.Crop.W * w;
            double ch = _params.Crop.H * h;

            var dimBrush = new SolidColorBrush(Color.FromArgb(145, 0, 0, 0));
            AddRect(0, 0, w, cy, dimBrush);
            AddRect(0, cy + ch, w, h - (cy + ch), dimBrush);
            AddRect(0, cy, cx, ch, dimBrush);
            AddRect(cx + cw, cy, w - (cx + cw), ch, dimBrush);

            var border = new Rectangle
            {
                Width = cw,
                Height = ch,
                Stroke = Brushes.White,
                StrokeThickness = Math.Max(2, w / 420.0),
                Fill = Brushes.Transparent
            };
            Canvas.SetLeft(border, cx);
            Canvas.SetTop(border, cy);
            OverlayCanvas.Children.Add(border);

            // Rule of thirds guides
            var guideBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255));
            double gw = Math.Max(1, w / 900.0);
            for (int i = 1; i <= 2; i++)
            {
                OverlayCanvas.Children.Add(new Line { StartPoint = new Point(cx + cw * i / 3.0, cy), EndPoint = new Point(cx + cw * i / 3.0, cy + ch), Stroke = guideBrush, StrokeThickness = gw });
                OverlayCanvas.Children.Add(new Line { StartPoint = new Point(cx, cy + ch * i / 3.0), EndPoint = new Point(cx + cw, cy + ch * i / 3.0), Stroke = guideBrush, StrokeThickness = gw });
            }

            // 8 interactive resize handles when Crop tab is active
            if (TabCrop?.IsChecked == true)
            {
                double viewScale = GetPreviewViewScale();
                double hs = Math.Clamp(9.0 / Math.Max(0.15, viewScale), 6.0, 26.0);
                double hStroke = Math.Max(1.2, hs / 6.5);
                DrawCropHandle(cx, cy, hs, hStroke);
                DrawCropHandle(cx + cw, cy, hs, hStroke);
                DrawCropHandle(cx, cy + ch, hs, hStroke);
                DrawCropHandle(cx + cw, cy + ch, hs, hStroke);
                DrawCropHandle(cx + cw / 2.0, cy, hs, hStroke);
                DrawCropHandle(cx + cw / 2.0, cy + ch, hs, hStroke);
                DrawCropHandle(cx, cy + ch / 2.0, hs, hStroke);
                DrawCropHandle(cx + cw, cy + ch / 2.0, hs, hStroke);
            }
        }
    }

    private void DrawCropHandle(double centerX, double centerY, double size, double strokeThickness)
    {
        var handle = new Rectangle
        {
            Width = size,
            Height = size,
            Fill = Brushes.White,
            Stroke = new SolidColorBrush(Color.FromArgb(200, 20, 24, 34)),
            StrokeThickness = strokeThickness,
            RadiusX = 1.5,
            RadiusY = 1.5
        };
        Canvas.SetLeft(handle, centerX - size / 2.0);
        Canvas.SetTop(handle, centerY - size / 2.0);
        OverlayCanvas.Children.Add(handle);
    }

    private void AddRect(double x, double y, double w, double h, IBrush fill)
    {
        if (w <= 0 || h <= 0) return;
        var r = new Rectangle { Width = w, Height = h, Fill = fill };
        Canvas.SetLeft(r, x);
        Canvas.SetTop(r, y);
        OverlayCanvas.Children.Add(r);
    }

    private void DrawAnnotationOnOverlay(EditAnnotation ann, int w, int h)
    {
        var brush = new SolidColorBrush(Color.Parse(ann.ColorHex));
        double scale = Math.Max(w, h) / 1000.0;
        double stroke = Math.Max(2.0, ann.StrokeWidth * scale);
        double x1 = ann.X1 * w, y1 = ann.Y1 * h;
        double x2 = ann.X2 * w, y2 = ann.Y2 * h;

        if (ann.Kind == AnnotationKind.Rectangle)
        {
            var rect = new Rectangle
            {
                Width = Math.Abs(x2 - x1),
                Height = Math.Abs(y2 - y1),
                Stroke = brush,
                StrokeThickness = stroke,
                Fill = Brushes.Transparent
            };
            Canvas.SetLeft(rect, Math.Min(x1, x2));
            Canvas.SetTop(rect, Math.Min(y1, y2));
            OverlayCanvas.Children.Add(rect);
        }
        else if (ann.Kind == AnnotationKind.Arrow)
        {
            OverlayCanvas.Children.Add(new Line
            {
                StartPoint = new Point(x1, y1),
                EndPoint = new Point(x2, y2),
                Stroke = brush,
                StrokeThickness = stroke
            });
            double angle = Math.Atan2(y2 - y1, x2 - x1);
            double headLen = Math.Max(14.0, stroke * 4.5);
            var poly = new Polygon
            {
                Fill = brush,
                Points =
                [
                    new Point(x2, y2),
                    new Point(x2 - headLen * Math.Cos(angle - Math.PI / 6.0), y2 - headLen * Math.Sin(angle - Math.PI / 6.0)),
                    new Point(x2 - headLen * Math.Cos(angle + Math.PI / 6.0), y2 - headLen * Math.Sin(angle + Math.PI / 6.0))
                ]
            };
            OverlayCanvas.Children.Add(poly);
        }
        else if (ann.Kind == AnnotationKind.Text && !string.IsNullOrWhiteSpace(ann.Text))
        {
            var tb = new TextBlock
            {
                Text = ann.Text,
                Foreground = brush,
                FontSize = Math.Max(18.0, ann.StrokeWidth * 7.5 * scale),
                FontWeight = FontWeight.Bold
            };
            Canvas.SetLeft(tb, x1);
            Canvas.SetTop(tb, y1);
            OverlayCanvas.Children.Add(tb);
        }
    }

    #region Tab & Slider Sync

    private void Tab_Changed(object? sender, RoutedEventArgs e)
    {
        if (PanelTone is null) return;
        PanelTone.IsVisible = TabTone.IsChecked == true;
        PanelFilter.IsVisible = TabFilter.IsChecked == true;
        PanelCrop.IsVisible = TabCrop.IsChecked == true;
        PanelMarkup.IsVisible = TabMarkup.IsChecked == true;
        PanelResize.IsVisible = TabResize.IsChecked == true;

        if (TabResize.IsChecked == true)
        {
            TxtModeHint.IsVisible = false;
            CanvasHost.Cursor = Cursor.Default;
            TriggerSizeEstimate();
        }
        else if (TabCrop.IsChecked == true)
        {
            TxtModeHint.Text = "✂ 자르기: 드래그해 영역 지정 · 영역 안(손 모양) 이동 · 가장자리/모서리로 크기 조절";
            TxtModeHint.IsVisible = true;
            CanvasHost.Cursor = new Cursor(StandardCursorType.Cross);
        }
        else if (TabMarkup.IsChecked == true)
        {
            TxtModeHint.Text = "✏ 주석/모자이크 모드: 사진 위를 드래그(사각형/화살표/모자이크) 또는 클릭(텍스트)하세요";
            TxtModeHint.IsVisible = true;
            CanvasHost.Cursor = new Cursor(StandardCursorType.Cross);
        }
        else
        {
            TxtModeHint.IsVisible = false;
            CanvasHost.Cursor = Cursor.Default;
        }

        RedrawOverlay(BtnCompare?.IsChecked == true);
    }

    private void SyncSlidersFromParams()
    {
        _suppressSliderEvents = true;
        SldExposure.Value = _params.Exposure;
        SldBrightness.Value = _params.Brightness;
        SldContrast.Value = _params.Contrast;
        SldHighlights.Value = _params.Highlights;
        SldShadows.Value = _params.Shadows;
        SldSaturation.Value = _params.Saturation;
        SldTemperature.Value = _params.Temperature;
        SldSharpness.Value = _params.Sharpness;
        SldStraighten.Value = _params.StraightenAngle;
        UpdateValueLabels();
        _suppressSliderEvents = false;
    }

    private void UpdateValueLabels()
    {
        ValExposure.Text = $"{_params.Exposure:+0.00;-0.00;0.00} EV";
        ValBrightness.Text = $"{_params.Brightness:0}";
        ValContrast.Text = $"{_params.Contrast:0}";
        ValHighlights.Text = $"{_params.Highlights:0}";
        ValShadows.Text = $"{_params.Shadows:0}";
        ValSaturation.Text = $"{_params.Saturation:0}";
        ValTemperature.Text = $"{_params.Temperature:0}";
        ValSharpness.Text = $"{_params.Sharpness:0}";
        ValStraighten.Text = $"{_params.StraightenAngle:0.0}°";
    }

    private void ToneSlider_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderEvents || ValExposure is null) return;
        _params.Exposure = SldExposure.Value;
        _params.Brightness = SldBrightness.Value;
        _params.Contrast = SldContrast.Value;
        _params.Highlights = SldHighlights.Value;
        _params.Shadows = SldShadows.Value;
        _params.Saturation = SldSaturation.Value;
        _params.Temperature = SldTemperature.Value;
        _params.Sharpness = SldSharpness.Value;
        UpdateValueLabels();
        RenderPreviewNow();
        ScheduleDebouncedHistoryCommit();
    }

    private void SldStraighten_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSliderEvents || ValStraighten is null) return;
        _params.StraightenAngle = SldStraighten.Value;
        ValStraighten.Text = $"{_params.StraightenAngle:0.0}°";
        RenderPreviewNow();
        ScheduleDebouncedHistoryCommit();
    }

    private void SldStroke_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (ValStroke is not null)
            ValStroke.Text = $"{Math.Round(e.NewValue)}";
    }

    private void ColorSwatch_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string hex)
            _selectedColorHex = hex;
    }

    #endregion

    #region Integrated Resize & Compress Tab

    private void SyncResizeParamsFromUi()
    {
        string modeTag = (CmbResizeMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "KeepOriginal";
        string fmtTag = (CmbOutputFormat.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "KeepOriginal";

        _params.ResizeMode = Enum.TryParse<ResizeMode>(modeTag, out var m) ? m : ResizeMode.KeepOriginal;
        _params.ResizeMaxDimension = int.TryParse(TxtResizeMaxDim.Text, out int md) ? Math.Max(16, md) : 1920;
        _params.ResizeWidth = int.TryParse(TxtResizeW.Text, out int rw) ? Math.Max(1, rw) : (_previewBuf?.OriginalWidth ?? 1920);
        _params.ResizeHeight = int.TryParse(TxtResizeH.Text, out int rh) ? Math.Max(1, rh) : (_previewBuf?.OriginalHeight ?? 1080);
        _params.ResizeKeepAspectRatio = ChkResizeAspect.IsChecked == true;
        _params.ResizePercent = int.TryParse(TxtResizePercent.Text, out int pct) ? Math.Clamp(pct, 1, 400) : 50;
        _params.OutputFormat = Enum.TryParse<ResizeOutputFormat>(fmtTag, out var f) ? f : ResizeOutputFormat.KeepOriginal;
        _params.OutputQuality = (int)Math.Round(SldOutputQuality.Value);
        _params.UseTargetFileSize = ChkTargetSize.IsChecked == true;
        _params.TargetFileSizeKB = int.TryParse(TxtTargetKB.Text, out int kb) ? Math.Max(10, kb) : 500;
        _params.StripMetadata = ChkStripExif.IsChecked == true;

        PnlResizeMaxDim.IsVisible = _params.ResizeMode == ResizeMode.ByMaxDimension;
        PnlResizePixels.IsVisible = _params.ResizeMode == ResizeMode.ByPixels;
        PnlResizePercent.IsVisible = _params.ResizeMode == ResizeMode.ByPercent;
    }

    private void TriggerSizeEstimate()
    {
        if (_estimateDebounce is null || _suppressResizeSync || _previewBuf is null) return;
        SyncResizeParamsFromUi();
        ScheduleDebouncedHistoryCommit();
        TxtSizeEstimate.Text = "예상 용량 계산 중...";
        _estimateDebounce.Stop();
        _estimateDebounce.Start();
    }

    private async Task RunSizeEstimateAsync()
    {
        if (string.IsNullOrWhiteSpace(_sourcePath) || !File.Exists(_sourcePath)) return;
        _estimateCts?.Cancel();
        _estimateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _estimateCts = cts;

        try
        {
            SyncResizeParamsFromUi();
            var res = await PhotoEditEngine.EstimateEditedSizeAsync(_sourcePath, _params, cts.Token);
            if (cts.Token.IsCancellationRequested) return;

            string origStr = ExifService.FormatFileSize(res.OriginalBytes);
            string newStr = ExifService.FormatFileSize(res.EstimatedBytes);
            string diff = res.SavedPercent >= 0 ? $"-{res.SavedPercent:F1}%" : $"+{Math.Abs(res.SavedPercent):F1}%";
            string qNote = _params.UseTargetFileSize ? $" (자동 품질 {res.UsedQuality}%)" : "";
            TxtSizeEstimate.Text = $"{res.OutputWidth}×{res.OutputHeight} | {origStr} → {newStr} ({diff}){qNote}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TxtSizeEstimate.Text = $"계산 오류: {ex.Message}";
        }
    }

    private void ResizeOption_Changed(object? sender, RoutedEventArgs e) => TriggerSizeEstimate();
    private void ResizeText_Changed(object? sender, TextChangedEventArgs e) => TriggerSizeEstimate();

    private void SldOutputQuality_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (ValOutputQuality is not null)
            ValOutputQuality.Text = $"{Math.Round(e.NewValue)}%";
        TriggerSizeEstimate();
    }

    private void ChkTargetSize_Changed(object? sender, RoutedEventArgs e)
    {
        if (TxtTargetKB is null) return;
        bool useTarget = ChkTargetSize.IsChecked == true;
        TxtTargetKB.IsEnabled = useTarget;
        SldOutputQuality.IsEnabled = !useTarget;
        TriggerSizeEstimate();
    }

    private void TxtResizeW_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_suppressResizeSync || _previewBuf is null || ChkResizeAspect is null) return;
        if (ChkResizeAspect.IsChecked == true && int.TryParse(TxtResizeW.Text, out int w) && w > 0)
        {
            _suppressResizeSync = true;
            TxtResizeH.Text = Math.Max(1, (int)Math.Round(w * (_previewBuf.OriginalHeight / (double)_previewBuf.OriginalWidth))).ToString();
            _suppressResizeSync = false;
        }
        TriggerSizeEstimate();
    }

    private void TxtResizeH_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_suppressResizeSync || _previewBuf is null || ChkResizeAspect is null) return;
        if (ChkResizeAspect.IsChecked == true && int.TryParse(TxtResizeH.Text, out int h) && h > 0)
        {
            _suppressResizeSync = true;
            TxtResizeW.Text = Math.Max(1, (int)Math.Round(h * (_previewBuf.OriginalWidth / (double)_previewBuf.OriginalHeight))).ToString();
            _suppressResizeSync = false;
        }
        TriggerSizeEstimate();
    }

    private void ResizePreset_Original(object? sender, RoutedEventArgs e)
    {
        _suppressResizeSync = true;
        CmbResizeMode.SelectedIndex = 0;
        _suppressResizeSync = false;
        TriggerSizeEstimate();
    }

    private void ResizePreset_Fhd(object? sender, RoutedEventArgs e) => ApplyMaxDimResizePreset(1920);
    private void ResizePreset_Web(object? sender, RoutedEventArgs e) => ApplyMaxDimResizePreset(1280);
    private void ResizePreset_Blog(object? sender, RoutedEventArgs e) => ApplyMaxDimResizePreset(800);

    private void ApplyMaxDimResizePreset(int px)
    {
        _suppressResizeSync = true;
        CmbResizeMode.SelectedIndex = 1; // ByMaxDimension
        TxtResizeMaxDim.Text = px.ToString();
        _suppressResizeSync = false;
        TriggerSizeEstimate();
    }

    private void ResizePreset_Half(object? sender, RoutedEventArgs e)
    {
        _suppressResizeSync = true;
        CmbResizeMode.SelectedIndex = 3; // ByPercent
        TxtResizePercent.Text = "50";
        _suppressResizeSync = false;
        TriggerSizeEstimate();
    }

    private async void BtnOpenBatchResize_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentEntry is null || _previewBuf is null) return;
        var win = new ResizeWindow(_currentEntry, _allEntries, _previewBuf.OriginalWidth, _previewBuf.OriginalHeight, startInBatchMode: true);
        await win.ShowDialog<bool?>(this);
    }

    #endregion

    #region Presets & Auto Enhance

    private void BtnAutoEnhance_Click(object? sender, RoutedEventArgs e)
    {
        if (_previewBuf is null) return;
        FlushPendingHistoryCommit();
        PhotoEditEngine.ApplyAutoEnhance(_previewBuf, _params);
        SyncSlidersFromParams();
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private void ApplyFilterPreset(double exp, double bright, double con, double hi, double sh, double sat, double temp, double sharp)
    {
        FlushPendingHistoryCommit();
        _params.Exposure = exp;
        _params.Brightness = bright;
        _params.Contrast = con;
        _params.Highlights = hi;
        _params.Shadows = sh;
        _params.Saturation = sat;
        _params.Temperature = temp;
        _params.Sharpness = sharp;
        SyncSlidersFromParams();
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private void Filter_Original(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0, 0, 0, 0, 0, 0, 0, 0);
    private void Filter_Vivid(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0.1, 4, 18, -8, 12, 28, 4, 25);
    private void Filter_Mono(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0.05, 0, 24, -10, 10, -100, 0, 20);
    private void Filter_Film(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0.05, 6, 12, -18, 22, -14, 12, 10);
    private void Filter_Warm(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0.08, 4, 8, -5, 10, 10, 32, 8);
    private void Filter_Cool(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0, 0, 10, -5, 5, 5, -34, 12);
    private void Filter_Cinema(object? sender, RoutedEventArgs e) => ApplyFilterPreset(-0.1, -4, 28, -22, 16, -18, -14, 22);
    private void Filter_Vintage(object? sender, RoutedEventArgs e) => ApplyFilterPreset(0.05, 8, -6, -24, 28, -28, 26, 0);

    #endregion

    #region Pointer Drawing (Crop & Markup)

    private double? GetSelectedCropRatio()
    {
        if (Crop1x1?.IsChecked == true) return 1.0;
        if (Crop16x9?.IsChecked == true) return 16.0 / 9.0;
        if (Crop4x3?.IsChecked == true) return 4.0 / 3.0;
        if (Crop3x2?.IsChecked == true) return 3.0 / 2.0;
        return null;
    }

    private void CropRatio_Changed(object? sender, RoutedEventArgs e)
    {
        if (_suppressCropTextSync) return;
        if ((sender as RadioButton)?.IsChecked != true) return;
        if (_previewBuf is null) return;

        double? ratio = GetSelectedCropRatio();
        if (!ratio.HasValue) return;

        FlushPendingHistoryCommit();
        double imgAspect = (double)_previewBuf.OriginalWidth / _previewBuf.OriginalHeight;
        double k = imgAspect / ratio.Value; // normH = normW * k

        double cx = _params.Crop.X + _params.Crop.W / 2.0;
        double cy = _params.Crop.Y + _params.Crop.H / 2.0;
        double baseW = _params.Crop.IsFull ? 1.0 : _params.Crop.W;
        double w = Math.Clamp(baseW, 0.03, Math.Min(1.0, 1.0 / k));
        double h = w * k;
        if (h > 1.0)
        {
            h = 1.0;
            w = h / k;
        }

        double nx = Math.Clamp(cx - w / 2.0, 0.0, 1.0 - w);
        double ny = Math.Clamp(cy - h / 2.0, 0.0, 1.0 - h);
        _params.Crop = new NormalizedRect { X = nx, Y = ny, W = w, H = h };
        UpdateCropInfoLabel(syncTextBoxes: true);
        RedrawOverlay();
        CommitHistoryIfChanged();
    }

    private void UpdateCropInfoLabel(bool syncTextBoxes = true)
    {
        if (_previewBuf is null || TxtCropInfo is null) return;

        int outW = Math.Clamp((int)Math.Round(_params.Crop.W * _previewBuf.OriginalWidth), 1, _previewBuf.OriginalWidth);
        int outH = Math.Clamp((int)Math.Round(_params.Crop.H * _previewBuf.OriginalHeight), 1, _previewBuf.OriginalHeight);

        if (syncTextBoxes && TxtCropW is not null && TxtCropH is not null)
        {
            _suppressCropTextSync = true;
            TxtCropW.Text = outW.ToString();
            TxtCropH.Text = outH.ToString();
            _suppressCropTextSync = false;
        }

        if (_params.Crop.IsFull)
        {
            TxtCropInfo.Text = $"원본 전체 ({_previewBuf.OriginalWidth} × {_previewBuf.OriginalHeight} px · 100%)";
        }
        else
        {
            double areaPct = _params.Crop.W * _params.Crop.H * 100.0;
            TxtCropInfo.Text = $"원본({_previewBuf.OriginalWidth} × {_previewBuf.OriginalHeight}) 대비 면적 {areaPct:F0}%";
        }
    }

    private void TxtCropW_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressCropTextSync || _previewBuf is null || TxtCropW is null || TxtCropH is null) return;
        if (!int.TryParse(TxtCropW.Text?.Trim(), out int typedW) || typedW <= 0) return;

        int origW = _previewBuf.OriginalWidth;
        int origH = _previewBuf.OriginalHeight;
        double? ratio = GetSelectedCropRatio();

        int effW, effH;
        if (ratio.HasValue)
        {
            int maxW = Math.Max(1, Math.Min(origW, (int)Math.Floor(origH * ratio.Value)));
            effW = Math.Clamp(typedW, 1, maxW);
            effH = Math.Clamp((int)Math.Round(effW / ratio.Value), 1, origH);

            _suppressCropTextSync = true;
            TxtCropH.Text = effH.ToString();
            _suppressCropTextSync = false;
        }
        else
        {
            effW = Math.Clamp(typedW, 1, origW);
            effH = int.TryParse(TxtCropH.Text?.Trim(), out int curH) && curH > 0
                ? Math.Clamp(curH, 1, origH)
                : Math.Clamp((int)Math.Round(_params.Crop.H * origH), 1, origH);
        }

        ApplyTypedCropPixels(effW, effH);
    }

    private void TxtCropH_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressCropTextSync || _previewBuf is null || TxtCropW is null || TxtCropH is null) return;
        if (!int.TryParse(TxtCropH.Text?.Trim(), out int typedH) || typedH <= 0) return;

        int origW = _previewBuf.OriginalWidth;
        int origH = _previewBuf.OriginalHeight;
        double? ratio = GetSelectedCropRatio();

        int effW, effH;
        if (ratio.HasValue)
        {
            int maxH = Math.Max(1, Math.Min(origH, (int)Math.Floor(origW / ratio.Value)));
            effH = Math.Clamp(typedH, 1, maxH);
            effW = Math.Clamp((int)Math.Round(effH * ratio.Value), 1, origW);

            _suppressCropTextSync = true;
            TxtCropW.Text = effW.ToString();
            _suppressCropTextSync = false;
        }
        else
        {
            effH = Math.Clamp(typedH, 1, origH);
            effW = int.TryParse(TxtCropW.Text?.Trim(), out int curW) && curW > 0
                ? Math.Clamp(curW, 1, origW)
                : Math.Clamp((int)Math.Round(_params.Crop.W * origW), 1, origW);
        }

        ApplyTypedCropPixels(effW, effH);
    }

    private void ApplyTypedCropPixels(int effW, int effH)
    {
        if (_previewBuf is null) return;
        int origW = _previewBuf.OriginalWidth;
        int origH = _previewBuf.OriginalHeight;

        if (effW >= origW && effH >= origH)
        {
            _params.Crop = new NormalizedRect();
        }
        else
        {
            double normW = Math.Clamp((double)effW / origW, 1.0 / origW, 1.0);
            double normH = Math.Clamp((double)effH / origH, 1.0 / origH, 1.0);
            double cx = _params.Crop.X + _params.Crop.W / 2.0;
            double cy = _params.Crop.Y + _params.Crop.H / 2.0;
            double nx = Math.Clamp(cx - normW / 2.0, 0.0, 1.0 - normW);
            double ny = Math.Clamp(cy - normH / 2.0, 0.0, 1.0 - normH);
            _params.Crop = new NormalizedRect { X = nx, Y = ny, W = normW, H = normH };
        }

        // Do NOT overwrite the focused textbox mid-typing; only update info label, overlay & undo debounce
        UpdateCropInfoLabel(syncTextBoxes: false);
        RedrawOverlay();
        ScheduleDebouncedHistoryCommit();
    }

    private void CropPixelBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        UpdateCropInfoLabel(syncTextBoxes: true);
        FlushPendingHistoryCommit();
    }

    private void CropPixelBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            UpdateCropInfoLabel(syncTextBoxes: true);
            FlushPendingHistoryCommit();
            e.Handled = true;
        }
    }

    private double GetPreviewViewScale()
    {
        if (_previewBuf is null || _previewBuf.Width <= 0 || _previewBuf.Height <= 0) return 1.0;
        if (PreviewViewbox is null || PreviewViewbox.Bounds.Width <= 1 || PreviewViewbox.Bounds.Height <= 1) return 1.0;
        return Math.Min(
            PreviewViewbox.Bounds.Width / _previewBuf.Width,
            PreviewViewbox.Bounds.Height / _previewBuf.Height);
    }

    private CropHitZone HitTestCropZone(Point norm)
    {
        if (_previewBuf is null || _params.Crop.IsFull) return CropHitZone.None;

        double viewScale = Math.Max(0.12, GetPreviewViewScale());
        double hitCanvasPx = 11.0 / viewScale;
        double tolX = hitCanvasPx / _previewBuf.Width;
        double tolY = hitCanvasPx / _previewBuf.Height;
        double cTolX = tolX * 1.35;
        double cTolY = tolY * 1.35;

        double left = _params.Crop.X;
        double top = _params.Crop.Y;
        double right = left + _params.Crop.W;
        double bottom = top + _params.Crop.H;

        // 1. 4 Corners
        if (Math.Abs(norm.X - left) <= cTolX && Math.Abs(norm.Y - top) <= cTolY) return CropHitZone.TopLeft;
        if (Math.Abs(norm.X - right) <= cTolX && Math.Abs(norm.Y - top) <= cTolY) return CropHitZone.TopRight;
        if (Math.Abs(norm.X - left) <= cTolX && Math.Abs(norm.Y - bottom) <= cTolY) return CropHitZone.BottomLeft;
        if (Math.Abs(norm.X - right) <= cTolX && Math.Abs(norm.Y - bottom) <= cTolY) return CropHitZone.BottomRight;

        // 2. 4 Edges
        bool inY = norm.Y >= top - tolY && norm.Y <= bottom + tolY;
        bool inX = norm.X >= left - tolX && norm.X <= right + tolX;
        if (inY && Math.Abs(norm.X - left) <= tolX) return CropHitZone.Left;
        if (inY && Math.Abs(norm.X - right) <= tolX) return CropHitZone.Right;
        if (inX && Math.Abs(norm.Y - top) <= tolY) return CropHitZone.Top;
        if (inX && Math.Abs(norm.Y - bottom) <= tolY) return CropHitZone.Bottom;

        // 3. Inside Crop Box -> Move (Hand cursor)
        if (norm.X > left && norm.X < right && norm.Y > top && norm.Y < bottom)
            return CropHitZone.Move;

        return CropHitZone.None;
    }

    private void UpdateCropHoverCursor(Point norm)
    {
        var zone = HitTestCropZone(norm);
        StandardCursorType cursorType = zone switch
        {
            CropHitZone.Move => StandardCursorType.Hand,
            CropHitZone.TopLeft => StandardCursorType.TopLeftCorner,
            CropHitZone.BottomRight => StandardCursorType.BottomRightCorner,
            CropHitZone.TopRight => StandardCursorType.TopRightCorner,
            CropHitZone.BottomLeft => StandardCursorType.BottomLeftCorner,
            CropHitZone.Left or CropHitZone.Right => StandardCursorType.SizeWestEast,
            CropHitZone.Top or CropHitZone.Bottom => StandardCursorType.SizeNorthSouth,
            _ => StandardCursorType.Cross
        };
        CanvasHost.Cursor = new Cursor(cursorType);
    }

    private Point GetNormalizedPoint(PointerEventArgs e)
    {
        if (_previewBuf is null) return new Point(0, 0);
        var p = e.GetPosition(CanvasHost);
        return new Point(
            Math.Clamp(p.X / _previewBuf.Width, 0.0, 1.0),
            Math.Clamp(p.Y / _previewBuf.Height, 0.0, 1.0));
    }

    private void Canvas_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_previewBuf is null) return;
        if (!e.GetCurrentPoint(CanvasHost).Properties.IsLeftButtonPressed) return;

        var norm = GetNormalizedPoint(e);

        if (TabCrop.IsChecked == true)
        {
            FlushPendingHistoryCommit();
            _isPointerDown = true;
            _dragStartNorm = norm;
            _cropStartRect = _params.Crop;
            _activeCropZone = HitTestCropZone(norm);
            _hasMovedDuringCropDrag = false;
            e.Pointer.Capture(CanvasHost);
        }
        else if (TabMarkup.IsChecked == true)
        {
            if (ToolText.IsChecked == true)
            {
                string txt = (TxtAnnotationText.Text ?? "").Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    FlushPendingHistoryCommit();
                    _params.Annotations.Add(new EditAnnotation
                    {
                        Kind = AnnotationKind.Text,
                        X1 = norm.X,
                        Y1 = norm.Y,
                        X2 = norm.X,
                        Y2 = norm.Y,
                        ColorHex = _selectedColorHex,
                        StrokeWidth = SldStroke.Value,
                        Text = txt
                    });
                    RenderPreviewNow();
                    CommitHistoryIfChanged();
                }
                return;
            }

            _isPointerDown = true;
            _dragStartNorm = norm;
            var kind = ToolArrow.IsChecked == true ? AnnotationKind.Arrow
                     : ToolMosaic.IsChecked == true ? AnnotationKind.Mosaic
                     : AnnotationKind.Rectangle;

            _activeAnnotation = new EditAnnotation
            {
                Kind = kind,
                X1 = norm.X,
                Y1 = norm.Y,
                X2 = norm.X,
                Y2 = norm.Y,
                ColorHex = _selectedColorHex,
                StrokeWidth = SldStroke.Value
            };
            e.Pointer.Capture(CanvasHost);
        }
    }

    private void Canvas_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_previewBuf is null) return;
        var cur = GetNormalizedPoint(e);

        if (!_isPointerDown)
        {
            if (TabCrop.IsChecked == true)
                UpdateCropHoverCursor(cur);
            return;
        }

        if (TabCrop.IsChecked == true)
        {
            ApplyCropDrag(cur);
        }
        else if (_activeAnnotation is not null)
        {
            _activeAnnotation.X2 = cur.X;
            _activeAnnotation.Y2 = cur.Y;
            if (_activeAnnotation.Kind == AnnotationKind.Mosaic)
            {
                // Show a dashed box while dragging mosaic
                RedrawOverlay();
                var r = new Rectangle
                {
                    Width = Math.Abs(_activeAnnotation.X2 - _activeAnnotation.X1) * _previewBuf.Width,
                    Height = Math.Abs(_activeAnnotation.Y2 - _activeAnnotation.Y1) * _previewBuf.Height,
                    Stroke = Brushes.Cyan,
                    StrokeThickness = 2,
                    Fill = new SolidColorBrush(Color.FromArgb(60, 0, 200, 255))
                };
                Canvas.SetLeft(r, Math.Min(_activeAnnotation.X1, _activeAnnotation.X2) * _previewBuf.Width);
                Canvas.SetTop(r, Math.Min(_activeAnnotation.Y1, _activeAnnotation.Y2) * _previewBuf.Height);
                OverlayCanvas.Children.Add(r);
            }
            else
            {
                RedrawOverlay();
            }
        }
    }

    private void ApplyCropDrag(Point cur)
    {
        if (_previewBuf is null) return;

        const double minSize = 0.03;
        double dx = cur.X - _dragStartNorm.X;
        double dy = cur.Y - _dragStartNorm.Y;
        if (!_hasMovedDuringCropDrag && Math.Abs(dx) < 0.004 && Math.Abs(dy) < 0.004)
            return;

        _hasMovedDuringCropDrag = true;

        if (_activeCropZone == CropHitZone.Move)
        {
            double nx = Math.Clamp(_cropStartRect.X + dx, 0.0, 1.0 - _cropStartRect.W);
            double ny = Math.Clamp(_cropStartRect.Y + dy, 0.0, 1.0 - _cropStartRect.H);
            _params.Crop = new NormalizedRect { X = nx, Y = ny, W = _cropStartRect.W, H = _cropStartRect.H };
        }
        else if (_activeCropZone == CropHitZone.None)
        {
            // Draw a brand-new crop box from _dragStartNorm to cur
            double x1 = _dragStartNorm.X, y1 = _dragStartNorm.Y;
            double? targetRatio = GetSelectedCropRatio();
            if (targetRatio.HasValue)
            {
                double imgAspect = (double)_previewBuf.OriginalWidth / _previewBuf.OriginalHeight;
                double k = imgAspect / targetRatio.Value; // normH = normW * k
                double maxW = cur.X >= x1 ? (1.0 - x1) : x1;
                double maxH = cur.Y >= y1 ? (1.0 - y1) : y1;
                double maxAllowedW = Math.Min(maxW, maxH / k);
                if (maxAllowedW < 0.01) return;

                double w = Math.Clamp(Math.Max(Math.Abs(cur.X - x1), Math.Abs(cur.Y - y1) / k), Math.Min(minSize, maxAllowedW), maxAllowedW);
                double h = w * k;
                double left = cur.X >= x1 ? x1 : (x1 - w);
                double top = cur.Y >= y1 ? y1 : (y1 - h);
                _params.Crop = new NormalizedRect { X = left, Y = top, W = w, H = h };
            }
            else
            {
                double left = Math.Min(x1, cur.X);
                double top = Math.Min(y1, cur.Y);
                double w = Math.Max(minSize, Math.Abs(cur.X - x1));
                double h = Math.Max(minSize, Math.Abs(cur.Y - y1));
                _params.Crop = new NormalizedRect { X = left, Y = top, W = Math.Min(w, 1.0 - left), H = Math.Min(h, 1.0 - top) };
            }
        }
        else
        {
            // Edge or Corner Resize
            double left = _cropStartRect.X;
            double top = _cropStartRect.Y;
            double right = left + _cropStartRect.W;
            double bottom = top + _cropStartRect.H;
            double? targetRatio = GetSelectedCropRatio();

            if (!targetRatio.HasValue)
            {
                if (_activeCropZone is CropHitZone.Left or CropHitZone.TopLeft or CropHitZone.BottomLeft)
                    left = Math.Clamp(cur.X, 0.0, right - minSize);
                if (_activeCropZone is CropHitZone.Right or CropHitZone.TopRight or CropHitZone.BottomRight)
                    right = Math.Clamp(cur.X, left + minSize, 1.0);
                if (_activeCropZone is CropHitZone.Top or CropHitZone.TopLeft or CropHitZone.TopRight)
                    top = Math.Clamp(cur.Y, 0.0, bottom - minSize);
                if (_activeCropZone is CropHitZone.Bottom or CropHitZone.BottomLeft or CropHitZone.BottomRight)
                    bottom = Math.Clamp(cur.Y, top + minSize, 1.0);

                _params.Crop = new NormalizedRect { X = left, Y = top, W = right - left, H = bottom - top };
            }
            else
            {
                double imgAspect = (double)_previewBuf.OriginalWidth / _previewBuf.OriginalHeight;
                double k = imgAspect / targetRatio.Value; // normH = normW * k

                if (_activeCropZone is CropHitZone.TopLeft or CropHitZone.TopRight or CropHitZone.BottomLeft or CropHitZone.BottomRight)
                {
                    bool moveLeft = _activeCropZone is CropHitZone.TopLeft or CropHitZone.BottomLeft;
                    bool moveTop = _activeCropZone is CropHitZone.TopLeft or CropHitZone.TopRight;
                    double anchorX = moveLeft ? right : left;
                    double anchorY = moveTop ? bottom : top;
                    double maxW = moveLeft ? anchorX : (1.0 - anchorX);
                    double maxH = moveTop ? anchorY : (1.0 - anchorY);
                    double maxAllowedW = Math.Min(maxW, maxH / k);
                    if (maxAllowedW < 0.01) return;

                    double rawW = moveLeft ? (anchorX - cur.X) : (cur.X - anchorX);
                    double rawH = moveTop ? (anchorY - cur.Y) : (cur.Y - anchorY);
                    double desiredW = Math.Max(rawW, rawH / k);
                    double w = Math.Clamp(desiredW, Math.Min(minSize, maxAllowedW), maxAllowedW);
                    double h = w * k;

                    double nx = moveLeft ? (anchorX - w) : anchorX;
                    double ny = moveTop ? (anchorY - h) : anchorY;
                    _params.Crop = new NormalizedRect { X = nx, Y = ny, W = w, H = h };
                }
                else if (_activeCropZone is CropHitZone.Left or CropHitZone.Right)
                {
                    bool moveLeft = _activeCropZone == CropHitZone.Left;
                    double anchorX = moveLeft ? right : left;
                    double cy = (top + bottom) / 2.0;
                    double maxW = moveLeft ? anchorX : (1.0 - anchorX);
                    double maxAllowedW = Math.Min(maxW, 1.0 / k);
                    if (maxAllowedW < 0.01) return;

                    double rawW = moveLeft ? (anchorX - cur.X) : (cur.X - anchorX);
                    double w = Math.Clamp(rawW, Math.Min(minSize, maxAllowedW), maxAllowedW);
                    double h = w * k;
                    double nx = moveLeft ? (anchorX - w) : anchorX;
                    double ny = Math.Clamp(cy - h / 2.0, 0.0, 1.0 - h);
                    _params.Crop = new NormalizedRect { X = nx, Y = ny, W = w, H = h };
                }
                else if (_activeCropZone is CropHitZone.Top or CropHitZone.Bottom)
                {
                    bool moveTop = _activeCropZone == CropHitZone.Top;
                    double anchorY = moveTop ? bottom : top;
                    double cx = (left + right) / 2.0;
                    double maxH = moveTop ? anchorY : (1.0 - anchorY);
                    double maxAllowedH = Math.Min(maxH, k);
                    if (maxAllowedH < 0.01) return;

                    double rawH = moveTop ? (anchorY - cur.Y) : (cur.Y - anchorY);
                    double h = Math.Clamp(rawH, Math.Min(minSize, maxAllowedH), maxAllowedH);
                    double w = h / k;
                    double ny = moveTop ? (anchorY - h) : anchorY;
                    double nx = Math.Clamp(cx - w / 2.0, 0.0, 1.0 - w);
                    _params.Crop = new NormalizedRect { X = nx, Y = ny, W = w, H = h };
                }
            }
        }

        UpdateCropInfoLabel();
        RedrawOverlay();
    }

    private void Canvas_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPointerDown) return;
        _isPointerDown = false;
        e.Pointer.Capture(null);

        FlushPendingHistoryCommit();

        if (_activeAnnotation is not null)
        {
            if (Math.Abs(_activeAnnotation.X2 - _activeAnnotation.X1) > 0.005 ||
                Math.Abs(_activeAnnotation.Y2 - _activeAnnotation.Y1) > 0.005)
            {
                _params.Annotations.Add(_activeAnnotation);
            }
            _activeAnnotation = null;
            RenderPreviewNow();
        }

        _activeCropZone = CropHitZone.None;
        _hasMovedDuringCropDrag = false;
        if (TabCrop.IsChecked == true)
            UpdateCropHoverCursor(GetNormalizedPoint(e));

        CommitHistoryIfChanged();
    }

    #endregion

    #region Full Step-by-Step Undo / Redo & Save

    private void ScheduleDebouncedHistoryCommit()
    {
        _historyCommitTimer.Stop();
        _historyCommitTimer.Start();
        // Enable Undo button immediately while a drag change is pending
        if (BtnUndo is not null && !_params.ValueEquals(_committedSnapshot))
            BtnUndo.IsEnabled = true;
    }

    private void FlushPendingHistoryCommit()
    {
        if (_historyCommitTimer.IsEnabled)
        {
            _historyCommitTimer.Stop();
            CommitHistoryIfChanged();
        }
    }

    private void CommitHistoryIfChanged()
    {
        if (_params.ValueEquals(_committedSnapshot))
        {
            UpdateHistoryButtons();
            return;
        }

        _undoStack.Push(_committedSnapshot.Clone());
        _committedSnapshot = _params.Clone();
        _redoStack.Clear();
        UpdateHistoryButtons();
    }

    private void SyncAllUiFromParams()
    {
        SyncSlidersFromParams();

        _suppressResizeSync = true;
        CmbResizeMode.SelectedIndex = _params.ResizeMode switch
        {
            ResizeMode.ByMaxDimension => 1,
            ResizeMode.ByPixels => 2,
            ResizeMode.ByPercent => 3,
            _ => 0
        };
        TxtResizeMaxDim.Text = _params.ResizeMaxDimension.ToString();
        TxtResizeW.Text = _params.ResizeWidth.ToString();
        TxtResizeH.Text = _params.ResizeHeight.ToString();
        ChkResizeAspect.IsChecked = _params.ResizeKeepAspectRatio;
        TxtResizePercent.Text = _params.ResizePercent.ToString();

        CmbOutputFormat.SelectedIndex = _params.OutputFormat switch
        {
            ResizeOutputFormat.Jpeg => 1,
            ResizeOutputFormat.WebP => 2,
            ResizeOutputFormat.Png => 3,
            ResizeOutputFormat.Avif => 4,
            _ => 0
        };
        SldOutputQuality.Value = _params.OutputQuality;
        ValOutputQuality.Text = $"{_params.OutputQuality}%";
        ChkTargetSize.IsChecked = _params.UseTargetFileSize;
        TxtTargetKB.Text = _params.TargetFileSizeKB.ToString();
        TxtTargetKB.IsEnabled = _params.UseTargetFileSize;
        SldOutputQuality.IsEnabled = !_params.UseTargetFileSize;
        ChkStripExif.IsChecked = _params.StripMetadata;

        PnlResizeMaxDim.IsVisible = _params.ResizeMode == ResizeMode.ByMaxDimension;
        PnlResizePixels.IsVisible = _params.ResizeMode == ResizeMode.ByPixels;
        PnlResizePercent.IsVisible = _params.ResizeMode == ResizeMode.ByPercent;
        _suppressResizeSync = false;

        if (_previewBuf is not null)
        {
            UpdateCropInfoLabel(syncTextBoxes: true);
        }
    }

    private void UpdateHistoryButtons()
    {
        if (BtnUndo is not null)
            BtnUndo.IsEnabled = _undoStack.Count > 0 || !_params.ValueEquals(_committedSnapshot);
        if (BtnRedo is not null)
            BtnRedo.IsEnabled = _redoStack.Count > 0;
    }

    private void UndoStep()
    {
        FlushPendingHistoryCommit();
        if (_undoStack.Count == 0) return;

        _redoStack.Push(_params.Clone());
        var prev = _undoStack.Pop();
        _params.CopyFrom(prev);
        _committedSnapshot = _params.Clone();

        SyncAllUiFromParams();
        RenderPreviewNow();
        if (TabResize.IsChecked == true) _ = RunSizeEstimateAsync();
        UpdateHistoryButtons();
    }

    private void RedoStep()
    {
        FlushPendingHistoryCommit();
        if (_redoStack.Count == 0) return;

        _undoStack.Push(_params.Clone());
        var next = _redoStack.Pop();
        _params.CopyFrom(next);
        _committedSnapshot = _params.Clone();

        SyncAllUiFromParams();
        RenderPreviewNow();
        if (TabResize.IsChecked == true) _ = RunSizeEstimateAsync();
        UpdateHistoryButtons();
    }

    private void UndoLastAnnotationOnly()
    {
        if (_params.Annotations.Count == 0) return;
        FlushPendingHistoryCommit();
        _params.Annotations.RemoveAt(_params.Annotations.Count - 1);
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private void BtnCompare_Changed(object? sender, RoutedEventArgs e) => RenderPreviewNow();
    private void BtnUndo_Click(object? sender, RoutedEventArgs e) => UndoStep();
    private void BtnRedo_Click(object? sender, RoutedEventArgs e) => RedoStep();
    private void BtnUndoAnnotation_Click(object? sender, RoutedEventArgs e) => UndoLastAnnotationOnly();
    private void BtnClearAnnotations_Click(object? sender, RoutedEventArgs e)
    {
        if (_params.Annotations.Count == 0) return;
        FlushPendingHistoryCommit();
        _params.Annotations.Clear();
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private void BtnResetTone_Click(object? sender, RoutedEventArgs e)
    {
        FlushPendingHistoryCommit();
        _params.ResetToneAndColor();
        SyncAllUiFromParams();
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private void BtnResetCrop_Click(object? sender, RoutedEventArgs e)
    {
        FlushPendingHistoryCommit();
        _suppressCropTextSync = true;
        if (CropFree is not null) CropFree.IsChecked = true;
        _suppressCropTextSync = false;
        _params.Crop = new NormalizedRect();
        _params.StraightenAngle = 0;
        SyncAllUiFromParams();
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private void BtnResetAll_Click(object? sender, RoutedEventArgs e)
    {
        FlushPendingHistoryCommit();
        _params.ResetAll();
        if (_previewBuf is not null)
        {
            _params.ResizeWidth = _previewBuf.OriginalWidth;
            _params.ResizeHeight = _previewBuf.OriginalHeight;
        }
        SyncAllUiFromParams();
        RenderPreviewNow();
        CommitHistoryIfChanged();
    }

    private async Task SaveAsync(bool overwrite)
    {
        if (_isSaving) return;
        _isSaving = true;
        BtnSaveCopy.IsEnabled = false;
        BtnSaveOverwrite.IsEnabled = false;
        TxtEditStatus.Text = "원본 고해상도에 편집 내용을 적용하여 저장하는 중...";

        try
        {
            SyncResizeParamsFromUi();
            string destPath;
            string targetExt = ImageResizeService.GetTargetExtension(_sourcePath, _params.OutputFormat);
            if (overwrite)
            {
                string dir = Path.GetDirectoryName(_sourcePath) ?? "";
                string name = Path.GetFileNameWithoutExtension(_sourcePath);
                destPath = _params.OutputFormat == ResizeOutputFormat.KeepOriginal
                    ? _sourcePath
                    : Path.Combine(dir, name + targetExt);
                OverwroteOriginal = string.Equals(destPath, _sourcePath, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                string dir = Path.GetDirectoryName(_sourcePath) ?? "";
                string name = Path.GetFileNameWithoutExtension(_sourcePath);
                if (FileAssociationService.RawExtensions.Contains(targetExt, StringComparer.OrdinalIgnoreCase))
                    targetExt = ".jpg";

                destPath = Path.Combine(dir, $"{name}_edited{targetExt}");
                int idx = 1;
                while (File.Exists(destPath))
                    destPath = Path.Combine(dir, $"{name}_edited_{idx++}{targetExt}");
            }

            await PhotoEditEngine.ExportFullResolutionAsync(_sourcePath, destPath, _params);
            SavedPath = destPath;
            Close(true);
        }
        catch (Exception ex)
        {
            TxtEditStatus.Text = $"저장 실패: {ex.Message}";
            _isSaving = false;
            BtnSaveCopy.IsEnabled = true;
            BtnSaveOverwrite.IsEnabled = true;
        }
    }

    private async void BtnSaveCopy_Click(object? sender, RoutedEventArgs e) => await SaveAsync(overwrite: false);
    private async void BtnSaveOverwrite_Click(object? sender, RoutedEventArgs e) => await SaveAsync(overwrite: true);
    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    #endregion
}
