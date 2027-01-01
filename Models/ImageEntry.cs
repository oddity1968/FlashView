using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace FlashView.Models;

public sealed class ImageEntry : INotifyPropertyChanged
{
    public string FullPath { get; }
    public string FileName { get; }
    public string Extension { get; }
    public long FileSize { get; }
    public DateTime LastWriteTime { get; }
    public bool IsArchiveEntry { get; }
    public string? ArchivePath { get; }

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

    private static readonly IBrush SelectedBorderBrush = new SolidColorBrush(Color.Parse("#6366F1"));
    public IBrush SelectionBorderBrush => _isSelected ? SelectedBorderBrush : Brushes.Transparent;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectionBorderBrush));
            }
        }
    }

    public ImageEntry(FileInfo info)
    {
        FullPath = info.FullName;
        FileName = info.Name;
        Extension = info.Extension.ToUpperInvariant().TrimStart('.');
        FileSize = info.Length;
        LastWriteTime = info.LastWriteTime;
        IsArchiveEntry = false;
        ArchivePath = null;
    }

    public ImageEntry(
        string fullPath,
        string fileName,
        string extension,
        long fileSize,
        DateTime lastWriteTime,
        bool isArchiveEntry = false,
        string? archivePath = null)
    {
        FullPath = fullPath;
        FileName = fileName;
        Extension = extension;
        FileSize = fileSize;
        LastWriteTime = lastWriteTime;
        IsArchiveEntry = isArchiveEntry;
        ArchivePath = archivePath;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
