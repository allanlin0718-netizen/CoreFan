// UI code recovered from the published CoreFan 5d2a8eb assembly and adapted for AXIS.
using System;
using OverlayWindow = CoreFan.OverlayWindow;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Resources;
using System.Windows.Threading;
using CoreFan.Models;
using CoreFan.Services;
using Microsoft.Win32;

namespace AxisStudio;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;

    private HardwareMonitorService? _hardwareService;

    private ScreenRecordingService? _recordingService;

    private ConfigService? _configService;

    private AppConfig? _config;

    private MainWindow? _mainWindow;

    private OverlayWindow? _overlayWindow;

    private NotifyIcon? _trayIcon;

    private ToolStripMenuItem? _trayOverlayItem;

    private ToolStripMenuItem? _trayRecordItem;

    private Icon? _generatedIcon;

    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstanceMutex = new Mutex(initiallyOwned: true, "CoreFan_SingleInstance_Mutex_v1", out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("CoreFan 已经在运行中（请查看右下角系统托盘）。", "CoreFan", MessageBoxButton.OK, MessageBoxImage.Asterisk);
            Shutdown();
            return;
        }
        AppDomain.CurrentDomain.UnhandledException += delegate(object _, UnhandledExceptionEventArgs args)
        {
            LogCrash(args.ExceptionObject as Exception);
            SafeRestoreFans();
        };
        base.DispatcherUnhandledException += delegate(object _, DispatcherUnhandledExceptionEventArgs args)
        {
            LogCrash(args.Exception);
            SafeRestoreFans();
            System.Windows.MessageBox.Show("CoreFan 遇到异常：" + args.Exception.Message + "\n\n详细日志已保存至 %LocalAppData%\\CoreFan\\crash.log", "CoreFan", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            ExitApplication();
        };
        SystemEvents.SessionEnding += delegate
        {
            SafeRestoreFans();
        };
        _configService = new ConfigService();
        _config = _configService.Load();
        _hardwareService = new HardwareMonitorService();
        _hardwareService.Open();
        _recordingService = new ScreenRecordingService();
        _recordingService.StateChanged += delegate
        {
            base.Dispatcher.BeginInvoke(new Action(SyncRecordingTrayAndOverlay));
        };
        _mainWindow = new MainWindow(_hardwareService, _recordingService, _configService, _config);
        _mainWindow.RequestExit += ExitApplication;
        _mainWindow.SnapshotUpdated += OnSnapshotUpdated;
        _mainWindow.OverlayToggled += SetOverlayVisible;
        _mainWindow.OverlaySettingsChanged += delegate
        {
            if (_config != null)
            {
                _overlayWindow?.ApplyDisplaySettings(_config);
            }
        };
        _mainWindow.OverlayResetPositionRequested += delegate
        {
            _overlayWindow?.ResetPosition();
        };
        _mainWindow.MainWindowActiveStateChanged += OnMainWindowActiveStateChanged;
        _overlayWindow = new OverlayWindow(_config);
        _overlayWindow.PositionCommitted += delegate(double left, double top)
        {
            if (_config != null && _configService != null)
            {
                _config.OverlayLeft = left;
                _config.OverlayTop = top;
                _configService.Save(_config);
            }
        };
        InitTrayIcon();
        bool flag = e.Args.Any((string a) => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) || _config.StartMinimized;
        if (!flag)
        {
            _mainWindow.Show();
        }
        else
        {
            _mainWindow.StartPollingWhenHidden();
        }
        if (_config.ShowOverlay)
        {
            _overlayWindow.SetDraggableMode(!flag);
            _overlayWindow.Show();
        }
    }

    private void InitTrayIcon()
    {
        _generatedIcon = CreateFanTrayIcon();
        ContextMenuStrip contextMenuStrip = new ContextMenuStrip();
        contextMenuStrip.Items.Add("显示主窗口", null, delegate
        {
            ShowMainWindow();
        });
        _trayOverlayItem = new ToolStripMenuItem("显示桌面悬浮条")
        {
            CheckOnClick = false,
            Checked = (_config?.ShowOverlay ?? false)
        };
        _trayOverlayItem.Click += delegate
        {
            ToggleOverlayFromTray();
        };
        contextMenuStrip.Items.Add(_trayOverlayItem);
        contextMenuStrip.Items.Add(new ToolStripSeparator());
        _trayRecordItem = new ToolStripMenuItem("● 开始录屏 (Alt+F9)");
        _trayRecordItem.Click += delegate
        {
            _mainWindow?.TriggerToggleRecording();
        };
        contextMenuStrip.Items.Add(_trayRecordItem);
        contextMenuStrip.Items.Add("打开录屏目录", null, delegate
        {
            if (_config != null)
            {
                ScreenRecordingService.OpenRecordingLocation(_config, _recordingService?.LastCompletedFilePath);
            }
        });
        contextMenuStrip.Items.Add(new ToolStripSeparator());
        contextMenuStrip.Items.Add("模式：BIOS 自动", null, delegate
        {
            _mainWindow?.SelectGlobalMode(FanProfileMode.BiosAuto);
        });
        contextMenuStrip.Items.Add("模式：静音", null, delegate
        {
            _mainWindow?.SelectGlobalMode(FanProfileMode.Silent);
        });
        contextMenuStrip.Items.Add("模式：平衡", null, delegate
        {
            _mainWindow?.SelectGlobalMode(FanProfileMode.Balanced);
        });
        contextMenuStrip.Items.Add("模式：性能", null, delegate
        {
            _mainWindow?.SelectGlobalMode(FanProfileMode.Turbo);
        });
        contextMenuStrip.Items.Add("模式：全速", null, delegate
        {
            _mainWindow?.SelectGlobalMode(FanProfileMode.FullSpeed);
        });
        contextMenuStrip.Items.Add("模式：自定义", null, delegate
        {
            _mainWindow?.SelectGlobalMode(FanProfileMode.Custom);
        });
        contextMenuStrip.Items.Add(new ToolStripSeparator());
        contextMenuStrip.Items.Add("退出（自动恢复 BIOS 风扇控制）", null, delegate
        {
            ExitApplication();
        });
        _trayIcon = new NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "CoreFan - 硬件监控与风扇调速",
            ContextMenuStrip = contextMenuStrip,
            Visible = true
        };
        _trayIcon.DoubleClick += delegate
        {
            ShowMainWindow();
        };
    }

    private void ShowMainWindow()
    {
        if (_mainWindow != null)
        {
            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
        }
    }

    private void ToggleOverlayFromTray()
    {
        if (_config != null && _configService != null)
        {
            bool flag = !_config.ShowOverlay;
            _config.ShowOverlay = flag;
            _configService.Save(_config);
            _mainWindow?.SetShowOverlayChecked(flag);
            SetOverlayVisible(flag);
        }
    }

    private void SetOverlayVisible(bool show)
    {
        base.Dispatcher.Invoke(delegate
        {
            if (_trayOverlayItem != null)
            {
                _trayOverlayItem.Checked = show;
            }
            if (_overlayWindow != null)
            {
                if (show)
                {
                    bool draggableMode = _mainWindow != null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized;
                    _overlayWindow.SetDraggableMode(draggableMode);
                    if (!_overlayWindow.IsVisible)
                    {
                        _overlayWindow.Show();
                    }
                }
                else if (_overlayWindow.IsVisible)
                {
                    _overlayWindow.Hide();
                }
            }
        });
    }

    private void OnMainWindowActiveStateChanged(bool mainWindowActive)
    {
        _overlayWindow?.SetDraggableMode(mainWindowActive);
    }

    private void SyncRecordingTrayAndOverlay()
    {
        bool flag = _recordingService?.IsRecording ?? false;
        if (_trayRecordItem != null)
        {
            _trayRecordItem.Text = (flag ? "■ 停止录屏 (Alt+F9)" : "● 开始录屏 (Alt+F9)");
        }
        if (_overlayWindow != null && _overlayWindow.IsVisible)
        {
            _overlayWindow.UpdateRecordingStatus(flag, _recordingService?.Elapsed ?? TimeSpan.Zero);
        }
    }

    private void OnSnapshotUpdated(HardwareSnapshot snap)
    {
        UpdateTrayTooltip(snap);
        if (_overlayWindow != null && _overlayWindow.IsVisible)
        {
            _overlayWindow.UpdateRecordingStatus(_recordingService?.IsRecording ?? false, _recordingService?.Elapsed ?? TimeSpan.Zero);
            _overlayWindow.UpdateSnapshot(snap);
        }
    }

    private void UpdateTrayTooltip(HardwareSnapshot snap)
    {
        if (_trayIcon != null)
        {
            string text = (snap.CpuTempC.HasValue ? $"{snap.CpuTempC.Value:0}°C" : "--");
            string text2 = (snap.GpuTempC.HasValue ? $"{snap.GpuTempC.Value:0}°C" : "--");
            string text3 = "CoreFan | CPU " + text + " · GPU " + text2;
            if (text3.Length > 63)
            {
                text3 = text3.Substring(0, 63);
            }
            _trayIcon.Text = text3;
        }
    }

    public void ExitApplication()
    {
        if (!_isExiting)
        {
            _isExiting = true;
            try
            {
                _recordingService?.Dispose();
            }
            catch
            {
            }
            _recordingService = null;
            try
            {
                _mainWindow?.PrepareForExit();
            }
            catch
            {
            }
            try
            {
                _overlayWindow?.Close();
            }
            catch
            {
            }
            _overlayWindow = null;
            SafeRestoreFans();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            _generatedIcon?.Dispose();
            _generatedIcon = null;
            _hardwareService?.Dispose();
            _hardwareService = null;
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
            }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
        }
    }

    private static void LogCrash(Exception? ex)
    {
        if (ex == null)
        {
            return;
        }
        try
        {
            string text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoreFan");
            Directory.CreateDirectory(text);
            File.AppendAllText(Path.Combine(text, "crash.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n\r\n");
        }
        catch
        {
        }
    }

    private void SafeRestoreFans()
    {
        try
        {
            _hardwareService?.RestoreAllFansToDefault();
        }
        catch
        {
        }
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
            StreamResourceInfo resourceStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/CoreFan;component/Assets/CoreFan.ico", UriKind.Absolute));
            if (resourceStream?.Stream != null)
            {
                using (Stream stream = resourceStream.Stream)
                {
                    return new Icon(stream, new System.Drawing.Size(32, 32));
                }
            }
        }
        catch
        {
        }
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            Icon? icon = Icon.ExtractAssociatedIcon(processPath);
            if (icon != null)
            {
                return icon;
            }
        }
        return (Icon)SystemIcons.Application.Clone();
    }
}
