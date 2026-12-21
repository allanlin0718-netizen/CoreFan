using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CoreFan.Services;

namespace CoreFan;

public partial class VideoPlayerWindow : Window
{
    private string _filePath;
    private readonly DispatcherTimer _uiTimer;
    private bool _isPlaying;
    private bool _isDraggingSlider;
    private bool _suppressSliderEvent;
    private bool _isFullScreen;
    private WindowState _prevWindowState = WindowState.Normal;
    private DateTime _lastStageClickUtc = DateTime.MinValue;

    public string CurrentFilePath => _filePath;

    public VideoPlayerWindow(string filePath)
    {
        _filePath = filePath;
        InitializeComponent();

        SourceInitialized += (_, _) => ThemeService.ApplyWindowTitleBarTheme(this, ThemeService.IsLightTheme);
        StateChanged += (_, _) => SyncPlayerChromeBorder();
        ThemeService.ThemeChanged += OnThemeChanged;
        Loaded += OnLoaded;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _uiTimer.Tick += (_, _) => SyncTimelineFromPlayer();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadFileInternal(_filePath);
    }

    public void LoadAndPlay(string filePath)
    {
        _filePath = filePath;
        if (IsLoaded)
            LoadFileInternal(filePath);
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void LoadFileInternal(string filePath)
    {
        _uiTimer.Stop();
        try
        {
            Player.Stop();
            Player.Close();
            Player.Source = null;
        }
        catch { }

        _suppressSliderEvent = true;
        TimelineSlider.Value = 0;
        _suppressSliderEvent = false;
        TimeText.Text = "00:00 / 00:00";

        var fi = new FileInfo(filePath);
        FileNameText.Text = fi.Name;
        Title = $"CoreFan 播放器 · {fi.Name}";
        if (fi.Exists)
        {
            string sizeStr = fi.Length >= 1024 * 1024
                ? $"{fi.Length / (1024.0 * 1024.0):0.0} MB"
                : $"{Math.Max(1, fi.Length / 1024.0):0} KB";
            FileInfoText.Text = $"{sizeStr} · {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}";
            Player.Source = new Uri(filePath, UriKind.Absolute);
            Play();
        }
        else
        {
            ErrorOverlay.Visibility = Visibility.Visible;
            ErrorText.Text = "文件不存在或已被移动";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        ThemeService.ThemeChanged -= OnThemeChanged;
        _uiTimer.Stop();
        try
        {
            Player.Stop();
            Player.Close();
            Player.Source = null;
        }
        catch { }
        base.OnClosing(e);
    }

    private void Play()
    {
        try
        {
            ErrorOverlay.Visibility = Visibility.Collapsed;
            Player.Play();
            _isPlaying = true;
            PlayPauseBtn.Content = "⏸ 暂停";
            _uiTimer.Start();
        }
        catch { }
    }

    private void Pause()
    {
        try
        {
            Player.Pause();
            _isPlaying = false;
            PlayPauseBtn.Content = "▶ 播放";
        }
        catch { }
    }

    private void TogglePlayPause()
    {
        if (_isPlaying) Pause();
        else Play();
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan)
        {
            TimelineSlider.Maximum = Math.Max(0.1, Player.NaturalDuration.TimeSpan.TotalSeconds);
            SyncTimelineFromPlayer();
        }
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        Pause();
        Player.Position = TimeSpan.Zero;
        SyncTimelineFromPlayer();
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _uiTimer.Stop();
        _isPlaying = false;
        PlayPauseBtn.Content = "▶ 播放";
        ErrorOverlay.Visibility = Visibility.Visible;
        ErrorText.Text = $"内置解码失败：{e.ErrorException?.Message ?? "未知格式"}";
    }

    private void SyncTimelineFromPlayer()
    {
        if (_isDraggingSlider || !Player.NaturalDuration.HasTimeSpan) return;

        var pos = Player.Position;
        var total = Player.NaturalDuration.TimeSpan;

        _suppressSliderEvent = true;
        TimelineSlider.Maximum = Math.Max(0.1, total.TotalSeconds);
        TimelineSlider.Value = Math.Clamp(pos.TotalSeconds, 0, TimelineSlider.Maximum);
        _suppressSliderEvent = false;

        TimeText.Text = $"{FormatTime(pos)} / {FormatTime(total)}";
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void OnTimelineDragStarted(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = true;
    }

    private void OnTimelineDragCompleted(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSlider = false;
        SeekToSeconds(TimelineSlider.Value);
    }

    private void OnTimelineValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvent || Player is null || !Player.NaturalDuration.HasTimeSpan) return;

        var total = Player.NaturalDuration.TimeSpan;
        var pos = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0, total.TotalSeconds));
        TimeText.Text = $"{FormatTime(pos)} / {FormatTime(total)}";

        if (_isDraggingSlider || TimelineSlider.IsMouseCaptureWithin || TimelineSlider.IsMouseOver)
            Player.Position = pos;
    }

    private void SeekToSeconds(double seconds)
    {
        if (!Player.NaturalDuration.HasTimeSpan) return;
        double clamped = Math.Clamp(seconds, 0, Player.NaturalDuration.TimeSpan.TotalSeconds);
        Player.Position = TimeSpan.FromSeconds(clamped);
        SyncTimelineFromPlayer();
    }

    private void OnSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Player is null || SpeedCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string s) return;
        if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ratio))
            Player.SpeedRatio = ratio;
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Player is not null)
            Player.Volume = Math.Clamp(e.NewValue, 0, 1);
    }

    private void OnStageMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var now = DateTime.UtcNow;
        if (e.ClickCount == 2 || (now - _lastStageClickUtc).TotalMilliseconds < 280)
        {
            _lastStageClickUtc = DateTime.MinValue;
            TogglePlayPause(); // Revert first click's pause/play toggle
            ToggleFullScreen();
            return;
        }
        _lastStageClickUtc = now;
        TogglePlayPause();
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _prevWindowState = WindowState;
            TopBar.Visibility = Visibility.Collapsed;
            WindowState = WindowState.Maximized;
            FullScreenBtn.Content = "退出全屏";
            _isFullScreen = true;
        }
        else
        {
            TopBar.Visibility = Visibility.Visible;
            WindowState = _prevWindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            FullScreenBtn.Content = "全屏 (F11)";
            _isFullScreen = false;
        }
        SyncPlayerChromeBorder();
    }

    private void SyncPlayerChromeBorder()
    {
        bool max = WindowState == WindowState.Maximized;
        PlayerRootBorder.Padding = max ? new Thickness(7) : new Thickness(0);
        PlayerRootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaxRestoreClick(object sender, RoutedEventArgs e)
    {
        if (_isFullScreen)
        {
            ToggleFullScreen();
            return;
        }
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            TogglePlayPause();
            e.Handled = true;
        }
        else if (e.Key == Key.Left)
        {
            SeekToSeconds(Player.Position.TotalSeconds - 5);
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            SeekToSeconds(Player.Position.TotalSeconds + 5);
            e.Handled = true;
        }
        else if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_isFullScreen) ToggleFullScreen();
            else Close();
            e.Handled = true;
        }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_filePath)) return;
        Pause();
        try
        {
            Process.Start(new ProcessStartInfo(_filePath) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnLocateFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_filePath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_filePath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";

    private void OnThemeChanged(bool isLight)
    {
        Dispatcher.BeginInvoke(() => ThemeService.ApplyWindowTitleBarTheme(this, isLight));
    }
}
