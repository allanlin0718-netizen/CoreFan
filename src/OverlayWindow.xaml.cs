using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CoreFan.Models;
using CoreFan.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace CoreFan;

public partial class OverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    // 100% Opaque Solid Ink Brushes (never fade when background opacity changes!)
    private static readonly WpfBrush DarkNormal = Freeze(new SolidColorBrush(WpfColor.FromRgb(244, 247, 251)));
    private static readonly WpfBrush DarkWarm = Freeze(new SolidColorBrush(WpfColor.FromRgb(226, 185, 118)));
    private static readonly WpfBrush DarkHot = Freeze(new SolidColorBrush(WpfColor.FromRgb(228, 130, 130)));
    private static readonly WpfBrush DarkMuted = Freeze(new SolidColorBrush(WpfColor.FromRgb(166, 178, 192)));
    private static readonly WpfBrush DarkLabel = Freeze(new SolidColorBrush(WpfColor.FromRgb(176, 190, 206)));
    private static readonly WpfBrush DarkSub = Freeze(new SolidColorBrush(WpfColor.FromRgb(210, 222, 234)));
    private static readonly WpfBrush DarkSep = Freeze(new SolidColorBrush(WpfColor.FromArgb(110, 148, 163, 184)));

    private static readonly WpfBrush LightNormal = Freeze(new SolidColorBrush(WpfColor.FromRgb(22, 30, 41)));
    private static readonly WpfBrush LightWarm = Freeze(new SolidColorBrush(WpfColor.FromRgb(168, 102, 16)));
    private static readonly WpfBrush LightHot = Freeze(new SolidColorBrush(WpfColor.FromRgb(186, 52, 52)));
    private static readonly WpfBrush LightMuted = Freeze(new SolidColorBrush(WpfColor.FromRgb(84, 98, 115)));
    private static readonly WpfBrush LightLabel = Freeze(new SolidColorBrush(WpfColor.FromRgb(71, 85, 105)));
    private static readonly WpfBrush LightSub = Freeze(new SolidColorBrush(WpfColor.FromRgb(45, 76, 108)));
    private static readonly WpfBrush LightSep = Freeze(new SolidColorBrush(WpfColor.FromArgb(115, 100, 116, 139)));

    private static readonly WpfBrush BorderDraggable = Freeze(new SolidColorBrush(WpfColor.FromRgb(110, 146, 178)));

    private HardwareSnapshot? _lastSnapshot;
    private bool _isDraggable;
    private bool _handleReady;
    private bool _useLightInk;
    private double _bgOpacity = 0.42;

    public event Action<double, double>? PositionCommitted;

    public OverlayWindow(AppConfig config)
    {
        InitializeComponent();

        var (clampedLeft, clampedTop) = ClampToVirtualScreen(config.OverlayLeft, config.OverlayTop);
        Left = clampedLeft;
        Top = clampedTop;
        ApplyDisplaySettings(config);

        SourceInitialized += (_, _) =>
        {
            _handleReady = true;
            ApplyWindowStyles();
        };
    }

    public void ApplyDisplaySettings(AppConfig config)
    {
        _bgOpacity = Math.Clamp(config.OverlayOpacity, 0.0, 0.95);
        UpdateBackgroundAndBorder();

        bool showFps = config.OverlayShowFps;
        bool showCpu = config.OverlayShowCpu;
        bool showGpu = config.OverlayShowGpu;
        bool showRam = config.OverlayShowRam;

        FpsGroup.Visibility = showFps ? Visibility.Visible : Visibility.Collapsed;
        CpuGroup.Visibility = showCpu ? Visibility.Visible : Visibility.Collapsed;
        GpuGroup.Visibility = showGpu ? Visibility.Visible : Visibility.Collapsed;
        RamGroup.Visibility = showRam ? Visibility.Visible : Visibility.Collapsed;

        // Show dividers only between visible sections
        SepAfterFps.Visibility = (showFps && (showCpu || showGpu || showRam)) ? Visibility.Visible : Visibility.Collapsed;
        SepAfterCpu.Visibility = (showCpu && (showGpu || showRam)) ? Visibility.Visible : Visibility.Collapsed;
        SepAfterGpu.Visibility = (showGpu && showRam) ? Visibility.Visible : Visibility.Collapsed;

        bool anyVisible = showFps || showCpu || showGpu || showRam;
        EmptyFallbackText.Visibility = anyVisible ? Visibility.Collapsed : Visibility.Visible;

        if (_lastSnapshot is not null)
            UpdateSnapshot(_lastSnapshot);
    }

    public void ResetPosition(double left = 24, double top = 20)
    {
        var (clampedLeft, clampedTop) = ClampToVirtualScreen(left, top);
        Left = clampedLeft;
        Top = clampedTop;
        PositionCommitted?.Invoke(Left, Top);
    }

    public void SetDraggableMode(bool canDrag)
    {
        _isDraggable = canDrag;
        DragGripText.Visibility = canDrag ? Visibility.Visible : Visibility.Collapsed;
        HitGrid.Cursor = canDrag ? System.Windows.Input.Cursors.SizeAll : System.Windows.Input.Cursors.Arrow;
        HitGrid.ToolTip = canDrag ? "按住可拖动位置 · 关闭主界面后自动鼠标穿透" : null;
        UpdateBackgroundAndBorder();

        if (_handleReady)
            ApplyWindowStyles();
    }

    private void UpdateBackgroundAndBorder()
    {
        bool isLightTheme = ThemeService.IsLightTheme;
        _useLightInk = !isLightTheme;

        // Pure background plate opacity (0% = truly 0% transparent plate, never touches text layer!)
        byte bgA = (byte)Math.Round(Math.Clamp(_bgOpacity, 0.0, 0.95) * 255);
        var bg = new SolidColorBrush(isLightTheme
            ? WpfColor.FromArgb(bgA, 248, 250, 253)
            : WpfColor.FromArgb(bgA, 19, 22, 27));
        bg.Freeze();
        RootBorder.Background = bg;

        if (_isDraggable)
        {
            RootBorder.BorderBrush = BorderDraggable;
        }
        else if (_bgOpacity < 0.04)
        {
            RootBorder.BorderBrush = System.Windows.Media.Brushes.Transparent;
        }
        else
        {
            byte borderA = (byte)Math.Round(Math.Clamp(_bgOpacity * 0.85, 0.08, 0.8) * 255);
            var bd = new SolidColorBrush(isLightTheme
                ? WpfColor.FromArgb(borderA, 192, 203, 217)
                : WpfColor.FromArgb(borderA, 56, 68, 86));
            bd.Freeze();
            RootBorder.BorderBrush = bd;
        }

        // Foreground text colors stay 100% constant & 100% opaque across the entire 0%-95% background slider!
        WpfBrush lbl = _useLightInk ? DarkLabel : LightLabel;
        WpfBrush sub = _useLightInk ? DarkSub : LightSub;
        WpfBrush sep = _useLightInk ? DarkSep : LightSep;

        HudFpsLabel.Foreground = lbl;
        HudCpuLabel.Foreground = lbl;
        HudGpuLabel.Foreground = lbl;
        HudRamLabel.Foreground = lbl;
        EmptyFallbackText.Foreground = lbl;

        HudLowText.Foreground = sub;
        HudCpuClockText.Foreground = sub;
        HudGpuLoadText.Foreground = sub;
        HudGpuVramText.Foreground = sub;
        HudRamText.Foreground = _useLightInk ? DarkNormal : LightNormal;

        HudRecDotText.Foreground = _useLightInk ? DarkHot : LightHot;
        HudRecTimeText.Foreground = _useLightInk ? DarkHot : LightHot;

        SepAfterRec.Background = sep;
        SepAfterFps.Background = sep;
        SepAfterCpu.Background = sep;
        SepAfterGpu.Background = sep;
    }

    public void UpdateRecordingStatus(bool isRecording, TimeSpan elapsed)
    {
        if (isRecording)
        {
            RecGroup.Visibility = Visibility.Visible;
            HudRecTimeText.Text = elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
                : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
        else if (RecGroup.Visibility != Visibility.Collapsed)
        {
            RecGroup.Visibility = Visibility.Collapsed;
        }
    }

    public void UpdateSnapshot(HardwareSnapshot snap)
    {
        _lastSnapshot = snap;
        WpfBrush normal = _useLightInk ? DarkNormal : LightNormal;
        WpfBrush warm = _useLightInk ? DarkWarm : LightWarm;
        WpfBrush hot = _useLightInk ? DarkHot : LightHot;
        WpfBrush muted = _useLightInk ? DarkMuted : LightMuted;

        // FPS
        if (snap.Fps.IsEtwActive && snap.Fps.Fps.HasValue)
        {
            double fps = snap.Fps.Fps.Value;
            HudFpsText.Text = $"{fps:0}";
            HudFpsText.Foreground = fps switch
            {
                >= 55 => normal,
                >= 30 => warm,
                > 0 => hot,
                _ => muted
            };
            HudLowText.Text = snap.Fps.OnePercentLowFps.HasValue ? $"({snap.Fps.OnePercentLowFps.Value:0})" : "";
        }
        else
        {
            HudFpsText.Text = "--";
            HudFpsText.Foreground = muted;
            HudLowText.Text = "";
        }

        // CPU
        HudCpuTempText.Text = snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0}°C" : "--°C";
        HudCpuTempText.Foreground = TempBrush(snap.CpuTempC);
        HudCpuClockText.Text = snap.CpuClockMHz.HasValue ? $"{snap.CpuClockMHz.Value / 1000.0:0.0}G" : "--G";

        // GPU (Temp, Load %, VRAM e.g. 2.4G/8G)
        HudGpuTempText.Text = snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0}°C" : "--°C";
        HudGpuTempText.Foreground = TempBrush(snap.GpuTempC);
        HudGpuLoadText.Text = snap.GpuLoadPercent.HasValue ? $"{snap.GpuLoadPercent.Value:0}%" : "--%";
        if (snap.GpuMemUsedMB.HasValue && snap.GpuMemTotalMB is > 0)
        {
            double usedG = snap.GpuMemUsedMB.Value / 1024.0;
            double totalG = snap.GpuMemTotalMB.Value / 1024.0;
            HudGpuVramText.Text = $"{usedG:0.0}G/{FormatNominalGb(totalG)}";
        }
        else if (snap.GpuMemUsedMB.HasValue)
        {
            HudGpuVramText.Text = $"{snap.GpuMemUsedMB.Value / 1024.0:0.0}G";
        }
        else
        {
            HudGpuVramText.Text = "--/--G";
        }

        // RAM (e.g. 13.5G/32G)
        if (snap.MemUsedGB.HasValue && snap.MemTotalGB is > 0)
        {
            HudRamText.Text = $"{snap.MemUsedGB.Value:0.0}G/{FormatNominalGb(snap.MemTotalGB.Value)}";
        }
        else if (snap.MemLoadPercent.HasValue)
        {
            HudRamText.Text = $"{snap.MemLoadPercent.Value:0}%";
        }
        else
        {
            HudRamText.Text = "--/--G";
        }

        // Periodically reinforce topmost while in click-through mode so borderless apps don't bury the HUD
        if (_handleReady && !_isDraggable && IsVisible)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private void OnBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggable) return;
        try
        {
            DragMove();
            var (x, y) = ClampToVirtualScreen(Left, Top);
            Left = x;
            Top = y;
            PositionCommitted?.Invoke(Left, Top);
        }
        catch
        {
            // Ignore transient drag cancel
        }
    }

    private void OnBorderMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggable)
            PositionCommitted?.Invoke(Left, Top);
    }

    private void ApplyWindowStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW; // Never show in Alt+Tab

        if (_isDraggable)
        {
            exStyle &= ~WS_EX_TRANSPARENT;
            exStyle &= ~WS_EX_NOACTIVATE;
        }
        else
        {
            exStyle |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        }

        _ = SetWindowLongPtr64(hwnd, GWL_EXSTYLE, exStyle);
        _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    private static (double Left, double Top) ClampToVirtualScreen(double left, double top)
    {
        double minX = SystemParameters.VirtualScreenLeft;
        double minY = SystemParameters.VirtualScreenTop;
        double maxX = minX + Math.Max(400, SystemParameters.VirtualScreenWidth) - 120;
        double maxY = minY + Math.Max(300, SystemParameters.VirtualScreenHeight) - 40;
        return (Math.Clamp(left, minX, maxX), Math.Clamp(top, minY, maxY));
    }

    private WpfBrush TempBrush(float? temp)
    {
        WpfBrush normal = _useLightInk ? DarkNormal : LightNormal;
        WpfBrush warm = _useLightInk ? DarkWarm : LightWarm;
        WpfBrush hot = _useLightInk ? DarkHot : LightHot;
        WpfBrush muted = _useLightInk ? DarkMuted : LightMuted;

        if (!temp.HasValue) return muted;
        if (temp.Value >= 82) return hot;
        if (temp.Value >= 70) return warm;
        return normal;
    }

    private static string FormatNominalGb(double totalGb)
    {
        double rounded = Math.Round(totalGb);
        return Math.Abs(totalGb - rounded) <= 0.35 ? $"{rounded:0}G" : $"{totalGb:0.#}G";
    }

    private static WpfBrush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern long GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern long SetWindowLongPtr64(IntPtr hWnd, int nIndex, long dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
