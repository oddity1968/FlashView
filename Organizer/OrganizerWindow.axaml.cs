using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FlashView.Services;

namespace FlashView.Organizer;

public partial class OrganizerWindow : Window
{
    private readonly Func<IReadOnlyList<string>, string, Task>? _openInMainViewer;
    private readonly ThumbnailCacheService _thumbCache = new();
    private List<OrganizerItem> _allItems = [];
    private List<OrganizerItem> _activeGroupItems = [];
    private string _activeCategory = "";
    private CancellationTokenSource? _scanCts;

    public static readonly StyledProperty<bool> IsDeleteGroupActiveProperty =
        AvaloniaProperty.Register<OrganizerWindow, bool>(nameof(IsDeleteGroupActive));

    public bool IsDeleteGroupActive
    {
        get => GetValue(IsDeleteGroupActiveProperty);
        set => SetValue(IsDeleteGroupActiveProperty, value);
    }

    public OrganizerWindow() : this(null) { }

    public OrganizerWindow(Func<IReadOnlyList<string>, string, Task>? openInMainViewer)
    {
        InitializeComponent();
        _openInMainViewer = openInMainViewer;
        Closing += (_, _) =>
        {
            _scanCts?.Cancel();
            _thumbCache.Dispose();
        };
    }

    private uint GetThreshold() => (uint)Math.Clamp((int)Math.Round(SldThreshold.Value), 0, 12);

    #region Folder Scan & Live Re-classification

    private async void BtnScanFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "정리할 원본 사진 폴더 선택 (하위 폴더 포함 스캔)",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;

        string? picked = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(picked)) return;

        await RunScanAsync(picked);
    }

    public async Task RunScanAsync(string folderPath)
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        _thumbCache.Clear();
        BtnScanFolder.IsEnabled = false;
        BtnCancelScan.IsVisible = true;
        TxtScannedFolder.Text = folderPath;
        TxtScannedFolder.IsVisible = true;
        PnlProgress.IsVisible = true;
        PrgScan.Value = 0;
        TxtProgress.Text = "파일 목록 수집 중...";

        var progress = new Progress<ScanProgress>(p =>
        {
            PrgScan.Value = p.Total > 0 ? (double)p.Scanned / p.Total * 100.0 : 0;
            TxtProgress.Text = $"스캔 중… {p.Scanned:N0} / {p.Total:N0}";
        });

        try
        {
            var scanned = await PhotoScanner.ScanAsync(folderPath, progress, cts.Token);
            _allItems = scanned;
            ReclassifyAndRefreshGroups(preserveActiveCategory: false);
            EmptyHintPanel.IsVisible = _allItems.Count == 0;
            if (_allItems.Count == 0)
                TxtActiveGroupTitle.Text = "지원하는 사진/영상이 없습니다.";
        }
        catch (OperationCanceledException)
        {
            TxtProgress.Text = "스캔이 중지되었습니다.";
        }
        catch (Exception ex)
        {
            TxtActiveGroupTitle.Text = $"스캔 오류: {ex.Message}";
        }
        finally
        {
            BtnScanFolder.IsEnabled = true;
            BtnCancelScan.IsVisible = false;
            PnlProgress.IsVisible = false;
        }
    }

    private void BtnCancelScan_Click(object? sender, RoutedEventArgs e) => _scanCts?.Cancel();

    private void SldThreshold_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (TxtThresholdVal is not null)
            TxtThresholdVal.Text = $"{(int)Math.Round(e.NewValue)}";
        if (_allItems.Count > 0)
            ReclassifyAndRefreshGroups(preserveActiveCategory: true);
    }

    private void ReclassifyAndRefreshGroups(bool preserveActiveCategory)
    {
        string prevCategory = _activeCategory;
        PhotoClassifier.Classify(_allItems, GetThreshold(), largeVideoMb: 500);

        var summaries = PhotoClassifier.SummarizeGroups(_allItems);
        GroupsList.ItemsSource = summaries;

        if (summaries.Count == 0)
        {
            _activeCategory = "";
            _activeGroupItems = [];
            RebuildGridRows();
            TrashFooter.IsVisible = false;
            PnlSelectButtons.IsVisible = false;
            return;
        }

        var target = preserveActiveCategory
            ? summaries.FirstOrDefault(g => g.Category == prevCategory) ?? summaries[0]
            : summaries[0];

        GroupsList.SelectedItem = target;
        LoadCategory(target.Category);
    }

    #endregion

    #region Group Selection & Virtualized Grid

    private void GroupsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (GroupsList.SelectedItem is OrganizerGroupSummary g && g.Category != _activeCategory)
        {
            LoadCategory(g.Category);
        }
    }

    private void LoadCategory(string category)
    {
        _activeCategory = category;
        bool isDel = category.StartsWith("_삭제후보", StringComparison.Ordinal);
        IsDeleteGroupActive = isDel;

        _activeGroupItems = _allItems.Where(i => i.Category == category).ToList();
        long totalBytes = _activeGroupItems.Sum(i => i.Size);

        TxtActiveGroupTitle.Text = category.Replace("_삭제후보/", "🗑 ", StringComparison.Ordinal);
        TxtActiveGroupSub.Text = $"{_activeGroupItems.Count:N0}개 · {ExifService.FormatFileSize(totalBytes)}";

        foreach (var it in _activeGroupItems)
        {
            it.IsChecked = isDel;
        }

        PnlSelectButtons.IsVisible = isDel && _activeGroupItems.Count > 0;
        TrashFooter.IsVisible = isDel && _activeGroupItems.Count > 0;
        EmptyHintPanel.IsVisible = _activeGroupItems.Count == 0;

        UpdateCheckedSummary();
        RebuildGridRows();
    }

    private void GridRowsList_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_activeGroupItems.Count > 0)
            RebuildGridRows();
    }

    private void RebuildGridRows()
    {
        if (_activeGroupItems.Count == 0)
        {
            GridRowsList.ItemsSource = null;
            return;
        }

        double availW = Math.Max(216, GridRowsList.Bounds.Width - 48);
        int cols = Math.Max(1, (int)(availW / 216));

        var rows = new List<OrganizerItem[]>(_activeGroupItems.Count / cols + 1);
        for (int i = 0; i < _activeGroupItems.Count; i += cols)
        {
            int count = Math.Min(cols, _activeGroupItems.Count - i);
            var row = new OrganizerItem[count];
            for (int j = 0; j < count; j++)
                row[j] = _activeGroupItems[i + j];
            rows.Add(row);
        }

        GridRowsList.ItemsSource = rows;
    }

    private void ItemCard_Attached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control ctrl && ctrl.DataContext is OrganizerItem item && item.IsImage && item.Thumbnail is null)
        {
            // Fast async thumbnail generation
            _ = Task.Run(() =>
            {
                var bmp = ImageDecoderService.DecodeThumbnail(item.Path, 200);
                if (bmp is not null)
                {
                    Dispatcher.UIThread.Post(() => item.Thumbnail = bmp, DispatcherPriority.Background);
                }
            });
        }
    }

    private async void ItemCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Ignore clicks that originated inside the CheckBox itself
        if (e.Source is Control src && (src is CheckBox || src.Parent is CheckBox))
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (sender is Control ctrl && ctrl.DataContext is OrganizerItem item)
        {
            if (item.IsImage && _openInMainViewer is not null)
            {
                var imagePaths = _activeGroupItems
                    .Where(x => x.IsImage)
                    .Select(x => x.Path)
                    .ToList();
                await _openInMainViewer(imagePaths, item.Path);
            }
            else if (item.IsVideo && File.Exists(item.Path))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
                }
                catch { }
            }
        }
    }

    #endregion

    #region Safe Trash Selection & Confirmation Flow

    private void ItemCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateCheckedSummary();
    }

    private void BtnSelectAll_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var it in _activeGroupItems) it.IsChecked = true;
        UpdateCheckedSummary();
    }

    private void BtnUnselectAll_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var it in _activeGroupItems) it.IsChecked = false;
        UpdateCheckedSummary();
    }

    private void UpdateCheckedSummary()
    {
        if (!IsDeleteGroupActive) return;
        int count = 0;
        long bytes = 0;
        foreach (var it in _activeGroupItems)
        {
            if (it.IsChecked)
            {
                count++;
                bytes += it.Size;
            }
        }
        TxtCheckedSummary.Text = $"선택 {count:N0}개 · 절약 용량 {ExifService.FormatFileSize(bytes)}";
        BtnMoveToTrash.IsEnabled = count > 0;
    }

    private void BtnMoveToTrash_Click(object? sender, RoutedEventArgs e)
    {
        var targets = _activeGroupItems.Where(i => i.IsChecked).ToList();
        if (targets.Count == 0) return;

        long totalBytes = targets.Sum(i => i.Size);
        TxtConfirmTrashDetail.Text =
            $"선택한 {targets.Count:N0}개 파일 (총 {ExifService.FormatFileSize(totalBytes)})을 휴지통으로 이동할까요?";
        ConfirmTrashOverlay.IsVisible = true;
    }

    private void BtnCancelTrash_Click(object? sender, RoutedEventArgs e) => ConfirmTrashOverlay.IsVisible = false;

    private async void BtnConfirmTrash_Click(object? sender, RoutedEventArgs e)
    {
        ConfirmTrashOverlay.IsVisible = false;
        var targets = _activeGroupItems.Where(i => i.IsChecked).ToList();
        if (targets.Count == 0) return;

        BtnMoveToTrash.IsEnabled = false;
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
                }
                catch
                {
                    // Skip files locked by another app
                }
            }
        });

        _allItems.RemoveAll(it => movedPaths.Contains(it.Path));

        // Refresh summaries without re-running classification so remaining delete candidates stay coherent
        var summaries = PhotoClassifier.SummarizeGroups(_allItems);
        GroupsList.ItemsSource = summaries;

        var stillExists = summaries.FirstOrDefault(g => g.Category == _activeCategory) ?? summaries.FirstOrDefault();
        if (stillExists is not null)
        {
            GroupsList.SelectedItem = stillExists;
            LoadCategory(stillExists.Category);
        }
        else
        {
            _activeCategory = "";
            _activeGroupItems = [];
            RebuildGridRows();
            TrashFooter.IsVisible = false;
            PnlSelectButtons.IsVisible = false;
            EmptyHintPanel.IsVisible = _allItems.Count == 0;
        }
    }

    #endregion
}
