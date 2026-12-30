using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;

namespace FlashView.Models;

public sealed class ImageEntry : INotifyPropertyChanged
{
    public string FullPath { get; }
    public string FileName { get; }
    public string Extension { get; }
    public long FileSize { get; }
    public DateTime LastWriteTime { get; }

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
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
