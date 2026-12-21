using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CoreFan.Models;
using CoreFan.Services;
using Forms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfRadioButton = System.Windows.Controls.RadioButton;

namespace CoreFan;

public partial class MainWindow : Window
{
    private const int HotkeyIdRecord = 0xCF09;
    private const uint MOD_ALT = 0x0001;
    private const uint VK_F9 = 0x78;
    private const int WM_HOTKEY = 0x0312;

    private const double CompactMinWindowHeight = 539;
    private const double CompactDefaultWindowHeight = 539;
    private const double ExpandedMinWindowHeight = 768;
    private const double ExpandedDefaultWindowHeight = 825;

    public static readonly DependencyProperty ClipGridColumnsProperty =
        DependencyProperty.Register(nameof(ClipGridColumns), typeof(int), typeof(MainWindow), new PropertyMetadata(5));

    public static readonly DependencyProperty ClipGridRowsProperty =
        DependencyProperty.Register(nameof(ClipGridRows), typeof(int), typeof(MainWindow), new PropertyMetadata(1));

    public int ClipGridColumns
    {
        get => (int)GetValue(ClipGridColumnsProperty);
        set => SetValue(ClipGridColumnsProperty, value);
    }

    public int ClipGridRows
    {
        get => (int)GetValue(ClipGridRowsProperty);
        set => SetValue(ClipGridRowsProperty, value);
    }

    private readonly HardwareMonitorService _hardwareService;
    private readonly ScreenRecordingService _recordingService;
    private readonly ConfigService _configService;
    private readonly AppConfig _config;
    private readonly DispatcherTimer _pollTimer;
    private readonly ObservableCollection<FanCardViewModel> _fanCards = [];
    private readonly ObservableCollection<RecentClipViewModel> _recentClips = [];
    private readonly List<RecentClipViewModel> _allRecentClips = [];

    private HardwareSnapshot? _latestSnapshot;
    private VideoPlayerWindow? _playerWindow;
    private string? _selectedControlId;
    private int _clipsRefreshVersion;
    private bool _suppressUiEvents;
    private bool _forceClose;
    private bool _pollInFlight;
    private bool _hotkeyRegistered;

    public event Action? RequestExit;
    public event Action<bool>? AutoStartChanged;
    public event Action<HardwareSnapshot>? SnapshotUpdated;
    public event Action<bool>? OverlayToggled;
    public event Action? OverlaySettingsChanged;
    public event Action? OverlayResetPositionRequested;
    public event Action<bool>? MainWindowActiveStateChanged;

    public MainWindow(
        HardwareMonitorService hardwareService,
        ScreenRecordingService recordingService,
        ConfigService configService,
        AppConfig config)
    {
        _hardwareService = hardwareService;
        _recordingService = recordingService;
        _configService = configService;
        _config = config;
        _suppressUiEvents = true;

        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyWindowTitleBarTheme(this, _config.IsLightTheme);
            RegisterRecordingHotkey();
        };
        Loaded += (_, _) => StartPolling();
        IsVisibleChanged += (_, _) =>
        {
            NotifyMainWindowActiveState();
            if (IsVisible)
                _ = RefreshRecentClipsAsync();
        };
        StateChanged += (_, _) =>
        {
            SyncWindowChromeState();
            NotifyMainWindowActiveState();
        };
        SizeChanged += OnWindowSizeChanged;
        CurveEditor.CurveChanged += OnCurveEdited;
        FanListBox.ItemsSource = _fanCards;
        RecentClipsList.ItemsSource = _recentClips;

        _recordingService.StateChanged += () => Dispatcher.BeginInvoke(new Action(RefreshRecordingUi));
        _recordingService.RecordingCompleted += _path => Dispatcher.BeginInvoke(new Action(() =>
        {
            RefreshRecordingUi();
            _ = RefreshRecentClipsAsync();
        }));
        _recordingService.RecordingFailed += err => Dispatcher.BeginInvoke(new Action(() =>
        {
            RefreshRecordingUi();
            System.Windows.MessageBox.Show($"录屏失败：{err}", "CoreFan", MessageBoxButton.OK, MessageBoxImage.Warning);
        }));

        ThemeDayRadio.IsChecked = _config.IsLightTheme;
        ThemeNightRadio.IsChecked = !_config.IsLightTheme;
        ApplyModeRadioSelection(_config.ActiveMode);
        ApplyFanDrawerState(_config.FanSectionExpanded, adjustWindowHeight: true);
        ShowOverlayCheck.IsChecked = _config.ShowOverlay;
        OverlayOpacitySlider.Value = Math.Round(Math.Clamp(_config.OverlayOpacity, 0, 0.95) * 100);
        OverlayOpacityLabel.Text = FormatOpacityLabel(OverlayOpacitySlider.Value);
        OverlayFpsCheck.IsChecked = _config.OverlayShowFps;
        OverlayCpuCheck.IsChecked = _config.OverlayShowCpu;
        OverlayGpuCheck.IsChecked = _config.OverlayShowGpu;
        OverlayRamCheck.IsChecked = _config.OverlayShowRam;

        SelectComboByTag(RecResolutionCombo, _config.RecordingResolution.ToString());
        SelectComboByTag(RecFpsCombo, (_config.RecordingFps == 30 ? 30 : 60).ToString());
        RecSysAudioCheck.IsChecked = _config.RecordSystemAudio;
        RecMicCheck.IsChecked = _config.RecordMicrophone;
        RecDirText.Text = ScreenRecordingService.ResolveOutputDirectory(_config);
        RecDirText.ToolTip = RecDirText.Text;

        MinimizeToTrayCheck.IsChecked = _config.MinimizeToTrayOnClose;
        AutoStartCheck.IsChecked = StartupTaskService.IsEnabled();
        _suppressUiEvents = false;
        SyncWindowChromeState();
        UpdateRecordingSpecTexts();
        RefreshRecordingUi();
        _ = RefreshRecentClipsAsync();

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.PollIntervalMs, 500, 5000))
        };
        _pollTimer.Tick += async (_, _) => await PollOnceAsync();
    }

    public void StartPollingWhenHidden()
    {
        _ = new WindowInteropHelper(this).EnsureHandle();
        StartPolling();
    }

    private void StartPolling()
    {
        if (!_pollTimer.IsEnabled)
        {
            _pollTimer.Start();
            _ = PollOnceAsync();
        }
    }

    public void SetShowOverlayChecked(bool show)
    {
        Dispatcher.Invoke(() =>
        {
            _config.ShowOverlay = show;
            _suppressUiEvents = true;
            ShowOverlayCheck.IsChecked = show;
            _suppressUiEvents = false;
        });
    }

    public void SetAutoStartChecked(bool enabled)
    {
        Dispatcher.Invoke(() =>
        {
            _suppressUiEvents = true;
            AutoStartCheck.IsChecked = enabled;
            _suppressUiEvents = false;
        });
    }

    private void SyncWindowChromeState()
    {
        bool max = WindowState == WindowState.Maximized;
        WindowRootBorder.Padding = max ? new Thickness(7) : new Thickness(0);
        WindowRootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);

        if (MaxRestoreIcon is not null && MaxRestoreBtn is not null)
        {
            MaxRestoreIcon.Data = Geometry.Parse(max
                ? "M 2.2,0.5 H 9.5 V 7.8 H 7.8 M 0.5,2.2 H 7.8 V 9.5 H 0.5 Z"
                : "M 0.6,0.6 H 9.4 V 9.4 H 0.6 Z");
            MaxRestoreBtn.ToolTip = max ? "向下还原" : "最大化";
        }
    }

    private void OnMinimizeWindowClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreWindowClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();

    private void NotifyMainWindowActiveState()
    {
        bool active = IsVisible && WindowState != WindowState.Minimized;
        MainWindowActiveStateChanged?.Invoke(active);
    }

    public void PrepareForExit()
    {
        _forceClose = true;
        _pollTimer.Stop();
        UnregisterRecordingHotkey();
        try { _playerWindow?.Close(); } catch { }
        _playerWindow = null;
        _configService.Save(_config);
    }

    public void SelectGlobalMode(FanProfileMode mode)
    {
        Dispatcher.Invoke(() =>
        {
            _config.ActiveMode = mode;
            if (mode == FanProfileMode.Custom && IsVisible && !_config.FanSectionExpanded)
            {
                _config.FanSectionExpanded = true;
                ApplyFanDrawerState(true, adjustWindowHeight: true);
            }
            _configService.Save(_config);
            _suppressUiEvents = true;
            ApplyModeRadioSelection(mode);
            _suppressUiEvents = false;
            RefreshSelectedFanEditor();
            _ = PollOnceAsync();
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceClose && _config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _pollTimer.Stop();
        _configService.Save(_config);
        _hardwareService.RestoreAllFansToDefault();
        base.OnClosing(e);

        if (!_forceClose)
            RequestExit?.Invoke();
    }

    private async Task PollOnceAsync()
    {
        if (_pollInFlight) return;
        _pollInFlight = true;
        try
        {
            var snap = await Task.Run(() => _hardwareService.PollAndApply(_config));
            _latestSnapshot = snap;
            SnapshotUpdated?.Invoke(snap);
            RenderSnapshot(snap);
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private void RenderSnapshot(HardwareSnapshot snap)
    {
        if (!string.IsNullOrWhiteSpace(snap.WarningMessage))
        {
            WarningBanner.Visibility = Visibility.Visible;
            WarningBannerText.Text = snap.WarningMessage;
            InstallPawnIoBtn.Visibility = !snap.IsPawnIoInstalled ? Visibility.Visible : Visibility.Collapsed;
            if (!_config.FanSectionExpanded && WindowState == WindowState.Normal && Height < CompactDefaultWindowHeight + 52)
                Height = CompactDefaultWindowHeight + 52;
        }
        else
        {
            bool wasVisible = WarningBanner.Visibility == Visibility.Visible;
            WarningBanner.Visibility = Visibility.Collapsed;
            if (wasVisible && !_config.FanSectionExpanded && WindowState == WindowState.Normal)
                Height = CompactDefaultWindowHeight;
        }

        // Card 1: CPU + Motherboard Temp + Storage Temp
        CpuNameText.Text = snap.CpuName;
        CpuTempText.Text = snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0.0} °C" : "-- °C";
        CpuTempText.Foreground = TempBrush(snap.CpuTempC);
        CpuClockText.Text = snap.CpuClockMHz.HasValue ? $"{snap.CpuClockMHz.Value / 1000.0:0.00} GHz" : "-- GHz";
        CpuPowerText.Text = snap.CpuPowerW.HasValue ? $"功耗 {snap.CpuPowerW.Value:0.0} W" : "功耗 -- W";
        CpuLoadText.Text = snap.CpuLoadPercent.HasValue ? $"占用 {snap.CpuLoadPercent.Value:0}%" : "占用 --%";
        if (snap.CpuTempC.HasValue)
            CpuSparkline.AddSample(snap.CpuTempC.Value);
        else if (snap.CpuLoadPercent.HasValue)
            CpuSparkline.AddSample(snap.CpuLoadPercent.Value);

        if (snap.MotherboardTemps.Count > 0)
        {
            float mbTemp = snap.MotherboardTemps[0].TempC;
            MotherboardTempText.Text = $"{mbTemp:0} °C";
            MotherboardTempText.Foreground = TempBrush(mbTemp);
            MotherboardTempRow.ToolTip = string.Join("\n",
                snap.MotherboardTemps.Take(6).Select(t => $"{t.Name}：{t.TempC:0.0} °C"));
        }
        else
        {
            MotherboardTempText.Text = "— °C";
            MotherboardTempText.Foreground = TempBrush(null);
            MotherboardTempRow.ToolTip = null;
        }

        if (snap.StorageTempC.HasValue)
        {
            StorageTempText.Text = $"{snap.StorageTempC.Value:0} °C";
            StorageTempText.Foreground = TempBrush(snap.StorageTempC);
            StorageTempRow.ToolTip = snap.StorageTemps.Count > 0
                ? string.Join("\n", snap.StorageTemps.Select(d => $"{d.Name}：{d.TempC:0.0} °C"))
                : null;
        }
        else
        {
            StorageTempText.Text = "— °C";
            StorageTempText.Foreground = TempBrush(null);
            StorageTempRow.ToolTip = null;
        }

        // Card 2: GPU + 1. VRAM (显存) + 2. System RAM (内存)
        GpuNameText.Text = snap.GpuName;
        GpuTempText.Text = snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0.0} °C" : "-- °C";
        GpuTempText.Foreground = TempBrush(snap.GpuTempC);
        GpuClockText.Text = snap.GpuCoreClockMHz.HasValue ? $"{snap.GpuCoreClockMHz.Value:0} MHz" : "-- MHz";
        GpuLoadText.Text = snap.GpuLoadPercent.HasValue ? $"占用 {snap.GpuLoadPercent.Value:0}%" : "占用 --%";
        GpuMemClockText.Text = snap.GpuMemClockMHz.HasValue ? $"{snap.GpuMemClockMHz.Value:0} MHz" : "-- MHz";
        GpuVramRow.ToolTip = snap.GpuMemTempC.HasValue ? $"显存结温：{snap.GpuMemTempC.Value:0.0} °C" : null;

        if (snap.GpuMemUsedMB.HasValue && snap.GpuMemTotalMB.HasValue && snap.GpuMemTotalMB.Value > 0)
        {
            double usedGb = snap.GpuMemUsedMB.Value / 1024.0;
            double totalGb = snap.GpuMemTotalMB.Value / 1024.0;
            double vramPct = Math.Clamp(snap.GpuMemUsedMB.Value / snap.GpuMemTotalMB.Value * 100.0, 0, 100);
            GpuVramText.Text = $"{usedGb:0.0} / {totalGb:0.0} GB";
            GpuVramBar.Value = vramPct;
            GpuVramPctText.Text = $"{vramPct:0}%";
        }
        else
        {
            GpuVramText.Text = "-- / -- GB";
            GpuVramBar.Value = 0;
            GpuVramPctText.Text = "--%";
        }

        MemClockText.Text = snap.MemClockMHz.HasValue ? $"{snap.MemClockMHz.Value:0} MHz" : "-- MHz";
        string memTypeStr = string.IsNullOrWhiteSpace(snap.MemTypeName) ? "" : snap.MemTypeName;
        if (snap.MemTempC.HasValue)
            memTypeStr = string.IsNullOrEmpty(memTypeStr) ? $"{snap.MemTempC.Value:0}°C" : $"{memTypeStr} · {snap.MemTempC.Value:0}°C";
        MemTypeText.Text = memTypeStr;
        if (snap.MemUsedGB.HasValue && snap.MemTotalGB.HasValue)
        {
            double pct = snap.MemLoadPercent ?? (snap.MemUsedGB.Value / snap.MemTotalGB.Value * 100.0);
            MemDetailText.Text = $"{snap.MemUsedGB.Value:0.0} / {snap.MemTotalGB.Value:0.0} GB";
            MemPercentText.Text = $"{pct:0}%";
            MemProgressBar.Value = Math.Clamp(pct, 0, 100);
        }
        string gpuPow = snap.GpuPowerW.HasValue ? $"功耗 {snap.GpuPowerW.Value:0.0} W" : "功耗 -- W";
        string hot = snap.GpuHotSpotTempC.HasValue ? $" · 热点 {snap.GpuHotSpotTempC.Value:0}°C" : "";
        GpuDetailText.Text = $"{gpuPow}{hot}";
        if (snap.GpuTempC.HasValue)
            GpuSparkline.AddSample(snap.GpuTempC.Value);

        // Card 3: Real-time Screen FPS (ETW)
        UpdateFpsCard(snap.Fps);

        // Fan Section Header (Motherboard Model + Channel Count) & Fan List
        if (!string.IsNullOrWhiteSpace(snap.MotherboardName))
        {
            FanMotherboardText.Text = snap.MotherboardName;
            FanCountText.Text = $"· {snap.Fans.Count} 个通道";
        }
        else
        {
            FanMotherboardText.Text = string.Empty;
            FanCountText.Text = $"{snap.Fans.Count} 个通道";
        }
        RebuildFanList(snap.Fans);
        RefreshSelectedFanEditor();

        // Recording timer refresh
        RefreshRecordingUi();
    }

    private void UpdateFpsCard(FpsSnapshot fps)
    {
        bool isLight = _config.IsLightTheme;
        int hz = fps.DisplayRefreshHz ?? 60;
        DisplayHzText.Text = fps.DisplayRefreshHz.HasValue ? $"{fps.DisplayRefreshHz.Value} Hz" : "-- Hz";

        if (!fps.IsEtwActive)
        {
            FpsValueText.Text = "--";
            FpsValueText.Foreground = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(109, 122, 138))
                : new SolidColorBrush(WpfColor.FromRgb(148, 163, 184));
            FpsDetailText.Text = "需管理员权限启用";
            return;
        }

        double currentFps = fps.Fps ?? 0;
        FpsValueText.Text = $"{currentFps:0}";
        FpsValueText.Foreground = currentFps switch
        {
            >= 55 => isLight
                ? new SolidColorBrush(WpfColor.FromRgb(30, 38, 49))
                : new SolidColorBrush(WpfColor.FromRgb(230, 236, 242)),
            >= 30 => isLight
                ? new SolidColorBrush(WpfColor.FromRgb(176, 114, 24))
                : new SolidColorBrush(WpfColor.FromRgb(212, 175, 115)),
            > 0 => isLight
                ? new SolidColorBrush(WpfColor.FromRgb(190, 62, 62))
                : new SolidColorBrush(WpfColor.FromRgb(214, 126, 126)),
            _ => isLight
                ? new SolidColorBrush(WpfColor.FromRgb(109, 122, 138))
                : new SolidColorBrush(WpfColor.FromRgb(138, 148, 162))
        };

        string lowStr = fps.OnePercentLowFps.HasValue ? $"{fps.OnePercentLowFps.Value:0}" : "--";
        FpsDetailText.Text = $"1% Low {lowStr}";

        double maxScale = Math.Max(hz, Math.Max(60, currentFps * 1.15));
        if (Math.Abs(FpsSparkline.MaxValue - maxScale) > 10)
            FpsSparkline.MaxValue = maxScale;
        FpsSparkline.AddSample(currentFps);
    }

    private void RebuildFanList(List<FanChannelStatus> fans)
    {
        if (fans.Count == 0)
        {
            _suppressUiEvents = true;
            _fanCards.Clear();
            _suppressUiEvents = false;
            _selectedControlId = null;
            return;
        }

        if (_selectedControlId is null || !fans.Any(f => f.ControlId == _selectedControlId))
            _selectedControlId = fans[0].ControlId;

        bool structureChanged = _fanCards.Count != fans.Count ||
                                !_fanCards.Select(c => c.ControlId).SequenceEqual(fans.Select(f => f.ControlId));

        if (structureChanged)
        {
            _suppressUiEvents = true;
            _fanCards.Clear();
            int selectedIdx = 0;
            for (int i = 0; i < fans.Count; i++)
            {
                _fanCards.Add(new FanCardViewModel(fans[i]));
                if (fans[i].ControlId == _selectedControlId)
                    selectedIdx = i;
            }
            FanListBox.SelectedIndex = selectedIdx;
            _suppressUiEvents = false;
        }
        else
        {
            for (int i = 0; i < fans.Count; i++)
                _fanCards[i].UpdateFrom(fans[i]);
        }
    }

    private void RefreshSelectedFanEditor()
    {
        var fan = _latestSnapshot?.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null)
        {
            NoFanSelectedPanel.Visibility = Visibility.Visible;
            CurveEditor.Visibility = Visibility.Collapsed;
            ManualSpeedPanel.Visibility = Visibility.Collapsed;
            FanOptionsPanel.IsEnabled = false;
            FanNameTextBox.IsEnabled = false;
            FanEnabledCheck.IsEnabled = false;
            SelectedFanLiveText.Text = "-- RPM · --%";
            return;
        }

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);

        _suppressUiEvents = true;
        if (!FanNameTextBox.IsKeyboardFocused)
            FanNameTextBox.Text = fan.DisplayName;
        FanNameTextBox.IsEnabled = fan.HasControl;
        FanEnabledCheck.IsEnabled = fan.HasControl;
        FanEnabledCheck.IsChecked = fanCfg.Enabled;

        string rpmStr = fan.Rpm.HasValue ? $"{fan.Rpm.Value:0} RPM" : "-- RPM";
        float? pwmVal = fan.TargetPwmPercent ?? fan.CurrentPwmPercent;
        string pwmStr = pwmVal.HasValue ? $"{pwmVal.Value:0}%" : "--%";
        SelectedFanLiveText.Text = $"{rpmStr} · {pwmStr}";

        SelectComboByTag(TempSourceCombo, fanCfg.TempSource.ToString());
        SelectComboByTag(CustomModeCombo, fanCfg.CustomMode.ToString());
        ManualPercentSlider.Value = Math.Round(fanCfg.ManualPercent);
        ManualPercentLabel.Text = $"{fanCfg.ManualPercent:0}%";
        _suppressUiEvents = false;

        if (!fan.HasControl)
        {
            NoFanSelectedPanel.Visibility = Visibility.Visible;
            NoFanHintText.Text = $"{fan.DisplayName} 仅支持转速监控，不支持软件 PWM 调速。";
            CurveEditor.Visibility = Visibility.Collapsed;
            ManualSpeedPanel.Visibility = Visibility.Collapsed;
            FanOptionsPanel.IsEnabled = false;
            return;
        }

        FanOptionsPanel.IsEnabled = true;
        CustomModeCombo.IsEnabled = _config.ActiveMode == FanProfileMode.Custom && fanCfg.Enabled;
        CopyPresetCurveBtn.IsEnabled = _config.ActiveMode == FanProfileMode.Custom && fanCfg.Enabled && fanCfg.CustomMode == CustomFanControlMode.Curve;
        TempSourceCombo.IsEnabled = fanCfg.Enabled;

        NoFanSelectedPanel.Visibility = Visibility.Collapsed;

        bool showManual = _config.ActiveMode == FanProfileMode.Custom
                          && fanCfg.Enabled
                          && fanCfg.CustomMode == CustomFanControlMode.ManualFixed;

        if (showManual)
        {
            ManualSpeedPanel.Visibility = Visibility.Visible;
            CurveEditor.Visibility = Visibility.Collapsed;
        }
        else
        {
            ManualSpeedPanel.Visibility = Visibility.Collapsed;
            CurveEditor.Visibility = Visibility.Visible;

            bool editable = _config.ActiveMode == FanProfileMode.Custom
                            && fanCfg.Enabled
                            && fanCfg.CustomMode == CustomFanControlMode.Curve;
            CurveEditor.IsReadOnly = !editable;

            if (!fanCfg.Enabled)
            {
                CurveEditor.ReadOnlyBadge = fan.IsGpuFan
                    ? "已取消软件调速 · 当前由显卡 VBIOS 自动控制"
                    : "已取消软件调速 · 当前由主板 BIOS 自动控制";
                CurveEditor.SetPoints(fanCfg.CurvePoints);
            }
            else if (_config.ActiveMode == FanProfileMode.BiosAuto)
            {
                CurveEditor.ReadOnlyBadge = fan.IsGpuFan
                    ? "当前为「默认自动」（显卡 VBIOS 控制）· 切换「自定义」可编辑曲线"
                    : "当前为「默认自动」（主板 BIOS 控制）· 切换「自定义」可编辑曲线";
                CurveEditor.SetPoints(fanCfg.CurvePoints);
            }
            else if (_config.ActiveMode == FanProfileMode.Custom && fanCfg.CustomMode == CustomFanControlMode.Auto)
            {
                CurveEditor.ReadOnlyBadge = "此通道设为「硬件默认」";
                CurveEditor.SetPoints(fanCfg.CurvePoints);
            }
            else if (_config.ActiveMode == FanProfileMode.Custom)
            {
                CurveEditor.SetPoints(fanCfg.CurvePoints);
            }
            else
            {
                CurveEditor.ReadOnlyBadge = $"当前为「{ModeDisplayName(_config.ActiveMode)}」预设曲线 · 切换上方「自定义」可拖拽编辑";
                CurveEditor.SetPoints(ConfigService.GetPresetCurve(_config.ActiveMode));
            }

            CurveEditor.SetLiveValues(fan.SourceTempC, fan.TargetPwmPercent ?? fan.CurrentPwmPercent);
        }
    }

    private void ApplyFanDrawerState(bool expanded, bool adjustWindowHeight)
    {
        if (!expanded)
        {
            if (FanDrawerGrid.Visibility == Visibility.Visible &&
                WindowState == WindowState.Normal &&
                ActualHeight >= ExpandedMinWindowHeight)
            {
                _config.ExpandedWindowHeight = ActualHeight;
            }

            FanDrawerGrid.Visibility = Visibility.Collapsed;
            RecordingSectionRow.Height = new GridLength(1, GridUnitType.Star);
            FanSectionRow.MinHeight = 0;
            FanSectionRow.Height = GridLength.Auto;
            ToggleFanDrawerBtn.Content = "展开曲线 ▾";
            MinHeight = CompactMinWindowHeight;
            if (adjustWindowHeight && WindowState == WindowState.Normal)
            {
                double targetCompact = _config.CompactWindowHeight >= CompactMinWindowHeight
                    ? _config.CompactWindowHeight
                    : CompactDefaultWindowHeight;
                Height = Math.Max(CompactMinWindowHeight, targetCompact);
            }
        }
        else
        {
            if (FanDrawerGrid.Visibility != Visibility.Visible &&
                WindowState == WindowState.Normal &&
                ActualHeight >= CompactMinWindowHeight)
            {
                _config.CompactWindowHeight = ActualHeight;
            }

            FanDrawerGrid.Visibility = Visibility.Visible;
            RecordingSectionRow.Height = new GridLength(0.72, GridUnitType.Star);
            FanSectionRow.MinHeight = 230;
            FanSectionRow.Height = new GridLength(1.28, GridUnitType.Star);
            ToggleFanDrawerBtn.Content = "收起曲线 ▴";
            MinHeight = ExpandedMinWindowHeight;
            if (adjustWindowHeight && WindowState == WindowState.Normal)
            {
                double minForCurrentCompact = Math.Max(ExpandedMinWindowHeight, _config.CompactWindowHeight + 230);
                double targetH = _config.ExpandedWindowHeight >= ExpandedMinWindowHeight
                    ? Math.Max(_config.ExpandedWindowHeight, minForCurrentCompact)
                    : Math.Max(ExpandedDefaultWindowHeight, minForCurrentCompact);
                Height = targetH;
            }
        }
    }

    private void OnToggleFanDrawerClick(object sender, RoutedEventArgs e)
    {
        _config.FanSectionExpanded = !_config.FanSectionExpanded;
        ApplyFanDrawerState(_config.FanSectionExpanded, adjustWindowHeight: true);
        _configService.Save(_config);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_suppressUiEvents || WindowState != WindowState.Normal)
            return;

        if (_config.FanSectionExpanded)
        {
            if (e.NewSize.Height >= ExpandedMinWindowHeight)
                _config.ExpandedWindowHeight = e.NewSize.Height;
        }
        else if (WarningBanner.Visibility != Visibility.Visible)
        {
            if (e.NewSize.Height >= CompactMinWindowHeight)
                _config.CompactWindowHeight = e.NewSize.Height;
        }
    }

    private void OnProfileModeClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not WpfRadioButton rb || rb.Tag is not string tag) return;
        if (!Enum.TryParse<FanProfileMode>(tag, out var mode)) return;

        _config.ActiveMode = mode;
        if (mode == FanProfileMode.Custom && !_config.FanSectionExpanded)
        {
            _config.FanSectionExpanded = true;
            ApplyFanDrawerState(true, adjustWindowHeight: true);
        }
        _configService.Save(_config);
        RefreshSelectedFanEditor();
        _ = PollOnceAsync();
    }

    private void OnFanSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _latestSnapshot is null) return;
        int idx = FanListBox.SelectedIndex;
        if (idx >= 0 && idx < _latestSnapshot.Fans.Count)
        {
            _selectedControlId = _latestSnapshot.Fans[idx].ControlId;
            RefreshSelectedFanEditor();
        }
    }

    private void OnCurveEdited(List<CurvePoint> updatedPoints)
    {
        if (_selectedControlId is null || _latestSnapshot is null) return;
        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.CurvePoints = updatedPoints;
        _configService.Save(_config);
    }

    private void OnFanEnabledClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _selectedControlId is null || _latestSnapshot is null) return;
        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.Enabled = FanEnabledCheck.IsChecked == true;
        _configService.Save(_config);
        RefreshSelectedFanEditor();
        _ = PollOnceAsync();
    }

    private void OnTempSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _selectedControlId is null || _latestSnapshot is null) return;
        if (TempSourceCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!Enum.TryParse<TempSourceKind>(tag, out var source)) return;

        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.TempSource = source;
        _configService.Save(_config);
        _ = PollOnceAsync();
    }

    private void OnCustomModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _selectedControlId is null || _latestSnapshot is null) return;
        if (CustomModeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (!Enum.TryParse<CustomFanControlMode>(tag, out var customMode)) return;

        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.CustomMode = customMode;
        _configService.Save(_config);
        RefreshSelectedFanEditor();
        _ = PollOnceAsync();
    }

    private void OnManualSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ManualPercentLabel is not null)
            ManualPercentLabel.Text = $"{e.NewValue:0}%";

        if (_suppressUiEvents || _selectedControlId is null || _latestSnapshot is null) return;
        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.ManualPercent = e.NewValue;
        _configService.Save(_config);
        _ = PollOnceAsync();
    }

    private void OnQuickManualClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton b && b.Tag is string s && double.TryParse(s, out double val))
            ManualPercentSlider.Value = val;
    }

    private void OnCopyPresetCurveClick(object sender, RoutedEventArgs e)
    {
        if (_selectedControlId is null || _latestSnapshot is null) return;
        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.CurvePoints = FanChannelConfig.DefaultBalancedCurve();
        _configService.Save(_config);
        RefreshSelectedFanEditor();
    }

    private void OnRenameFanClick(object sender, RoutedEventArgs e) => CommitFanRename();

    private void OnFanNameKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitFanRename();
            Keyboard.ClearFocus();
        }
    }

    private void CommitFanRename()
    {
        if (_selectedControlId is null || _latestSnapshot is null) return;
        var fan = _latestSnapshot.Fans.FirstOrDefault(f => f.ControlId == _selectedControlId);
        if (fan is null) return;

        var fanCfg = ConfigService.GetOrCreateFanConfig(_config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
        fanCfg.CustomName = FanNameTextBox.Text.Trim();
        _configService.Save(_config);
        _ = PollOnceAsync();
    }

    private void UpdateRecordingSpecTexts()
    {
        if (RecSpecBadgeText is null || RecSaveHintText is null || _config is null)
            return;

        string resLabel = _config.RecordingResolution switch
        {
            RecordingResolutionPreset.Fhd1080p => "1080p",
            RecordingResolutionPreset.Native4K => "4K",
            _ => "2K"
        };
        int fps = _config.RecordingFps == 30 ? 30 : 60;
        string audioLabel;
        string audioTip;
        if (_config.RecordSystemAudio && _config.RecordMicrophone)
        {
            audioLabel = "三音轨";
            audioTip = "轨道 1：系统+麦克风合音（默认直接播放）\n轨道 2：纯电脑/游戏声音\n轨道 3：纯麦克风声音";
        }
        else if (_config.RecordSystemAudio)
        {
            audioLabel = "系统音频";
            audioTip = "仅录制系统/游戏声音（单音轨）";
        }
        else if (_config.RecordMicrophone)
        {
            audioLabel = "麦克风";
            audioTip = "仅录制麦克风声音（单音轨）";
        }
        else
        {
            audioLabel = "无音频";
            audioTip = "当前未勾选音频采集";
        }

        RecSpecBadgeText.Text = $"NVENC · {resLabel} {fps}FPS · {audioLabel}";
        RecSpecBadgeText.ToolTip = audioTip;

        string outDir = ScreenRecordingService.ResolveOutputDirectory(_config);
        RecSaveHintText.Text = $"保存至 {outDir}";
        RecSaveHintText.ToolTip = $"当前录像保存目录：{outDir}（点击右侧「录屏设置」可随时切换）";
    }

    private void RefreshRecordingUi()
    {
        if (_recordingService.IsFinishing)
        {
            RecordToggleBtn.Content = "正在封装保存...";
            RecordToggleBtn.IsEnabled = false;
            return;
        }

        RecordToggleBtn.IsEnabled = true;
        bool isLight = _config.IsLightTheme;
        if (_recordingService.IsRecording)
        {
            var el = _recordingService.Elapsed;
            string t = el.TotalHours >= 1
                ? $"{(int)el.TotalHours:00}:{el.Minutes:00}:{el.Seconds:00}"
                : $"{el.Minutes:00}:{el.Seconds:00}";
            RecordToggleBtn.Content = $"■ 停止录屏 {t}";
            RecordToggleBtn.Background = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(251, 232, 232))
                : new SolidColorBrush(WpfColor.FromRgb(74, 34, 36));
            RecordToggleBtn.BorderBrush = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(218, 154, 157))
                : new SolidColorBrush(WpfColor.FromRgb(138, 68, 72));
            RecordToggleBtn.Foreground = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(142, 42, 46))
                : new SolidColorBrush(WpfColor.FromRgb(238, 218, 218));
            RecordSettingsBtn.IsEnabled = false;
        }
        else
        {
            RecordToggleBtn.Content = "● 开始录屏 (Alt+F9)";
            RecordToggleBtn.Background = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(223, 235, 247))
                : new SolidColorBrush(WpfColor.FromRgb(36, 49, 64));
            RecordToggleBtn.BorderBrush = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(185, 206, 228))
                : new SolidColorBrush(WpfColor.FromRgb(52, 70, 90));
            RecordToggleBtn.Foreground = isLight
                ? new SolidColorBrush(WpfColor.FromRgb(29, 54, 79))
                : new SolidColorBrush(WpfColor.FromRgb(230, 236, 242));
            RecordSettingsBtn.IsEnabled = true;
        }
    }

    private void OnFilmstripSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RecalculateClipGridLayout();
    }

    private void RecalculateClipGridLayout()
    {
        if (FilmstripHostGrid is null) return;
        double w = FilmstripHostGrid.ActualWidth;
        double h = FilmstripHostGrid.ActualHeight;
        if (w < 100 || h < 80) return;

        int count = _allRecentClips.Count;
        int maxRowsByHeight = h >= 405 ? 3 : (h >= 268 ? 2 : 1);

        int rows = 1;
        int cols = 5;

        if (maxRowsByHeight == 1 || count <= 2)
        {
            rows = 1;
            double stageH = Math.Max(85, h - 25);
            double idealCardW = stageH * (16.0 / 9.0) + 6;
            cols = Math.Clamp((int)Math.Round(w / idealCardW), 2, 5);
        }
        else
        {
            rows = maxRowsByHeight;
            double rowH = h / rows;
            double stageH = Math.Max(85, rowH - 25);
            double idealCardW = stageH * (16.0 / 9.0) + 6;
            cols = Math.Clamp((int)Math.Round(w / idealCardW), 3, 6);

            int neededRows = Math.Max(1, (int)Math.Ceiling((double)count / cols));
            if (neededRows < rows)
            {
                rows = neededRows;
                rowH = h / rows;
                stageH = Math.Max(85, rowH - 25);
                idealCardW = stageH * (16.0 / 9.0) + 6;
                cols = Math.Clamp((int)Math.Round(w / idealCardW), 2, 5);
            }
        }

        if (ClipGridColumns != cols)
            ClipGridColumns = cols;
        if (ClipGridRows != rows)
            ClipGridRows = rows;

        SyncVisibleClips(cols * rows);
    }

    private void SyncVisibleClips(int maxVisible)
    {
        int targetCount = Math.Min(_allRecentClips.Count, Math.Max(1, maxVisible));
        bool same = _recentClips.Count == targetCount;
        if (same)
        {
            for (int i = 0; i < targetCount; i++)
            {
                if (!ReferenceEquals(_recentClips[i], _allRecentClips[i]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (!same)
        {
            _recentClips.Clear();
            for (int i = 0; i < targetCount; i++)
                _recentClips.Add(_allRecentClips[i]);
        }

        EmptyClipsPanel.Visibility = _allRecentClips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public async Task RefreshRecentClipsAsync()
    {
        int version = Interlocked.Increment(ref _clipsRefreshVersion);
        string dir = ScreenRecordingService.ResolveOutputDirectory(_config);
        string? activeFile = _recordingService.IsRecording ? _recordingService.CurrentFilePath : null;

        var files = await Task.Run(() => VideoThumbnailService.GetRecentMp4Files(dir, activeFile, 15)).ConfigureAwait(false);
        if (version != _clipsRefreshVersion)
            return;

        List<RecentClipViewModel>? pendingExtract = null;
        await Dispatcher.InvokeAsync(() =>
        {
            if (version != _clipsRefreshVersion)
                return;

            var existingMap = new Dictionary<string, RecentClipViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _allRecentClips)
                existingMap[item.FilePath] = item;

            _allRecentClips.Clear();
            pendingExtract = new List<RecentClipViewModel>();

            foreach (var fi in files)
            {
                if (existingMap.TryGetValue(fi.FullName, out var prev) &&
                    prev.LastWriteUtc == fi.LastWriteTimeUtc &&
                    prev.FileLength == fi.Length)
                {
                    _allRecentClips.Add(prev);
                    if (prev.Thumbnail is null)
                        pendingExtract.Add(prev);
                }
                else
                {
                    var vm = new RecentClipViewModel(fi);
                    _allRecentClips.Add(vm);
                    pendingExtract.Add(vm);
                }
            }

            RecalculateClipGridLayout();
            EmptyClipsPanel.Visibility = _allRecentClips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        });

        if (pendingExtract is null || pendingExtract.Count == 0)
            return;

        foreach (var vm in pendingExtract)
        {
            if (version != _clipsRefreshVersion)
                return;

            var (thumb, duration) = await Task.Run(() =>
                VideoThumbnailService.GetOrExtract(vm.FilePath, vm.LastWriteUtc, vm.FileLength)).ConfigureAwait(false);

            if (version != _clipsRefreshVersion)
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (version != _clipsRefreshVersion)
                    return;

                if (thumb is not null)
                    vm.Thumbnail = thumb;

                if (duration.HasValue && duration.Value.TotalSeconds >= 0.5)
                {
                    var d = duration.Value;
                    string durStr = d.TotalHours >= 1
                        ? $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}"
                        : $"{d.Minutes:00}:{d.Seconds:00}";
                    vm.BadgeText = $"{durStr} · {vm.SizeText}";
                }
            });
        }
    }

    private void OpenBuiltInPlayer(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _ = RefreshRecentClipsAsync();
            return;
        }

        if (_playerWindow is not null && _playerWindow.IsLoaded)
        {
            _playerWindow.LoadAndPlay(filePath);
            return;
        }

        var win = new VideoPlayerWindow(filePath);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_playerWindow, win))
                _playerWindow = null;
        };
        _playerWindow = win;
        win.Show();
    }

    private void OnClipCardLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string path)
            OpenBuiltInPlayer(path);
    }

    private void OnClipMenuPlayBuiltIn(object sender, RoutedEventArgs e)
    {
        if (sender is WpfMenuItem mi && mi.Tag is string path)
            OpenBuiltInPlayer(path);
    }

    private void OnClipMenuPlayExternal(object sender, RoutedEventArgs e)
    {
        if (sender is WpfMenuItem mi && mi.Tag is string path && File.Exists(path))
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch { }
        }
    }

    private void OnClipMenuLocate(object sender, RoutedEventArgs e)
    {
        if (sender is WpfMenuItem mi && mi.Tag is string path && File.Exists(path))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
            catch { }
        }
    }

    private void OnClipMenuDelete(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfMenuItem mi || mi.Tag is not string path || !File.Exists(path))
            return;

        var res = System.Windows.MessageBox.Show(
            $"确定要永久删除该录像文件吗？\n\n{Path.GetFileName(path)}",
            "删除录像",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes)
            return;

        try
        {
            if (_playerWindow is not null &&
                string.Equals(_playerWindow.CurrentFilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                _playerWindow.Close();
                _playerWindow = null;
            }

            File.Delete(path);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"删除失败：{ex.Message}", "CoreFan", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        _ = RefreshRecentClipsAsync();
    }

    public void TriggerToggleRecording()
    {
        _ = _recordingService.Toggle(_config);
        RefreshRecordingUi();
    }

    private void OnRecordToggleClick(object sender, RoutedEventArgs e) => TriggerToggleRecording();

    private void OnRecordSettingsClick(object sender, RoutedEventArgs e)
    {
        RecordSettingsPopup.IsOpen = !RecordSettingsPopup.IsOpen;
    }

    private void OnOpenRecordDirClick(object sender, RoutedEventArgs e)
    {
        ScreenRecordingService.OpenRecordingLocation(_config, _recordingService.LastCompletedFilePath);
    }

    private void OnRecOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || _config is null || _configService is null) return;
        if (RecResolutionCombo.SelectedItem is ComboBoxItem resItem &&
            resItem.Tag is string resTag &&
            Enum.TryParse<RecordingResolutionPreset>(resTag, out var preset))
        {
            _config.RecordingResolution = preset;
        }

        if (RecFpsCombo.SelectedItem is ComboBoxItem fpsItem &&
            fpsItem.Tag is string fpsTag &&
            int.TryParse(fpsTag, out int fps))
        {
            _config.RecordingFps = fps;
        }

        _configService.Save(_config);
        UpdateRecordingSpecTexts();
    }

    private void OnRecAudioChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _config is null || _configService is null) return;
        _config.RecordSystemAudio = RecSysAudioCheck.IsChecked == true;
        _config.RecordMicrophone = RecMicCheck.IsChecked == true;
        _configService.Save(_config);
        UpdateRecordingSpecTexts();
    }

    private void OnQuickRecDirClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string dir && !string.IsNullOrWhiteSpace(dir))
        {
            SetRecordingDirectory(dir);
        }
    }

    private void OnBrowseRecDirClick(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "选择录屏保存文件夹",
            SelectedPath = ScreenRecordingService.ResolveOutputDirectory(_config),
            ShowNewFolderButton = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            SetRecordingDirectory(dlg.SelectedPath);
        }
    }

    private void SetRecordingDirectory(string dir)
    {
        _config.RecordingDirectory = dir;
        _configService.Save(_config);
        RecDirText.Text = dir;
        RecDirText.ToolTip = dir;
        UpdateRecordingSpecTexts();
        _ = RefreshRecentClipsAsync();
    }

    private void RegisterRecordingHotkey()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProc);
            _hotkeyRegistered = RegisterHotKey(hwnd, HotkeyIdRecord, MOD_ALT, VK_F9);
        }
        catch { }
    }

    private void UnregisterRecordingHotkey()
    {
        if (!_hotkeyRegistered) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                _ = UnregisterHotKey(hwnd, HotkeyIdRecord);
        }
        catch { }
        _hotkeyRegistered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyIdRecord)
        {
            TriggerToggleRecording();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void OnAppSettingsClick(object sender, RoutedEventArgs e)
    {
        AppSettingsPopup.IsOpen = !AppSettingsPopup.IsOpen;
    }

    private void OnShowOverlayClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool show = ShowOverlayCheck.IsChecked == true;
        _config.ShowOverlay = show;
        _configService.Save(_config);
        OverlayToggled?.Invoke(show);
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool wantEnable = AutoStartCheck.IsChecked == true;
        var (ok, msg) = StartupTaskService.SetEnabled(wantEnable, startMinimized: true);
        if (!ok)
        {
            _suppressUiEvents = true;
            AutoStartCheck.IsChecked = !wantEnable;
            _suppressUiEvents = false;
            System.Windows.MessageBox.Show(msg, "CoreFan", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _config.AutoStartInitialized = true;
        _configService.Save(_config);
        AutoStartChanged?.Invoke(wantEnable);
    }

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true;
        _configService.Save(_config);
    }

    private void OnOverlayOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OverlayOpacityLabel is not null)
            OverlayOpacityLabel.Text = FormatOpacityLabel(e.NewValue);
        if (_suppressUiEvents || _config is null || _configService is null) return;

        _config.OverlayOpacity = Math.Clamp(e.NewValue / 100.0, 0.0, 0.95);
        _configService.Save(_config);
        OverlaySettingsChanged?.Invoke();
    }

    private void OnOverlayOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.OverlayShowFps = OverlayFpsCheck.IsChecked == true;
        _config.OverlayShowCpu = OverlayCpuCheck.IsChecked == true;
        _config.OverlayShowGpu = OverlayGpuCheck.IsChecked == true;
        _config.OverlayShowRam = OverlayRamCheck.IsChecked == true;
        _configService.Save(_config);
        OverlaySettingsChanged?.Invoke();
    }

    private void OnResetOverlayPosClick(object sender, RoutedEventArgs e)
    {
        OverlayResetPositionRequested?.Invoke();
    }

    private static string FormatOpacityLabel(double pct) =>
        pct < 1 ? "全透明" : $"{pct:0}%";

    private void OnRescanClick(object sender, RoutedEventArgs e)
    {
        _hardwareService.Reopen();
        _ = PollOnceAsync();
    }

    private void OnInstallPawnIoClick(object sender, RoutedEventArgs e)
    {
        var result = System.Windows.MessageBox.Show(
            "即将通过 winget 安装官方签名驱动 PawnIO（用于安全读取 CPU 温度与主板风扇转速，无 Defender 报毒）。\n\n点击「是」将打开终端运行安装；安装完成后点击「重新检测」即可。",
            "安装 PawnIO 驱动",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (result != MessageBoxResult.Yes) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoExit -Command \"winget install -e --id namazso.PawnIO --accept-package-agreements --accept-source-agreements; Write-Host '安装完成后可关闭此窗口，并回到 CoreFan 点击【重新检测】。' -ForegroundColor Green\"",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://pawnio.eu/") { UseShellExecute = true });
            }
            catch { }
        }
    }

    private void ApplyModeRadioSelection(FanProfileMode mode)
    {
        ModeBiosRadio.IsChecked = mode == FanProfileMode.BiosAuto;
        ModeSilentRadio.IsChecked = mode == FanProfileMode.Silent;
        ModeBalancedRadio.IsChecked = mode == FanProfileMode.Balanced;
        ModeTurboRadio.IsChecked = mode == FanProfileMode.Turbo;
        ModeFullRadio.IsChecked = mode == FanProfileMode.FullSpeed;
        ModeCustomRadio.IsChecked = mode == FanProfileMode.Custom;
    }

    private static void SelectComboByTag(WpfComboBox combo, string tag)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    public void SetTheme(bool isLight)
    {
        Dispatcher.Invoke(() =>
        {
            _config.IsLightTheme = isLight;
            _configService.Save(_config);

            _suppressUiEvents = true;
            ThemeDayRadio.IsChecked = isLight;
            ThemeNightRadio.IsChecked = !isLight;
            _suppressUiEvents = false;

            ThemeService.ApplyTheme(isLight);
            ThemeService.ApplyWindowTitleBarTheme(this, isLight);

            foreach (var card in _fanCards)
                card.RefreshTheme();

            CpuSparkline.InvalidateVisual();
            GpuSparkline.InvalidateVisual();
            FpsSparkline.InvalidateVisual();
            CurveEditor.InvalidateVisual();

            RefreshRecordingUi();
            if (_latestSnapshot is not null)
                RenderSnapshot(_latestSnapshot);

            OverlaySettingsChanged?.Invoke();
        });
    }

    private void OnThemeModeClick(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not WpfRadioButton rb || rb.Tag is not string tag)
            return;
        SetTheme(string.Equals(tag, "Day", StringComparison.OrdinalIgnoreCase));
    }

    private WpfBrush TempBrush(float? temp)
    {
        bool isLight = _config.IsLightTheme;
        if (!temp.HasValue)
            return isLight
                ? new SolidColorBrush(WpfColor.FromRgb(109, 122, 138))
                : new SolidColorBrush(WpfColor.FromRgb(138, 148, 162));
        if (temp.Value >= 82)
            return isLight
                ? new SolidColorBrush(WpfColor.FromRgb(190, 62, 62))
                : new SolidColorBrush(WpfColor.FromRgb(214, 126, 126));
        if (temp.Value >= 70)
            return isLight
                ? new SolidColorBrush(WpfColor.FromRgb(176, 114, 24))
                : new SolidColorBrush(WpfColor.FromRgb(212, 175, 115));
        return isLight
            ? new SolidColorBrush(WpfColor.FromRgb(30, 38, 49))
            : new SolidColorBrush(WpfColor.FromRgb(230, 236, 242));
    }

    private static string ModeDisplayName(FanProfileMode mode) => mode switch
    {
        FanProfileMode.BiosAuto => "默认自动",
        FanProfileMode.Silent => "静音模式",
        FanProfileMode.Balanced => "平衡模式",
        FanProfileMode.Turbo => "性能模式",
        FanProfileMode.FullSpeed => "全速模式",
        FanProfileMode.Custom => "自定义",
        _ => mode.ToString()
    };

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
