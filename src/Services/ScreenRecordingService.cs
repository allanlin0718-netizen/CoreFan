using System.Diagnostics;
using System.IO;
using CoreFan.Models;
using ScreenRecorderLib;

namespace CoreFan.Services;

public sealed class ScreenRecordingService : IDisposable
{
    private readonly object _sync = new();
    private Recorder? _recorder;
    private MultiTrackMp4Session? _multiTrackSession;
    private readonly Stopwatch _elapsedTimer = new();
    private ManualResetEventSlim? _finishGate;
    private volatile bool _isRecording;
    private volatile bool _isFinishing;
    private bool _disposed;

    public bool IsRecording => _isRecording;
    public bool IsFinishing => _isFinishing;
    public TimeSpan Elapsed => _isRecording ? _elapsedTimer.Elapsed : TimeSpan.Zero;
    public string? CurrentFilePath { get; private set; }
    public string? LastCompletedFilePath { get; private set; }

    public event Action? StateChanged;
    public event Action<string>? RecordingCompleted;
    public event Action<string>? RecordingFailed;

    public static string ResolveOutputDirectory(AppConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.RecordingDirectory))
            return config.RecordingDirectory;

        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            for (int depth = 0; depth < 4 && dir is not null; depth++)
            {
                if (dir.Name.Equals("software", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
                    return dir.Parent.FullName;
                dir = dir.Parent;
            }
        }
        catch { }

        if (Directory.Exists(@"D:\"))
            return @"D:\";

        return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
    }

    public (bool Started, string Message) Toggle(AppConfig config)
    {
        if (_isFinishing)
            return (false, "正在封装上一段录屏，请稍候...");

        if (_isRecording)
        {
            Stop();
            return (false, "正在保存录屏...");
        }

        return Start(config);
    }

    public (bool Started, string Message) Start(AppConfig config)
    {
        lock (_sync)
        {
            if (_disposed || _isRecording || _isFinishing)
                return (false, "录屏已在运行中");

            try
            {
                string outDir = ResolveOutputDirectory(config);
                Directory.CreateDirectory(outDir);

                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                string outPath = Path.Combine(outDir, $"{stamp}.mp4");
                int suffix = 2;
                while (File.Exists(outPath))
                {
                    outPath = Path.Combine(outDir, $"{stamp}_{suffix}.mp4");
                    suffix++;
                }

                int fps = config.RecordingFps == 30 ? 30 : 60;
                var (width, height, bitrate) = GetEncodingSpec(config.RecordingResolution, fps);
                bool useThreeTrackAudio = config.RecordSystemAudio && config.RecordMicrophone;

                var options = new RecorderOptions
                {
                    SourceOptions = SourceOptions.MainMonitor,
                    OutputOptions = new OutputOptions
                    {
                        RecorderMode = RecorderMode.Video,
                        OutputFrameSize = width > 0 ? new ScreenSize(width, height) : null,
                        Stretch = StretchMode.Uniform
                    },
                    VideoEncoderOptions = new VideoEncoderOptions
                    {
                        Bitrate = bitrate,
                        Framerate = fps,
                        IsFixedFramerate = false,
                        IsHardwareEncodingEnabled = true,
                        IsLowLatencyEnabled = false,
                        IsFragmentedMp4Enabled = true,
                        Encoder = new H264VideoEncoder
                        {
                            BitrateMode = H264BitrateControlMode.CBR,
                            EncoderProfile = H264Profile.High
                        }
                    },
                    AudioOptions = new AudioOptions
                    {
                        // When both System & Mic are enabled, MultiTrackMp4Session captures & muxes
                        // Track 1 (Mixed), Track 2 (System), and Track 3 (Mic) in real time!
                        IsAudioEnabled = !useThreeTrackAudio && (config.RecordSystemAudio || config.RecordMicrophone),
                        IsOutputDeviceEnabled = !useThreeTrackAudio && config.RecordSystemAudio,
                        IsInputDeviceEnabled = !useThreeTrackAudio && config.RecordMicrophone,
                        Bitrate = AudioBitrate.bitrate_192kbps
                    },
                    MouseOptions = new MouseOptions
                    {
                        IsMousePointerEnabled = true,
                        IsMouseClicksDetected = false
                    }
                };

                _finishGate?.Dispose();
                _finishGate = new ManualResetEventSlim(false);
                CurrentFilePath = outPath;
                _elapsedTimer.Restart();
                _isRecording = true;

                // Always create & start Media Foundation COM Recorder on an MTA ThreadPool thread
                // so it never binds to or deadlocks the WPF STA UI message pump!
                _ = Task.Run(() =>
                {
                    try
                    {
                        MultiTrackMp4Session? muxSession = useThreeTrackAudio
                            ? new MultiTrackMp4Session(outPath, fps, bitrate)
                            : null;

                        var rec = Recorder.CreateRecorder(options);
                        rec.OnStatusChanged += OnRecorderStatusChanged;
                        rec.OnRecordingComplete += OnRecorderComplete;
                        rec.OnRecordingFailed += OnRecorderFailed;
                        lock (_sync)
                        {
                            _multiTrackSession = muxSession;
                            _recorder = rec;
                        }

                        if (muxSession is not null)
                            rec.Record(muxSession);
                        else
                            rec.Record(outPath);
                    }
                    catch (Exception ex)
                    {
                        lock (_sync)
                        {
                            CleanupRecorderLocked();
                        }
                        StateChanged?.Invoke();
                        RecordingFailed?.Invoke(ex.Message);
                    }
                });

                StateChanged?.Invoke();
                return (true, $"开始录屏：{Path.GetFileName(outPath)}");
            }
            catch (Exception ex)
            {
                CleanupRecorderLocked();
                return (false, $"启动录屏失败：{ex.Message}");
            }
        }
    }

    public void Stop()
    {
        Recorder? rec;
        lock (_sync)
        {
            if (!_isRecording || _recorder is null) return;
            _isFinishing = true;
            _multiTrackSession?.StopAudioCapture();
            rec = _recorder;
        }
        StateChanged?.Invoke();

        _ = Task.Run(() =>
        {
            try
            {
                rec.Stop();
            }
            catch
            {
                lock (_sync)
                {
                    CleanupRecorderLocked();
                }
                StateChanged?.Invoke();
            }
        });
    }

    public void StopAndWait(int timeoutMs = 4000)
    {
        ManualResetEventSlim? gate;
        lock (_sync)
        {
            if (!_isRecording && !_isFinishing) return;
            gate = _finishGate;
        }

        Stop();
        try { gate?.Wait(timeoutMs); } catch { }
    }

    private void OnRecorderStatusChanged(object? sender, RecordingStatusEventArgs e)
    {
        if (e.Status == RecorderStatus.Recording)
        {
            lock (_sync)
            {
                _multiTrackSession?.NotifyVideoCaptureStarted();
            }
            _elapsedTimer.Restart();
            _isRecording = true;
            _isFinishing = false;
            StateChanged?.Invoke();
        }
        else if (e.Status == RecorderStatus.Finishing)
        {
            _isFinishing = true;
            StateChanged?.Invoke();
        }
    }

    private void OnRecorderComplete(object? sender, RecordingCompleteEventArgs e)
    {
        string saved;
        MultiTrackMp4Session? mux;
        lock (_sync)
        {
            saved = !string.IsNullOrWhiteSpace(e.FilePath) ? e.FilePath : (CurrentFilePath ?? string.Empty);
            mux = _multiTrackSession;
            _multiTrackSession = null;
        }

        // Finalize multi-track MP4 sink before notifying UI completion
        try { mux?.CompleteAndFinalize(); } catch { }
        try { mux?.Dispose(); } catch { }

        lock (_sync)
        {
            LastCompletedFilePath = saved;
            CleanupRecorderLocked();
        }
        StateChanged?.Invoke();
        RecordingCompleted?.Invoke(saved);
    }

    private void OnRecorderFailed(object? sender, RecordingFailedEventArgs e)
    {
        string err = string.IsNullOrWhiteSpace(e.Error) ? "未知录屏错误" : e.Error;
        lock (_sync)
        {
            CleanupRecorderLocked();
        }
        StateChanged?.Invoke();
        RecordingFailed?.Invoke(err);
    }

    private void CleanupRecorderLocked()
    {
        _elapsedTimer.Reset();
        _isRecording = false;
        _isFinishing = false;
        CurrentFilePath = null;

        var oldMux = _multiTrackSession;
        _multiTrackSession = null;
        var oldRec = _recorder;
        _recorder = null;
        try { _finishGate?.Set(); } catch { }

        if (oldMux is not null)
        {
            _ = Task.Run(() =>
            {
                try { oldMux.Dispose(); } catch { }
            });
        }

        if (oldRec is not null)
        {
            oldRec.OnStatusChanged -= OnRecorderStatusChanged;
            oldRec.OnRecordingComplete -= OnRecorderComplete;
            oldRec.OnRecordingFailed -= OnRecorderFailed;

            // Never Dispose C++/CLI Recorder synchronously inside its own native callback thread (avoids self-join deadlock)
            _ = Task.Run(() =>
            {
                try { oldRec.Dispose(); } catch { }
            });
        }
    }

    private static (int Width, int Height, int Bitrate) GetEncodingSpec(RecordingResolutionPreset preset, int fps)
    {
        bool is60 = fps >= 50;
        return preset switch
        {
            RecordingResolutionPreset.Fhd1080p => (1920, 1080, is60 ? 16_000_000 : 10_000_000),
            RecordingResolutionPreset.Qhd2K => (2560, 1440, is60 ? 25_000_000 : 16_000_000),
            RecordingResolutionPreset.Native4K => (0, 0, is60 ? 45_000_000 : 28_000_000), // 0x0 keeps native monitor size
            _ => (2560, 1440, 25_000_000)
        };
    }

    public static void OpenRecordingLocation(AppConfig config, string? lastFilePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(lastFilePath) && File.Exists(lastFilePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{lastFilePath}\"",
                    UseShellExecute = true
                });
                return;
            }

            string dir = ResolveOutputDirectory(config);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopAndWait(3500);
        _disposed = true;
        lock (_sync)
        {
            CleanupRecorderLocked();
            _finishGate?.Dispose();
            _finishGate = null;
        }
    }
}
