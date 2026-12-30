using System.IO;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FlashView.Models;
using FlashView.Services;

namespace FlashView;

public partial class ResizeWindow : Window
{
    private readonly ImageEntry _currentEntry;
    private readonly IReadOnlyList<ImageEntry> _allEntries;
    private readonly int _origWidth;
    private readonly int _origHeight;
    private readonly DispatcherTimer _estimateDebounce;
    private CancellationTokenSource? _estimateCts;
    private CancellationTokenSource? _processCts;
    private bool _suppressDimensionSync;
    private bool _isRunning;

    public string? SavedOutputPath { get; private set; }
    public bool OverwroteOriginal { get; private set; }

    public ResizeWindow() : this(new ImageEntry(new FileInfo("sample.jpg")), [], 1920, 1080, false) { }

    public ResizeWindow(
        ImageEntry currentEntry,
        IReadOnlyList<ImageEntry> allEntries,
        int origWidth,
        int origHeight,
        bool startInBatchMode = false)
    {
        InitializeComponent();
        _currentEntry = currentEntry;
        _allEntries = allEntries;
        _origWidth = Math.Max(1, origWidth);
        _origHeight = Math.Max(1, origHeight);

        TxtSourceSummary.Text = $"{currentEntry.FileName} — {_origWidth} × {_origHeight} ({ExifService.FormatFileSize(currentEntry.FileSize)})";
        RadBatch.Content = $"폴더 전체 일괄 ({allEntries.Count}장)";
        RadBatch.IsEnabled = allEntries.Count > 1;

        _suppressDimensionSync = true;
        TxtWidth.Text = _origWidth.ToString();
        TxtHeight.Text = _origHeight.ToString();
        CmbResizeMode.SelectedIndex = 0; // ByMaxDimension
        CmbFormat.SelectedIndex = 0;     // JPEG
        _suppressDimensionSync = false;

        string srcDir = Path.GetDirectoryName(currentEntry.FullPath) ?? "";
        TxtBatchOutFolder.Text = Path.Combine(srcDir, "resized");

        if (startInBatchMode && allEntries.Count > 1)
            RadBatch.IsChecked = true;

        _estimateDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _estimateDebounce.Tick += (_, _) =>
        {
            _estimateDebounce.Stop();
            _ = RunEstimateAsync();
        };

        UpdateModePanels();
        _estimateDebounce.Start();
    }

    private ResizeOptions BuildOptions()
    {
        string modeTag = (CmbResizeMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ByMaxDimension";
        string fmtTag = (CmbFormat.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Jpeg";

        return new ResizeOptions
        {
            Mode = Enum.TryParse<ResizeMode>(modeTag, out var m) ? m : ResizeMode.ByMaxDimension,
            Width = int.TryParse(TxtWidth.Text, out int w) ? Math.Max(1, w) : _origWidth,
            Height = int.TryParse(TxtHeight.Text, out int h) ? Math.Max(1, h) : _origHeight,
            KeepAspectRatio = ChkKeepAspect.IsChecked == true,
            Percent = int.TryParse(TxtPercent.Text, out int pct) ? Math.Clamp(pct, 1, 400) : 50,
            MaxDimension = int.TryParse(TxtMaxDim.Text, out int md) ? Math.Max(16, md) : 1920,
            Format = Enum.TryParse<ResizeOutputFormat>(fmtTag, out var f) ? f : ResizeOutputFormat.Jpeg,
            Quality = (int)Math.Round(SldQuality.Value),
            UseTargetFileSize = ChkTargetSize.IsChecked == true,
            TargetFileSizeKB = int.TryParse(TxtTargetKB.Text, out int kb) ? Math.Max(10, kb) : 500,
            StripMetadata = ChkStripExif.IsChecked == true
        };
    }

    private void UpdateModePanels()
    {
        if (PnlMaxDim is null) return;
        string modeTag = (CmbResizeMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ByMaxDimension";
        PnlMaxDim.IsVisible = modeTag == "ByMaxDimension";
        PnlPixels.IsVisible = modeTag == "ByPixels";
        PnlPercent.IsVisible = modeTag == "ByPercent";

        bool isBatch = RadBatch.IsChecked == true;
        PnlSingleSave.IsVisible = !isBatch;
        PnlBatchSave.IsVisible = isBatch;
        BtnExecute.Content = isBatch ? $"일괄 변환 시작 ({_allEntries.Count}장)" : "저장 실행";
    }

    private void TriggerEstimate()
    {
        if (_estimateDebounce is null || _suppressDimensionSync) return;
        TxtEstimate.Text = "예상 용량 계산 중...";
        _estimateDebounce.Stop();
        _estimateDebounce.Start();
    }

    private async Task RunEstimateAsync()
    {
        _estimateCts?.Cancel();
        _estimateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _estimateCts = cts;

        try
        {
            var opt = BuildOptions();
            var res = await ImageResizeService.EstimateSizeAsync(_currentEntry.FullPath, opt, cts.Token);
            if (cts.Token.IsCancellationRequested) return;

            string origStr = ExifService.FormatFileSize(res.OriginalBytes);
            string newStr = ExifService.FormatFileSize(res.EstimatedBytes);
            string diffStr = res.SavedPercent >= 0
                ? $"-{res.SavedPercent:F1}% 절감"
                : $"+{Math.Abs(res.SavedPercent):F1}% 증가";
            string qNote = opt.UseTargetFileSize ? $" (자동 품질 {res.UsedQuality}%)" : "";

            TxtEstimate.Text = $"{_origWidth}×{_origHeight} ({origStr})  →  {res.OutputWidth}×{res.OutputHeight} ({newStr}, {diffStr}){qNote}";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TxtEstimate.Text = $"계산 오류: {ex.Message}";
        }
    }

    private void Scope_Changed(object? sender, RoutedEventArgs e) => UpdateModePanels();

    private void Option_Changed(object? sender, RoutedEventArgs e)
    {
        UpdateModePanels();
        TriggerEstimate();
    }

    private void OptionText_Changed(object? sender, TextChangedEventArgs e) => TriggerEstimate();

    private void SldQuality_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (TxtQualityValue is not null)
            TxtQualityValue.Text = $"{Math.Round(e.NewValue)}%";
        TriggerEstimate();
    }

    private void ChkTargetSize_Changed(object? sender, RoutedEventArgs e)
    {
        if (TxtTargetKB is null) return;
        bool useTarget = ChkTargetSize.IsChecked == true;
        TxtTargetKB.IsEnabled = useTarget;
        SldQuality.IsEnabled = !useTarget;
        TriggerEstimate();
    }

    private void TxtWidth_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_suppressDimensionSync || ChkKeepAspect is null) return;
        if (ChkKeepAspect.IsChecked == true && int.TryParse(TxtWidth.Text, out int w) && w > 0)
        {
            _suppressDimensionSync = true;
            TxtHeight.Text = Math.Max(1, (int)Math.Round(w * (_origHeight / (double)_origWidth))).ToString();
            _suppressDimensionSync = false;
        }
        TriggerEstimate();
    }

    private void TxtHeight_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_suppressDimensionSync || ChkKeepAspect is null) return;
        if (ChkKeepAspect.IsChecked == true && int.TryParse(TxtHeight.Text, out int h) && h > 0)
        {
            _suppressDimensionSync = true;
            TxtWidth.Text = Math.Max(1, (int)Math.Round(h * (_origWidth / (double)_origHeight))).ToString();
            _suppressDimensionSync = false;
        }
        TriggerEstimate();
    }

    private void Preset_Fhd(object? sender, RoutedEventArgs e) => ApplyMaxDimPreset(1920);
    private void Preset_Web(object? sender, RoutedEventArgs e) => ApplyMaxDimPreset(1280);
    private void Preset_Blog(object? sender, RoutedEventArgs e) => ApplyMaxDimPreset(800);

    private void ApplyMaxDimPreset(int px)
    {
        _suppressDimensionSync = true;
        CmbResizeMode.SelectedIndex = 0; // ByMaxDimension
        TxtMaxDim.Text = px.ToString();
        _suppressDimensionSync = false;
        UpdateModePanels();
        TriggerEstimate();
    }

    private void Preset_Half(object? sender, RoutedEventArgs e)
    {
        _suppressDimensionSync = true;
        CmbResizeMode.SelectedIndex = 2; // ByPercent
        TxtPercent.Text = "50";
        _suppressDimensionSync = false;
        UpdateModePanels();
        TriggerEstimate();
    }

    private void Preset_Original(object? sender, RoutedEventArgs e)
    {
        _suppressDimensionSync = true;
        CmbResizeMode.SelectedIndex = 3; // KeepOriginal
        _suppressDimensionSync = false;
        UpdateModePanels();
        TriggerEstimate();
    }

    private void BtnRecalc_Click(object? sender, RoutedEventArgs e) => _ = RunEstimateAsync();

    private async void BtnPickBatchFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "일괄 변환 결과 저장 폴더 선택",
            AllowMultiple = false
        });
        if (folders.Count > 0)
        {
            string? path = folders[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                TxtBatchOutFolder.Text = path;
        }
    }

    private async void BtnExecute_Click(object? sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        _isRunning = true;
        BtnExecute.IsEnabled = false;
        BtnCancel.Content = "취소";

        _processCts = new CancellationTokenSource();
        var opt = BuildOptions();

        try
        {
            if (RadBatch.IsChecked == true)
            {
                string outFolder = (TxtBatchOutFolder.Text ?? "").Trim();
                if (string.IsNullOrEmpty(outFolder))
                {
                    TxtFooterStatus.Text = "저장할 폴더 경로를 입력해 주세요.";
                    return;
                }

                PrgBatch.IsVisible = true;
                TxtBatchStatus.IsVisible = true;
                PrgBatch.Value = 0;

                var paths = _allEntries.Select(x => x.FullPath).ToList();
                var progress = new Progress<BatchProgressInfo>(p =>
                {
                    PrgBatch.Value = p.Total > 0 ? (double)p.Completed / p.Total * 100.0 : 0;
                    double savedPct = p.TotalOriginalBytes > 0
                        ? (1.0 - (double)p.TotalOutputBytes / p.TotalOriginalBytes) * 100.0
                        : 0;
                    TxtBatchStatus.Text = $"처리 중: {p.Completed} / {p.Total} ({p.CurrentFileName}) — 절감: {savedPct:F1}%";
                });

                var final = await ImageResizeService.ProcessBatchAsync(paths, outFolder, opt, progress, _processCts.Token);
                string inSize = ExifService.FormatFileSize(final.TotalOriginalBytes);
                string outSize = ExifService.FormatFileSize(final.TotalOutputBytes);
                double totalSaved = final.TotalOriginalBytes > 0
                    ? (1.0 - (double)final.TotalOutputBytes / final.TotalOriginalBytes) * 100.0
                    : 0;

                TxtBatchStatus.Text = $"✅ 완료! {final.Completed}장 처리 ({inSize} → {outSize}, {totalSaved:F1}% 절감)";
                TxtFooterStatus.Text = $"저장 위치: {outFolder}";
                SavedOutputPath = outFolder;
            }
            else
            {
                string ext = ImageResizeService.GetTargetExtension(_currentEntry.FullPath, opt.Format);
                string dir = Path.GetDirectoryName(_currentEntry.FullPath) ?? "";
                string baseName = Path.GetFileNameWithoutExtension(_currentEntry.FullPath);

                string destPath;
                if (RadOverwrite.IsChecked == true)
                {
                    destPath = Path.Combine(dir, baseName + ext);
                    OverwroteOriginal = string.Equals(destPath, _currentEntry.FullPath, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    destPath = Path.Combine(dir, $"{baseName}_resized{ext}");
                    int idx = 1;
                    while (File.Exists(destPath))
                        destPath = Path.Combine(dir, $"{baseName}_resized_{idx++}{ext}");
                }

                TxtFooterStatus.Text = "변환 및 저장 중...";
                var res = await ImageResizeService.ProcessSingleAsync(_currentEntry.FullPath, destPath, opt, _processCts.Token);
                SavedOutputPath = destPath;
                TxtFooterStatus.Text = $"✅ 저장 완료: {Path.GetFileName(destPath)} ({ExifService.FormatFileSize(res.EstimatedBytes)}, -{res.SavedPercent:F1}%)";
                Close(true);
            }
        }
        catch (OperationCanceledException)
        {
            TxtFooterStatus.Text = "작업이 취소되었습니다.";
        }
        catch (Exception ex)
        {
            TxtFooterStatus.Text = $"오류: {ex.Message}";
        }
        finally
        {
            _isRunning = false;
            BtnExecute.IsEnabled = true;
            BtnCancel.Content = "닫기";
            _processCts?.Dispose();
            _processCts = null;
        }
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e)
    {
        if (_isRunning)
        {
            _processCts?.Cancel();
            return;
        }
        _estimateCts?.Cancel();
        Close(SavedOutputPath is not null);
    }
}
