using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace CoreFan.Models;

public sealed class RecentClipViewModel : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;
    private string _badgeText;

    public string FilePath { get; }
    public string FileName { get; }
    public string DisplayTitle { get; }
    public string SizeText { get; }
    public DateTime LastWriteUtc { get; }
    public long FileLength { get; }

    public RecentClipViewModel(FileInfo fi)
    {
        FilePath = fi.FullName;
        FileName = fi.Name;
        LastWriteUtc = fi.LastWriteTimeUtc;
        FileLength = fi.Length;
        DisplayTitle = FormatFriendlyTitle(Path.GetFileNameWithoutExtension(fi.Name), fi.LastWriteTime);
        SizeText = fi.Length >= 1024 * 1024
            ? $"{fi.Length / (1024.0 * 1024.0):0.0} MB"
            : $"{Math.Max(1, fi.Length / 1024.0):0} KB";
        _badgeText = SizeText;
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => SetField(ref _thumbnail, value);
    }

    public string BadgeText
    {
        get => _badgeText;
        set => SetField(ref _badgeText, value);
    }

    private static string FormatFriendlyTitle(string stem, DateTime writeTime)
    {
        // Convert "2026-12-18_14-25-30" -> "12-18 14:25:30"
        if (stem.Length >= 19 && stem[4] == '-' && stem[7] == '-' && stem[10] == '_' && stem[13] == '-' && stem[16] == '-')
        {
            return $"{stem[5..10]} {stem[11..13]}:{stem[14..16]}:{stem[17..19]}";
        }
        return stem.Length > 20 ? $"{writeTime:MM-dd HH:mm} · {stem[..12]}…" : stem;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
