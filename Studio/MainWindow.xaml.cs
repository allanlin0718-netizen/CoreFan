// UI code recovered from the published CoreFan 5d2a8eb assembly and adapted for AXIS.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using VideoPlayerWindow = CoreFan.VideoPlayerWindow;
using CoreFan.Models;
using CoreFan.Services;

namespace AxisStudio;

public partial class MainWindow : Window
{
    private const int HotkeyIdRecord = 53001;

    private const uint MOD_ALT = 1u;

    private const uint VK_F9 = 120u;

    private const int WM_HOTKEY = 786;

    private readonly HardwareMonitorService _hardwareService;

    private readonly ScreenRecordingService _recordingService;

    private readonly ConfigService _configService;

    private readonly AppConfig _config;

    private readonly DispatcherTimer _pollTimer;

    private readonly ObservableCollection<FanCardViewModel> _fanCards = new ObservableCollection<FanCardViewModel>();

    private readonly ObservableCollection<RecentClipViewModel> _recentClips = new ObservableCollection<RecentClipViewModel>();

    private HardwareSnapshot? _latestSnapshot;

    private VideoPlayerWindow? _playerWindow;

    private string? _selectedControlId;

    private int _clipsRefreshVersion;

    private bool _suppressUiEvents;

    private bool _forceClose;

    private bool _pollInFlight;

    private bool _hotkeyRegistered;

    public event Action? RequestExit;

    public event Action<HardwareSnapshot>? SnapshotUpdated;

    public event Action<bool>? OverlayToggled;

    public event Action? OverlaySettingsChanged;

    public event Action? OverlayResetPositionRequested;

    public event Action<bool>? MainWindowActiveStateChanged;

    public MainWindow(HardwareMonitorService hardwareService, ScreenRecordingService recordingService, ConfigService configService, AppConfig config)
    {
        _hardwareService = hardwareService;
        _recordingService = recordingService;
        _configService = configService;
        _config = config;
        _suppressUiEvents = true;
        InitializeComponent();
        Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width - 24));
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height - 24));
        Navigate();
        base.SourceInitialized += delegate
        {
            RegisterRecordingHotkey();
        };
        base.Loaded += delegate
        {
            StartPolling();
        };
        base.IsVisibleChanged += delegate
        {
            NotifyMainWindowActiveState();
            if (base.IsVisible)
            {
                _ = RefreshRecentClipsAsync();
            }
        };
        base.StateChanged += delegate
        {
            NotifyMainWindowActiveState();
        };
        CurveEditor.CurveChanged += OnCurveEdited;
        FanListBox.ItemsSource = _fanCards;
        RecentClipsList.ItemsSource = _recentClips;
        _recordingService.StateChanged += delegate
        {
            base.Dispatcher.BeginInvoke(new Action(RefreshRecordingUi));
        };
        _recordingService.RecordingCompleted += delegate(string path)
        {
            base.Dispatcher.BeginInvoke((Action)delegate
            {
                RefreshRecordingUi();
                FooterStatusText.Text = "录屏已保存：" + Path.GetFileName(path);
                _ = RefreshRecentClipsAsync();
            });
        };
        _recordingService.RecordingFailed += delegate(string err)
        {
            base.Dispatcher.BeginInvoke((Action)delegate
            {
                RefreshRecordingUi();
                FooterStatusText.Text = "录屏失败：" + err;
            });
        };
        ApplyModeRadioSelection(_config.ActiveMode);
        ShowOverlayCheck.IsChecked = _config.ShowOverlay;
        OverlayOpacitySlider.Value = Math.Round(Math.Clamp(_config.OverlayOpacity, 0.0, 0.95) * 100.0);
        OverlayOpacityLabel.Text = FormatOpacityLabel(OverlayOpacitySlider.Value);
        OverlayFpsCheck.IsChecked = _config.OverlayShowFps;
        OverlayCpuCheck.IsChecked = _config.OverlayShowCpu;
        OverlayGpuCheck.IsChecked = _config.OverlayShowGpu;
        OverlayRamCheck.IsChecked = _config.OverlayShowRam;
        SelectComboByTag(RecResolutionCombo, _config.RecordingResolution.ToString());
        SelectComboByTag(RecFpsCombo, ((_config.RecordingFps == 30) ? 30 : 60).ToString());
        RecSysAudioCheck.IsChecked = _config.RecordSystemAudio;
        RecMicCheck.IsChecked = _config.RecordMicrophone;
        RecDirText.Text = ScreenRecordingService.ResolveOutputDirectory(_config);
        RecDirText.ToolTip = RecDirText.Text;
        MinimizeToTrayCheck.IsChecked = _config.MinimizeToTrayOnClose;
        AutoStartCheck.IsChecked = StartupTaskService.IsEnabled();
        _suppressUiEvents = false;
        UpdateRecordingSpecTexts();
        RefreshRecordingUi();
        _ = RefreshRecentClipsAsync();
        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.PollIntervalMs, 500, 5000))
        };
        _pollTimer.Tick += async delegate
        {
            await PollOnceAsync();
        };
    }

    public void StartPollingWhenHidden()
    {
        new WindowInteropHelper(this).EnsureHandle();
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
        base.Dispatcher.Invoke(delegate
        {
            _suppressUiEvents = true;
            ShowOverlayCheck.IsChecked = show;
            _suppressUiEvents = false;
        });
    }

    private void NotifyMainWindowActiveState()
    {
        bool obj = base.IsVisible && base.WindowState != WindowState.Minimized;
        this.MainWindowActiveStateChanged?.Invoke(obj);
    }

    public void PrepareForExit()
    {
        _forceClose = true;
        _pollTimer.Stop();
        UnregisterRecordingHotkey();
        try
        {
            _playerWindow?.Close();
        }
        catch
        {
        }
        _playerWindow = null;
        _configService.Save(_config);
    }

    public void SelectGlobalMode(FanProfileMode mode)
    {
        base.Dispatcher.Invoke(delegate
        {
            _config.ActiveMode = mode;
            if (mode == FanProfileMode.Custom) FanNav.IsChecked = true;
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
        {
            this.RequestExit?.Invoke();
        }
    }

    private async Task PollOnceAsync()
    {
        if (_pollInFlight)
        {
            return;
        }
        _pollInFlight = true;
        try
        {
            HardwareSnapshot hardwareSnapshot = (_latestSnapshot = await Task.Run(() => _hardwareService.PollAndApply(_config)));
            this.SnapshotUpdated?.Invoke(hardwareSnapshot);
            RenderSnapshot(hardwareSnapshot);
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private void RenderSnapshot(HardwareSnapshot snap)
    {
        MotherboardSubtitle.Text = string.Empty;
        if (!string.IsNullOrWhiteSpace(snap.MotherboardName))
        {
            if (snap.MotherboardTemps.Count > 0)
            {
                MotherboardSubtitle.Text = $"{snap.MotherboardName} · 主板 {snap.MotherboardTemps[0].TempC:0}°C";
            }
            else
            {
                MotherboardSubtitle.Text = snap.MotherboardName;
            }
        }
        if (!snap.IsAdministrator)
        {
            StatusPill.Background = new SolidColorBrush(Color.FromRgb(246, 227, 226));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(169, 48, 39));
            StatusPillText.Text = "缺少管理员权限";
        }
        else if (!snap.IsPawnIoInstalled)
        {
            StatusPill.Background = new SolidColorBrush(Color.FromRgb(247, 237, 214));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(136, 85, 10));
            StatusPillText.Text = "需安装 PawnIO";
        }
        else
        {
            StatusPill.Background = new SolidColorBrush(Color.FromRgb(222, 230, 227));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromRgb(49, 83, 70));
            StatusPillText.Text = "PawnIO 正常 · " + ModeDisplayName(_config.ActiveMode);
        }
        if (!string.IsNullOrWhiteSpace(snap.WarningMessage))
        {
            WarningBanner.Visibility = Visibility.Visible;
            WarningBannerText.Text = snap.WarningMessage;
            InstallPawnIoBtn.Visibility = (snap.IsPawnIoInstalled ? Visibility.Collapsed : Visibility.Visible);
        }
        else
        {
            WarningBanner.Visibility = Visibility.Collapsed;
        }
        CpuNameText.Text = snap.CpuName;
        CpuTempText.Text = (snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0.0} °C" : "-- °C");
        CpuTempText.Foreground = TempBrush(snap.CpuTempC);
        CpuClockText.Text = (snap.CpuClockMHz.HasValue ? $"{(double)snap.CpuClockMHz.Value / 1000.0:0.00} GHz" : "-- GHz");
        CpuPowerText.Text = (snap.CpuPowerW.HasValue ? $"功耗 {snap.CpuPowerW.Value:0.0} W" : "功耗 -- W");
        CpuLoadText.Text = (snap.CpuLoadPercent.HasValue ? $"占用 {snap.CpuLoadPercent.Value:0}%" : "占用 --%");
        MemClockText.Text = (snap.MemClockMHz.HasValue ? $"{snap.MemClockMHz.Value:0} MHz" : "-- MHz");
        string text = (string.IsNullOrWhiteSpace(snap.MemTypeName) ? "" : snap.MemTypeName);
        if (snap.MemTempC.HasValue)
        {
            text = (string.IsNullOrEmpty(text) ? $"{snap.MemTempC.Value:0}°C" : $"{text} · {snap.MemTempC.Value:0}°C");
        }
        MemTypeText.Text = text;
        if (snap.MemUsedGB.HasValue && snap.MemTotalGB > 0)
        {
            double value = ((double?)snap.MemLoadPercent) ?? ((double)(snap.MemUsedGB.Value / snap.MemTotalGB.Value) * 100.0);
            MemDetailText.Text = $"{snap.MemUsedGB.Value:0.0} / {snap.MemTotalGB.Value:0.0} GB";
            MemPercentText.Text = $"{value:0}%";
            MemProgressBar.Value = Math.Clamp(value, 0.0, 100.0);
        }
        else
        {
            MemDetailText.Text = "—";
            MemPercentText.Text = snap.MemLoadPercent is float load ? $"{load:0}%" : "—";
            MemProgressBar.Value = snap.MemLoadPercent ?? 0;
        }
        GpuNameText.Text = snap.GpuName;
        GpuTempText.Text = (snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0.0} °C" : "-- °C");
        GpuTempText.Foreground = TempBrush(snap.GpuTempC);
        GpuClockText.Text = (snap.GpuCoreClockMHz.HasValue ? $"{snap.GpuCoreClockMHz.Value:0} MHz" : "-- MHz");
        GpuLoadText.Text = (snap.GpuLoadPercent.HasValue ? $"占用 {snap.GpuLoadPercent.Value:0}%" : "占用 --%");
        GpuMemClockText.Text = (snap.GpuMemClockMHz.HasValue ? $"{snap.GpuMemClockMHz.Value:0} MHz" : "-- MHz");
        GpuVramRow.ToolTip = (snap.GpuMemTempC.HasValue ? $"显存结温：{snap.GpuMemTempC.Value:0.0} °C" : null);
        if (snap.GpuMemUsedMB.HasValue && snap.GpuMemTotalMB.HasValue && snap.GpuMemTotalMB.Value > 0f)
        {
            double value2 = (double)snap.GpuMemUsedMB.Value / 1024.0;
            double value3 = (double)snap.GpuMemTotalMB.Value / 1024.0;
            double value4 = Math.Clamp((double)(snap.GpuMemUsedMB.Value / snap.GpuMemTotalMB.Value) * 100.0, 0.0, 100.0);
            GpuVramText.Text = $"{value2:0.0} / {value3:0.0} GB";
            GpuVramBar.Value = value4;
            GpuVramPctText.Text = $"{value4:0}%";
        }
        else
        {
            GpuVramText.Text = "-- / -- GB";
            GpuVramBar.Value = 0.0;
            GpuVramPctText.Text = "--%";
        }
        string text2 = (snap.GpuPowerW.HasValue ? $"{snap.GpuPowerW.Value:0.0} W" : "-- W");
        string text3 = (snap.GpuHotSpotTempC.HasValue ? $" · 热点 {snap.GpuHotSpotTempC.Value:0}°C" : "");
        GpuDetailText.Text = text2 + text3;
        UpdateFpsCard(snap.Fps);
        UpdateTrends(snap);
        FanCountText.Text = $"{snap.Fans.Count} 个通道";
        RebuildFanList(snap.Fans);
        RefreshSelectedFanEditor();
        RefreshRecordingUi();
        if (!_recordingService.IsRecording)
        {
            int value5 = snap.Fans.Count((FanChannelStatus f) => f.IsSoftwareControlled);
            FooterStatusText.Text = $"刷新于 {snap.Timestamp:HH:mm:ss} · 软件接管 {value5} 个风扇";
        }
        else
        {
            TimeSpan elapsed = _recordingService.Elapsed;
            FooterStatusText.Text = $"正在录屏 ({elapsed.Minutes:00}:{elapsed.Seconds:00}) -> {_recordingService.CurrentFilePath}";
        }
    }

    private void UpdateFpsCard(FpsSnapshot fps)
    {

        DisplayHzText.Text = (fps.DisplayRefreshHz.HasValue ? $"{fps.DisplayRefreshHz.Value} Hz" : "-- Hz");
        if (!fps.IsEtwActive || fps.Fps is null)
        {
            FpsValueText.Text = "--";
            FpsValueText.Foreground = new SolidColorBrush(Color.FromRgb(94, 100, 104));
            FpsDetailText.Text = fps.IsEtwActive ? "等待帧率采样" : "需管理员权限启用";
            return;
        }
        double num2 = fps.Fps.GetValueOrDefault();
        FpsValueText.Text = $"{num2:0}";
        TextBlock fpsValueText = FpsValueText;
        SolidColorBrush foreground = ((num2 >= 55.0) ? new SolidColorBrush(Color.FromRgb(32, 34, 36)) : ((num2 >= 30.0) ? new SolidColorBrush(Color.FromRgb(136, 85, 10)) : ((!(num2 > 0.0)) ? new SolidColorBrush(Color.FromRgb(94, 100, 104)) : new SolidColorBrush(Color.FromRgb(169, 48, 39)))));
        fpsValueText.Foreground = foreground;
        string text = (fps.OnePercentLowFps.HasValue ? $"{fps.OnePercentLowFps.Value:0}" : "--");
        FpsDetailText.Text = "1% Low " + text;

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
        if (_selectedControlId == null || !fans.Any((FanChannelStatus f) => f.ControlId == _selectedControlId))
        {
            _selectedControlId = fans[0].ControlId;
        }
        if (_fanCards.Count != fans.Count || !_fanCards.Select((FanCardViewModel c) => c.ControlId).SequenceEqual(fans.Select((FanChannelStatus f) => f.ControlId)))
        {
            _suppressUiEvents = true;
            _fanCards.Clear();
            int selectedIndex = 0;
            for (int num = 0; num < fans.Count; num++)
            {
                _fanCards.Add(new FanCardViewModel(fans[num]));
                if (fans[num].ControlId == _selectedControlId)
                {
                    selectedIndex = num;
                }
            }
            FanListBox.SelectedIndex = selectedIndex;
            _suppressUiEvents = false;
        }
        else
        {
            for (int num2 = 0; num2 < fans.Count; num2++)
            {
                _fanCards[num2].UpdateFrom(fans[num2]);
            }
        }
    }

    private void RefreshSelectedFanEditor()
    {
        FanChannelStatus? fanChannelStatus = _latestSnapshot?.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
        if (fanChannelStatus == null)
        {
            FanNameTextBox.Clear();
            NoFanHintText.Text = "未检测到风扇通道，可检查驱动后重新检测。";
            NoFanSelectedPanel.Visibility = Visibility.Visible;
            CurveEditor.Visibility = Visibility.Collapsed;
            ManualSpeedPanel.Visibility = Visibility.Collapsed;
            FanOptionsPanel.IsEnabled = false;
            FanNameTextBox.IsEnabled = false;
            FanEnabledCheck.IsEnabled = false;
            SelectedFanLiveText.Text = "-- RPM · --%";
            return;
        }
        FanChannelConfig orCreateFanConfig = ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan);
        _suppressUiEvents = true;
        if (!FanNameTextBox.IsKeyboardFocused)
        {
            FanNameTextBox.Text = fanChannelStatus.DisplayName;
        }
        FanNameTextBox.IsEnabled = fanChannelStatus.HasControl;
        FanEnabledCheck.IsEnabled = fanChannelStatus.HasControl;
        FanEnabledCheck.IsChecked = orCreateFanConfig.Enabled;
        string text = (fanChannelStatus.Rpm.HasValue ? $"{fanChannelStatus.Rpm.Value:0} RPM" : "-- RPM");
        float? num = fanChannelStatus.TargetPwmPercent ?? fanChannelStatus.CurrentPwmPercent;
        string text2 = (num.HasValue ? $"{num.Value:0}%" : "--%");
        SelectedFanLiveText.Text = text + " · " + text2;
        SelectComboByTag(TempSourceCombo, orCreateFanConfig.TempSource.ToString());
        SelectComboByTag(CustomModeCombo, orCreateFanConfig.CustomMode.ToString());
        ManualPercentSlider.Value = Math.Round(orCreateFanConfig.ManualPercent);
        ManualPercentLabel.Text = $"{orCreateFanConfig.ManualPercent:0}%";
        _suppressUiEvents = false;
        if (!fanChannelStatus.HasControl)
        {
            NoFanSelectedPanel.Visibility = Visibility.Visible;
            NoFanHintText.Text = fanChannelStatus.DisplayName + " 仅支持转速监控，不支持软件 PWM 调速。";
            CurveEditor.Visibility = Visibility.Collapsed;
            ManualSpeedPanel.Visibility = Visibility.Collapsed;
            FanOptionsPanel.IsEnabled = false;
            return;
        }
        FanOptionsPanel.IsEnabled = true;
        CustomModeCombo.IsEnabled = _config.ActiveMode == FanProfileMode.Custom && orCreateFanConfig.Enabled;
        CopyPresetCurveBtn.IsEnabled = _config.ActiveMode == FanProfileMode.Custom && orCreateFanConfig.Enabled && orCreateFanConfig.CustomMode == CustomFanControlMode.Curve;
        TempSourceCombo.IsEnabled = orCreateFanConfig.Enabled;
        NoFanSelectedPanel.Visibility = Visibility.Collapsed;
        if (_config.ActiveMode == FanProfileMode.Custom && orCreateFanConfig.Enabled && orCreateFanConfig.CustomMode == CustomFanControlMode.ManualFixed)
        {
            ManualSpeedPanel.Visibility = Visibility.Visible;
            CurveEditor.Visibility = Visibility.Collapsed;
            return;
        }
        ManualSpeedPanel.Visibility = Visibility.Collapsed;
        CurveEditor.Visibility = Visibility.Visible;
        bool flag = _config.ActiveMode == FanProfileMode.Custom && orCreateFanConfig.Enabled && orCreateFanConfig.CustomMode == CustomFanControlMode.Curve;
        CurveEditor.IsReadOnly = !flag;
        if (!orCreateFanConfig.Enabled)
        {
            CurveEditor.ReadOnlyBadge = "已取消软件调速 · 当前由 BIOS / 硬件自动控制";
            CurveEditor.SetPoints(orCreateFanConfig.CurvePoints);
        }
        else if (_config.ActiveMode == FanProfileMode.BiosAuto)
        {
            CurveEditor.ReadOnlyBadge = "当前为「BIOS 自动」模式（软件不接管风扇）· 切换「自定义」可编辑曲线";
            CurveEditor.SetPoints(orCreateFanConfig.CurvePoints);
        }
        else if (_config.ActiveMode == FanProfileMode.Custom && orCreateFanConfig.CustomMode == CustomFanControlMode.Auto)
        {
            CurveEditor.ReadOnlyBadge = "此通道设为「跟随 BIOS」";
            CurveEditor.SetPoints(orCreateFanConfig.CurvePoints);
        }
        else if (_config.ActiveMode == FanProfileMode.Custom)
        {
            CurveEditor.SetPoints(orCreateFanConfig.CurvePoints);
        }
        else
        {
            CurveEditor.ReadOnlyBadge = "当前为「" + ModeDisplayName(_config.ActiveMode) + "」预设曲线 · 切换上方「自定义」可拖拽编辑";
            CurveEditor.SetPoints(ConfigService.GetPresetCurve(_config.ActiveMode));
        }
        CurveEditor.SetLiveValues(fanChannelStatus.SourceTempC, fanChannelStatus.TargetPwmPercent ?? fanChannelStatus.CurrentPwmPercent);
    }

    private void OnProfileModeClick(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents && sender is System.Windows.Controls.RadioButton { Tag: string tag } && Enum.TryParse<FanProfileMode>(tag, out var result))
        {
            SelectGlobalMode(result);
        }
    }

    private void OnFanSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents && _latestSnapshot != null)
        {
            int selectedIndex = FanListBox.SelectedIndex;
            if (selectedIndex >= 0 && selectedIndex < _latestSnapshot.Fans.Count)
            {
                _selectedControlId = _latestSnapshot.Fans[selectedIndex].ControlId;
                RefreshSelectedFanEditor();
            }
        }
    }

    private void OnCurveEdited(List<CurvePoint> updatedPoints)
    {
        if (_selectedControlId != null && _latestSnapshot != null)
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).CurvePoints = updatedPoints;
                _configService.Save(_config);
            }
        }
    }

    private void OnFanEnabledClick(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents && _selectedControlId != null && _latestSnapshot != null)
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).Enabled = FanEnabledCheck.IsChecked == true;
                _configService.Save(_config);
                RefreshSelectedFanEditor();
                _ = PollOnceAsync();
            }
        }
    }

    private void OnTempSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents && _selectedControlId != null && _latestSnapshot != null && TempSourceCombo.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<TempSourceKind>(tag, out var result))
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).TempSource = result;
                _configService.Save(_config);
                _ = PollOnceAsync();
            }
        }
    }

    private void OnCustomModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents && _selectedControlId != null && _latestSnapshot != null && CustomModeCombo.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<CustomFanControlMode>(tag, out var result))
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).CustomMode = result;
                _configService.Save(_config);
                RefreshSelectedFanEditor();
                _ = PollOnceAsync();
            }
        }
    }

    private void OnManualSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ManualPercentLabel != null)
        {
            ManualPercentLabel.Text = $"{e.NewValue:0}%";
        }
        if (!_suppressUiEvents && _selectedControlId != null && _latestSnapshot != null)
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).ManualPercent = e.NewValue;
                _configService.Save(_config);
                _ = PollOnceAsync();
            }
        }
    }

    private void OnQuickManualClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string tag } && double.TryParse(tag, out var result))
        {
            ManualPercentSlider.Value = result;
        }
    }

    private void OnCopyPresetCurveClick(object sender, RoutedEventArgs e)
    {
        if (_selectedControlId != null && _latestSnapshot != null)
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).CurvePoints = FanChannelConfig.DefaultBalancedCurve();
                _configService.Save(_config);
                RefreshSelectedFanEditor();
            }
        }
    }

    private void OnRenameFanClick(object sender, RoutedEventArgs e)
    {
        CommitFanRename();
    }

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
        if (_selectedControlId != null && _latestSnapshot != null)
        {
            FanChannelStatus? fanChannelStatus = _latestSnapshot.Fans.FirstOrDefault((FanChannelStatus f) => f.ControlId == _selectedControlId);
            if (fanChannelStatus != null)
            {
                ConfigService.GetOrCreateFanConfig(_config, fanChannelStatus.ControlId, fanChannelStatus.DefaultName, fanChannelStatus.IsGpuFan).CustomName = FanNameTextBox.Text.Trim();
                _configService.Save(_config);
                _ = PollOnceAsync();
            }
        }
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            bool valueOrDefault = AutoStartCheck.IsChecked == true;
            var (flag, text) = StartupTaskService.SetEnabled(valueOrDefault, startMinimized: true);
            if (!flag)
            {
                _suppressUiEvents = true;
                AutoStartCheck.IsChecked = !valueOrDefault;
                _suppressUiEvents = false;
                System.Windows.MessageBox.Show(text, "CoreFan", MessageBoxButton.OK, MessageBoxImage.Exclamation);
            }
            else
            {
                FooterStatusText.Text = text;
            }
        }
    }

    private void UpdateRecordingSpecTexts()
    {
        if (RecSpecBadgeText != null && RecSaveHintText != null && _config != null)
        {
            string value = _config.RecordingResolution switch
            {
                RecordingResolutionPreset.Fhd1080p => "1080p",
                RecordingResolutionPreset.Native4K => "4K",
                _ => "2K",
            };
            int value2 = ((_config.RecordingFps == 30) ? 30 : 60);
            string value3;
            string toolTip;
            if (_config.RecordSystemAudio && _config.RecordMicrophone)
            {
                value3 = "三音轨";
                toolTip = "轨道 1：系统+麦克风合音（默认直接播放）\n轨道 2：纯电脑/游戏声音\n轨道 3：纯麦克风声音";
            }
            else if (_config.RecordSystemAudio)
            {
                value3 = "系统音频";
                toolTip = "仅录制系统/游戏声音（单音轨）";
            }
            else if (_config.RecordMicrophone)
            {
                value3 = "麦克风";
                toolTip = "仅录制麦克风声音（单音轨）";
            }
            else
            {
                value3 = "无音频";
                toolTip = "当前未勾选音频采集";
            }
            RecSpecBadgeText.Text = $"NVENC · {value} {value2}FPS · {value3}";
            RecSpecBadgeText.ToolTip = toolTip;
            string text = ScreenRecordingService.ResolveOutputDirectory(_config);
            RecSaveHintText.Text = "保存至 " + text;
            RecSaveHintText.ToolTip = "当前录像保存目录：" + text + "（使用「更改目录」切换）";
        }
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
        if (_recordingService.IsRecording)
        {
            TimeSpan elapsed = _recordingService.Elapsed;
            string text = ((elapsed.TotalHours >= 1.0) ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}" : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}");
            RecordToggleBtn.Content = "■ 停止录屏 " + text;
            RecordToggleBtn.Background = new SolidColorBrush(Color.FromRgb(127, 29, 29));
            RecordToggleBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            RecordToggleBtn.Foreground = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            RecordingOptions.IsEnabled = false;
        }
        else
        {
            RecordToggleBtn.Content = "● 开始录屏 (Alt+F9)";
            RecordToggleBtn.Background = new SolidColorBrush(Color.FromRgb(48, 52, 57));
            RecordToggleBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(48, 52, 57));
            RecordToggleBtn.Foreground = Brushes.White;
            RecordingOptions.IsEnabled = true;
        }
    }

    public async Task RefreshRecentClipsAsync()
    {
        int version = Interlocked.Increment(ref _clipsRefreshVersion);
        string dir = ScreenRecordingService.ResolveOutputDirectory(_config);
        string? activeFile = (_recordingService.IsRecording ? _recordingService.CurrentFilePath : null);
        List<FileInfo> files = await Task.Run(() => VideoThumbnailService.GetRecentMp4Files(dir, activeFile)).ConfigureAwait(continueOnCapturedContext: false);
        if (version != _clipsRefreshVersion)
        {
            return;
        }
        List<RecentClipViewModel>? pendingExtract = null;
        await base.Dispatcher.InvokeAsync(delegate
        {
            if (version == _clipsRefreshVersion)
            {
                Dictionary<string, RecentClipViewModel> dictionary = new Dictionary<string, RecentClipViewModel>(StringComparer.OrdinalIgnoreCase);
                foreach (RecentClipViewModel recentClip in _recentClips)
                {
                    dictionary[recentClip.FilePath] = recentClip;
                }
                _recentClips.Clear();
                pendingExtract = new List<RecentClipViewModel>();
                foreach (FileInfo item2 in files)
                {
                    if (dictionary.TryGetValue(item2.FullName, out var value) && value.LastWriteUtc == item2.LastWriteTimeUtc && value.FileLength == item2.Length)
                    {
                        _recentClips.Add(value);
                        if (value.Thumbnail == null)
                        {
                            pendingExtract.Add(value);
                        }
                    }
                    else
                    {
                        RecentClipViewModel item = new RecentClipViewModel(item2);
                        _recentClips.Add(item);
                        pendingExtract.Add(item);
                    }
                }
                EmptyClipsPanel.Visibility = ((_recentClips.Count != 0) ? Visibility.Collapsed : Visibility.Visible);
            }
        });
        if (pendingExtract == null || pendingExtract.Count == 0)
        {
            return;
        }
        foreach (RecentClipViewModel vm in pendingExtract)
        {
            if (version != _clipsRefreshVersion)
            {
                return;
            }
            var (thumb, duration) = await Task.Run(() => VideoThumbnailService.GetOrExtract(vm.FilePath, vm.LastWriteUtc, vm.FileLength)).ConfigureAwait(continueOnCapturedContext: false);
            if (version != _clipsRefreshVersion)
            {
                return;
            }
            await base.Dispatcher.InvokeAsync(delegate
            {
                if (version == _clipsRefreshVersion)
                {
                    if (thumb != null)
                    {
                        vm.Thumbnail = thumb;
                    }
                    if (duration.HasValue && duration.Value.TotalSeconds >= 0.5)
                    {
                        TimeSpan value = duration.Value;
                        string text = ((value.TotalHours >= 1.0) ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : $"{value.Minutes:00}:{value.Seconds:00}");
                        vm.BadgeText = text + " · " + vm.SizeText;
                    }
                }
            });
        }
    }

    private void OpenBuiltInPlayer(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            FooterStatusText.Text = "录像文件不存在或已被移动";
            _ = RefreshRecentClipsAsync();
            return;
        }
        if (_playerWindow != null && _playerWindow.IsLoaded)
        {
            _playerWindow.LoadAndPlay(filePath);
            return;
        }
        VideoPlayerWindow win = new VideoPlayerWindow(filePath);
        win.Closed += delegate
        {
            if (_playerWindow == win)
            {
                _playerWindow = null;
            }
        };
        _playerWindow = win;
        win.Show();
    }

    private void OnClipCardLeftClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            OpenBuiltInPlayer(tag);
        }
    }

    private void OnClipMenuPlayBuiltIn(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag })
        {
            OpenBuiltInPlayer(tag);
        }
    }

    private void OnClipMenuPlayExternal(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && File.Exists(tag))
        {
            try
            {
                Process.Start(new ProcessStartInfo(tag)
                {
                    UseShellExecute = true
                });
            }
            catch
            {
            }
        }
    }

    private void OnClipMenuLocate(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && File.Exists(tag))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + tag + "\"")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
            }
        }
    }

    private void OnClipMenuDelete(object sender, RoutedEventArgs e)
    {
        if (!(sender is MenuItem { Tag: string tag }) || !File.Exists(tag) || System.Windows.MessageBox.Show("确定要永久删除该录像文件吗？\n\n" + Path.GetFileName(tag), "删除录像", MessageBoxButton.YesNo, MessageBoxImage.Exclamation) != MessageBoxResult.Yes)
        {
            return;
        }
        try
        {
            if (_playerWindow != null && string.Equals(_playerWindow.CurrentFilePath, tag, StringComparison.OrdinalIgnoreCase))
            {
                _playerWindow.Close();
                _playerWindow = null;
            }
            File.Delete(tag);
            FooterStatusText.Text = "已删除录像：" + Path.GetFileName(tag);
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = "删除失败：" + ex.Message;
        }
        _ = RefreshRecentClipsAsync();
    }

    public void TriggerToggleRecording()
    {
        string item = _recordingService.Toggle(_config).Message;
        FooterStatusText.Text = item;
        RefreshRecordingUi();
    }

    private void OnRecordToggleClick(object sender, RoutedEventArgs e)
    {
        TriggerToggleRecording();
    }

    private void OnOpenRecordDirClick(object sender, RoutedEventArgs e)
    {
        ScreenRecordingService.OpenRecordingLocation(_config, _recordingService.LastCompletedFilePath);
    }

    private void OnRecOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents && _config != null && _configService != null)
        {
            if (RecResolutionCombo.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<RecordingResolutionPreset>(tag, out var result))
            {
                _config.RecordingResolution = result;
            }
            if (RecFpsCombo.SelectedItem is ComboBoxItem { Tag: string tag2 } && int.TryParse(tag2, out var result2))
            {
                _config.RecordingFps = result2;
            }
            _configService.Save(_config);
            UpdateRecordingSpecTexts();
        }
    }

    private void OnRecAudioChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents && _config != null && _configService != null)
        {
            _config.RecordSystemAudio = RecSysAudioCheck.IsChecked == true;
            _config.RecordMicrophone = RecMicCheck.IsChecked == true;
            _configService.Save(_config);
            UpdateRecordingSpecTexts();
        }
    }

    private void OnBrowseRecDirClick(object sender, RoutedEventArgs e)
    {
        using FolderBrowserDialog folderBrowserDialog = new FolderBrowserDialog
        {
            Description = "选择录屏保存文件夹",
            SelectedPath = ScreenRecordingService.ResolveOutputDirectory(_config),
            ShowNewFolderButton = true
        };
        if (folderBrowserDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(folderBrowserDialog.SelectedPath))
        {
            SetRecordingDirectory(folderBrowserDialog.SelectedPath);
        }
    }

    private void SetRecordingDirectory(string dir)
    {
        _config.RecordingDirectory = dir;
        _configService.Save(_config);
        RecDirText.Text = dir;
        RecDirText.ToolTip = dir;
        UpdateRecordingSpecTexts();
        FooterStatusText.Text = "录屏保存目录已设为：" + dir;
        _ = RefreshRecentClipsAsync();
    }

    private void RegisterRecordingHotkey()
    {
        try
        {
            nint handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                HwndSource.FromHwnd(handle)?.AddHook(WndProc);
                _hotkeyRegistered = RegisterHotKey(handle, HotkeyIdRecord, MOD_ALT, VK_F9);
            }
        }
        catch
        {
        }
    }

    private void UnregisterRecordingHotkey()
    {
        if (!_hotkeyRegistered)
        {
            return;
        }
        try
        {
            nint handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                UnregisterHotKey(handle, HotkeyIdRecord);
            }
        }
        catch
        {
        }
        _hotkeyRegistered = false;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyIdRecord)
        {
            TriggerToggleRecording();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void OnShowOverlayClick(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            bool valueOrDefault = ShowOverlayCheck.IsChecked == true;
            _config.ShowOverlay = valueOrDefault;
            _configService.Save(_config);
            this.OverlayToggled?.Invoke(valueOrDefault);
        }
    }

    private void OnOverlayOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OverlayOpacityLabel != null)
        {
            OverlayOpacityLabel.Text = FormatOpacityLabel(e.NewValue);
        }
        if (!_suppressUiEvents && _config != null && _configService != null)
        {
            _config.OverlayOpacity = Math.Clamp(e.NewValue / 100.0, 0.0, 0.95);
            _configService.Save(_config);
            this.OverlaySettingsChanged?.Invoke();
        }
    }

    private void OnOverlayOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            _config.OverlayShowFps = OverlayFpsCheck.IsChecked == true;
            _config.OverlayShowCpu = OverlayCpuCheck.IsChecked == true;
            _config.OverlayShowGpu = OverlayGpuCheck.IsChecked == true;
            _config.OverlayShowRam = OverlayRamCheck.IsChecked == true;
            _configService.Save(_config);
            this.OverlaySettingsChanged?.Invoke();
        }
    }

    private void OnResetOverlayPosClick(object sender, RoutedEventArgs e)
    {
        this.OverlayResetPositionRequested?.Invoke();
    }

    private static string FormatOpacityLabel(double pct)
    {
        if (!(pct < 1.0))
        {
            return $"{pct:0}%";
        }
        return "全透明";
    }

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            _config.MinimizeToTrayOnClose = MinimizeToTrayCheck.IsChecked == true;
            _configService.Save(_config);
        }
    }

    private void OnRestoreBiosClick(object sender, RoutedEventArgs e)
    {
        SelectGlobalMode(FanProfileMode.BiosAuto);
        _hardwareService.RestoreAllFansToDefault();
        FooterStatusText.Text = "已将所有风扇恢复为 BIOS / 硬件自动控制";
    }

    private void OnRescanClick(object sender, RoutedEventArgs e)
    {
        _hardwareService.Reopen();
        _ = PollOnceAsync();
    }

    private void OnInstallPawnIoClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.MessageBox.Show("将通过 winget 安装 PawnIO 驱动，用于读取 CPU 温度和主板风扇转速。\n\n点击「是」将打开终端运行安装；安装完成后点击「重新检测」即可。", "安装 PawnIO 驱动", MessageBoxButton.YesNo, MessageBoxImage.Asterisk) != MessageBoxResult.Yes)
        {
            return;
        }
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
                Process.Start(new ProcessStartInfo("https://pawnio.eu/")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
            }
        }
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        this.RequestExit?.Invoke();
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

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (object item in (IEnumerable)combo.Items)
        {
            if (item is ComboBoxItem { Tag: var tag2 } comboBoxItem && string.Equals(tag2?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = comboBoxItem;
                break;
            }
        }
    }

    private static Brush TempBrush(float? temp)
    {
        if (!temp.HasValue)
        {
            return new SolidColorBrush(Color.FromRgb(94, 100, 104));
        }
        if (temp.Value >= 82f)
        {
            return new SolidColorBrush(Color.FromRgb(169, 48, 39));
        }
        if (temp.Value >= 70f)
        {
            return new SolidColorBrush(Color.FromRgb(136, 85, 10));
        }
        return new SolidColorBrush(Color.FromRgb(32, 34, 36));
    }

    private static string ModeDisplayName(FanProfileMode mode)
    {
        return mode switch
        {
            FanProfileMode.BiosAuto => "BIOS 自动",
            FanProfileMode.Silent => "静音模式",
            FanProfileMode.Balanced => "平衡模式",
            FanProfileMode.Turbo => "性能模式",
            FanProfileMode.FullSpeed => "全速模式",
            FanProfileMode.Custom => "自定义",
            _ => mode.ToString(),
        };
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
