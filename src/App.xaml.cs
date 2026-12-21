using System.Drawing;
using System.IO;
using System.Windows;
using CoreFan.Models;
using CoreFan.Services;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CoreFan;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private HardwareMonitorService? _hardwareService;
    private ScreenRecordingService? _recordingService;
    private ConfigService? _configService;
    private AppConfig? _config;
    private MainWindow? _mainWindow;
    private OverlayWindow? _overlayWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayOverlayItem;
    private Forms.ToolStripMenuItem? _trayThemeItem;
    private Forms.ToolStripMenuItem? _trayRecordItem;
    private Forms.ToolStripMenuItem? _trayAutoStartItem;
    private Icon? _generatedIcon;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "CoreFan_SingleInstance_Mutex_v1", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("CoreFan 已经在运行中（请查看右下角系统托盘）。", "CoreFan",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash(args.ExceptionObject as Exception);
            SafeRestoreFans();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            SafeRestoreFans();
            System.Windows.MessageBox.Show($"CoreFan 遇到异常：{args.Exception.Message}\n\n详细日志已保存至 %LocalAppData%\\CoreFan\\crash.log",
                "CoreFan", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            ExitApplication();
        };
        SystemEvents.SessionEnding += (_, _) => SafeRestoreFans();

        _configService = new ConfigService();
        _config = _configService.Load();

        // Default silent auto-start & minimize-to-tray on first elevated launch
        if (!_config.AutoStartInitialized && HardwareMonitorService.CheckIsAdministrator())
        {
            _config.MinimizeToTrayOnClose = true;
            var (ok, _) = StartupTaskService.SetEnabled(true, startMinimized: true);
            if (ok)
                _config.AutoStartInitialized = true;
            _configService.Save(_config);
        }

        ThemeService.ApplyTheme(_config.IsLightTheme);
        ThemeService.ThemeChanged += isLight =>
        {
            if (_trayThemeItem is not null)
                _trayThemeItem.Text = isLight ? "切换为夜间模式" : "切换为白天模式";
        };

        _hardwareService = new HardwareMonitorService();
        _hardwareService.Open();

        _recordingService = new ScreenRecordingService();
        _recordingService.StateChanged += () => Dispatcher.BeginInvoke(SyncRecordingTrayAndOverlay);

        _mainWindow = new MainWindow(_hardwareService, _recordingService, _configService, _config);
        _mainWindow.RequestExit += ExitApplication;
        _mainWindow.AutoStartChanged += enabled =>
        {
            if (_trayAutoStartItem is not null)
                _trayAutoStartItem.Checked = enabled;
        };
        _mainWindow.SnapshotUpdated += OnSnapshotUpdated;
        _mainWindow.OverlayToggled += SetOverlayVisible;
        _mainWindow.OverlaySettingsChanged += () =>
        {
            if (_config is not null)
                _overlayWindow?.ApplyDisplaySettings(_config);
        };
        _mainWindow.OverlayResetPositionRequested += () => _overlayWindow?.ResetPosition();
        _mainWindow.MainWindowActiveStateChanged += OnMainWindowActiveStateChanged;

        _overlayWindow = new OverlayWindow(_config);
        _overlayWindow.PositionCommitted += (left, top) =>
        {
            if (_config is null || _configService is null) return;
            _config.OverlayLeft = left;
            _config.OverlayTop = top;
            _configService.Save(_config);
        };

        InitTrayIcon();

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
                              || _config.StartMinimized;
        if (!startMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            // Ensure polling loop starts even when launched minimized to tray
            _mainWindow.StartPollingWhenHidden();
        }

        if (_config.ShowOverlay)
        {
            _overlayWindow.SetDraggableMode(!startMinimized);
            _overlayWindow.Show();
        }
    }

    private void InitTrayIcon()
    {
        _generatedIcon = CreateFanTrayIcon();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowMainWindow());
        _trayOverlayItem = new Forms.ToolStripMenuItem("显示桌面悬浮条")
        {
            CheckOnClick = false,
            Checked = _config?.ShowOverlay == true
        };
        _trayOverlayItem.Click += (_, _) => ToggleOverlayFromTray();
        menu.Items.Add(_trayOverlayItem);

        _trayThemeItem = new Forms.ToolStripMenuItem(_config?.IsLightTheme == true ? "切换为夜间模式" : "切换为白天模式");
        _trayThemeItem.Click += (_, _) =>
        {
            if (_config is not null)
                _mainWindow?.SetTheme(!_config.IsLightTheme);
        };
        menu.Items.Add(_trayThemeItem);

        menu.Items.Add(new Forms.ToolStripSeparator());
        _trayRecordItem = new Forms.ToolStripMenuItem("● 开始录屏 (Alt+F9)");
        _trayRecordItem.Click += (_, _) => _mainWindow?.TriggerToggleRecording();
        menu.Items.Add(_trayRecordItem);
        menu.Items.Add("打开录屏目录", null, (_, _) =>
        {
            if (_config is not null)
                ScreenRecordingService.OpenRecordingLocation(_config, _recordingService?.LastCompletedFilePath);
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("模式：默认自动 (BIOS/VBIOS)", null, (_, _) => _mainWindow?.SelectGlobalMode(FanProfileMode.BiosAuto));
        menu.Items.Add("模式：静音", null, (_, _) => _mainWindow?.SelectGlobalMode(FanProfileMode.Silent));
        menu.Items.Add("模式：平衡", null, (_, _) => _mainWindow?.SelectGlobalMode(FanProfileMode.Balanced));
        menu.Items.Add("模式：性能", null, (_, _) => _mainWindow?.SelectGlobalMode(FanProfileMode.Turbo));
        menu.Items.Add("模式：全速", null, (_, _) => _mainWindow?.SelectGlobalMode(FanProfileMode.FullSpeed));
        menu.Items.Add("模式：自定义", null, (_, _) => _mainWindow?.SelectGlobalMode(FanProfileMode.Custom));
        menu.Items.Add(new Forms.ToolStripSeparator());

        _trayAutoStartItem = new Forms.ToolStripMenuItem("开机静默自启")
        {
            CheckOnClick = false,
            Checked = StartupTaskService.IsEnabled()
        };
        _trayAutoStartItem.Click += (_, _) => ToggleAutoStartFromTray();
        menu.Items.Add(_trayAutoStartItem);

        menu.Items.Add("彻底退出（恢复默认风扇控制）", null, (_, _) => ExitApplication());

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "CoreFan - 硬件监控与风扇调速",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ToggleAutoStartFromTray()
    {
        bool currentlyEnabled = StartupTaskService.IsEnabled();
        bool wantEnable = !currentlyEnabled;
        var (ok, msg) = StartupTaskService.SetEnabled(wantEnable, startMinimized: true);
        if (!ok)
        {
            System.Windows.MessageBox.Show(msg, "CoreFan", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_trayAutoStartItem is not null)
            _trayAutoStartItem.Checked = wantEnable;
        _mainWindow?.SetAutoStartChecked(wantEnable);
        if (_config is not null && _configService is not null)
        {
            _config.AutoStartInitialized = true;
            _configService.Save(_config);
        }
    }

    private void ToggleOverlayFromTray()
    {
        if (_config is null || _configService is null) return;
        bool next = !_config.ShowOverlay;
        _config.ShowOverlay = next;
        _configService.Save(_config);
        _mainWindow?.SetShowOverlayChecked(next);
        SetOverlayVisible(next);
    }

    private void SetOverlayVisible(bool show)
    {
        Dispatcher.Invoke(() =>
        {
            if (_trayOverlayItem is not null)
                _trayOverlayItem.Checked = show;

            if (_overlayWindow is null) return;
            if (show)
            {
                bool mainActive = _mainWindow is not null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized;
                _overlayWindow.SetDraggableMode(mainActive);
                if (!_overlayWindow.IsVisible)
                    _overlayWindow.Show();
            }
            else
            {
                if (_overlayWindow.IsVisible)
                    _overlayWindow.Hide();
            }
        });
    }

    private void OnMainWindowActiveStateChanged(bool mainWindowActive)
    {
        _overlayWindow?.SetDraggableMode(mainWindowActive);
    }

    private void SyncRecordingTrayAndOverlay()
    {
        bool rec = _recordingService?.IsRecording == true;
        if (_trayRecordItem is not null)
            _trayRecordItem.Text = rec ? "■ 停止录屏 (Alt+F9)" : "● 开始录屏 (Alt+F9)";
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
            _overlayWindow.UpdateRecordingStatus(rec, _recordingService?.Elapsed ?? TimeSpan.Zero);
    }

    private void OnSnapshotUpdated(HardwareSnapshot snap)
    {
        UpdateTrayTooltip(snap);
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
        {
            _overlayWindow.UpdateRecordingStatus(_recordingService?.IsRecording == true, _recordingService?.Elapsed ?? TimeSpan.Zero);
            _overlayWindow.UpdateSnapshot(snap);
        }
    }

    private void UpdateTrayTooltip(HardwareSnapshot snap)
    {
        if (_trayIcon is null) return;
        string cpu = snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0}°C" : "--";
        string gpu = snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0}°C" : "--";
        string text = $"CoreFan | CPU {cpu} · GPU {gpu}";
        if (text.Length > 63) text = text[..63];
        _trayIcon.Text = text;
    }

    public void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;

        try { _recordingService?.Dispose(); } catch { }
        _recordingService = null;
        try { _mainWindow?.PrepareForExit(); } catch { }
        try { _overlayWindow?.Close(); } catch { }
        _overlayWindow = null;
        SafeRestoreFans();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _generatedIcon?.Dispose();
        _generatedIcon = null;

        _hardwareService?.Dispose();
        _hardwareService = null;

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        Shutdown();
    }

    private static void LogCrash(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoreFan");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
        }
        catch { }
    }

    private void SafeRestoreFans()
    {
        try { _hardwareService?.RestoreAllFansToDefault(); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SafeRestoreFans();
        base.OnExit(e);
    }

    private static Icon CreateFanTrayIcon()
    {
        try
        {
            var streamInfo = GetResourceStream(new Uri("pack://application:,,,/CoreFan;component/Assets/CoreFan.ico", UriKind.Absolute));
            if (streamInfo?.Stream is not null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s, new System.Drawing.Size(32, 32));
            }
        }
        catch
        {
            // Fallback to associated executable icon if resource stream fails
        }

        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            var extracted = Icon.ExtractAssociatedIcon(exePath);
            if (extracted is not null) return extracted;
        }

        return (Icon)SystemIcons.Application.Clone();
    }
}
