using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CoreFan.Models;

namespace CoreFan.Services;

public sealed class FpsMonitorService : IDisposable
{
    private const string SessionName = "CoreFanFpsTrace";
    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const byte TRACE_LEVEL_INFORMATION = 4;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private static readonly ulong InvalidTraceHandle = unchecked((ulong)-1);

    private static readonly Guid DxgiProvider = new("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");
    private static readonly Guid D3d9Provider = new("783aca0a-790e-4d7f-8451-aa850511c6b9");
    private static readonly Guid DxgKrnlProvider = new("802ec45a-1e99-4b83-9920-87c98277ba9d");

    private sealed class PidTracker
    {
        public readonly object Lock = new();
        public readonly List<long> Timestamps = new(512);
        public long LastHighLevelQpc;
        public long LastAnyQpc;
    }

    private readonly ConcurrentDictionary<int, PidTracker> _trackers = new();
    private readonly ConcurrentDictionary<int, string> _processNames = new();
    private readonly int _selfPid = Environment.ProcessId;
    private readonly EventRecordCallbackDelegate _eventCallback;

    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidTraceHandle;
    private Thread? _traceThread;
    private volatile bool _running;
    private volatile bool _etwActive;
    private bool _disposed;

    public bool IsEtwActive => _etwActive;

    public FpsMonitorService()
    {
        // Keep delegate rooted for GC safety during ProcessTrace
        _eventCallback = OnEventRecord;
    }

    public void Start()
    {
        if (_running || _disposed) return;
        _running = true;

        try
        {
            StopExistingSession();

            int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
            int totalSize = propsSize + (SessionName.Length + 1) * 2 + 256;
            IntPtr propsPtr = Marshal.AllocHGlobal(totalSize);
            try
            {
                ZeroMemory(propsPtr, totalSize);
                var props = new EVENT_TRACE_PROPERTIES
                {
                    Wnode = new WNODE_HEADER
                    {
                        BufferSize = (uint)totalSize,
                        ClientContext = 1, // QPC timestamps matching Stopwatch.Frequency
                        Flags = WNODE_FLAG_TRACED_GUID
                    },
                    BufferSize = 64,
                    MinimumBuffers = 4,
                    MaximumBuffers = 32,
                    LogFileMode = EVENT_TRACE_REAL_TIME_MODE,
                    FlushTimer = 1,
                    LoggerNameOffset = (uint)propsSize
                };
                Marshal.StructureToPtr(props, propsPtr, false);

                uint status = StartTraceW(out _sessionHandle, SessionName, propsPtr);
                if (status != 0)
                {
                    _running = false;
                    _etwActive = false;
                    return;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(propsPtr);
            }

            // Enable DXGI (Present 42 & 55), D3D9 (Present 1), and DxgKrnl (Present 184 & 251 for Vulkan/OpenGL)
            var dxgi = DxgiProvider;
            _ = EnableTraceEx2(_sessionHandle, ref dxgi, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_INFORMATION, 0x2, 0, 0, IntPtr.Zero);

            var d3d9 = D3d9Provider;
            _ = EnableTraceEx2(_sessionHandle, ref d3d9, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_INFORMATION, 0x2, 0, 0, IntPtr.Zero);

            var dxgk = DxgKrnlProvider;
            _ = EnableTraceEx2(_sessionHandle, ref dxgk, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_INFORMATION, 0x1, 0, 0, IntPtr.Zero);

            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = SessionName,
                LogFileMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                EventCallback = _eventCallback
            };

            _traceHandle = OpenTraceW(ref logfile);
            if (_traceHandle == InvalidTraceHandle)
            {
                Stop();
                return;
            }

            _etwActive = true;
            _traceThread = new Thread(RunTraceLoop)
            {
                IsBackground = true,
                Name = "CoreFan-ETW-FPS",
                Priority = ThreadPriority.BelowNormal
            };
            _traceThread.Start();
        }
        catch
        {
            _etwActive = false;
            _running = false;
        }
    }

    private void RunTraceLoop()
    {
        try
        {
            ulong handle = _traceHandle;
            if (handle != InvalidTraceHandle)
                _ = ProcessTrace(ref handle, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Expected on teardown
        }
        finally
        {
            _etwActive = false;
        }
    }

    private void OnEventRecord(IntPtr eventRecordPtr)
    {
        if (!_running || eventRecordPtr == IntPtr.Zero) return;

        // EVENT_RECORD starts directly with EVENT_HEADER (80 bytes)
        int pid = Marshal.ReadInt32(eventRecordPtr, 12);
        if (pid <= 4 || pid == _selfPid) return;

        ushort eventId = (ushort)Marshal.ReadInt16(eventRecordPtr, 40);
        Guid providerId = ReadGuid(eventRecordPtr, 24);

        bool isHighLevel;
        if (providerId == DxgiProvider && (eventId == 42 || eventId == 55))
        {
            isHighLevel = true;
        }
        else if (providerId == D3d9Provider && eventId == 1)
        {
            isHighLevel = true;
        }
        else if (providerId == DxgKrnlProvider && (eventId == 184 || eventId == 251))
        {
            isHighLevel = false;
        }
        else
        {
            return;
        }

        long qpc = Marshal.ReadInt64(eventRecordPtr, 16);
        if (qpc <= 0) qpc = Stopwatch.GetTimestamp();

        var tracker = _trackers.GetOrAdd(pid, _ => new PidTracker());
        lock (tracker.Lock)
        {
            long twoSecTicks = Stopwatch.Frequency * 2;
            if (isHighLevel)
            {
                tracker.LastHighLevelQpc = qpc;
            }
            else if (tracker.LastHighLevelQpc > 0 && (qpc - tracker.LastHighLevelQpc) < twoSecTicks)
            {
                // Avoid double counting DX9/10/11/12 frames already captured via DXGI/D3D9
                return;
            }

            tracker.LastAnyQpc = qpc;
            tracker.Timestamps.Add(qpc);
            if (tracker.Timestamps.Count > 2400)
                tracker.Timestamps.RemoveRange(0, tracker.Timestamps.Count - 1600);
        }
    }

    public FpsSnapshot Sample()
    {
        var snap = new FpsSnapshot
        {
            IsEtwActive = _etwActive,
            DisplayRefreshHz = GetCurrentDisplayRefreshHz()
        };

        if (!_etwActive) return snap;

        long nowQpc = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        long activeWindowTicks = (long)(freq * 1.25);
        long metricWindowTicks = freq;            // 1.0s rolling window for live FPS
        long lowWindowTicks = (long)(freq * 2.5); // 2.5s window for 1% Low stability
        long pruneTicks = freq * 6;

        int fgPid = GetForegroundPid();

        // Collect recent candidates and prune idle trackers
        int? chosenPid = null;
        int bestOtherCount = 0;
        int? bestOtherPid = null;
        int? dwmPid = null;
        int dwmCount = 0;

        foreach (var (pid, tracker) in _trackers)
        {
            int recentCount = 0;
            bool stale = false;
            lock (tracker.Lock)
            {
                if (nowQpc - tracker.LastAnyQpc > pruneTicks)
                {
                    stale = true;
                }
                else
                {
                    // Trim timestamps older than 3.0s
                    long keepCutoff = nowQpc - freq * 3;
                    int removeIdx = 0;
                    while (removeIdx < tracker.Timestamps.Count && tracker.Timestamps[removeIdx] < keepCutoff)
                        removeIdx++;
                    if (removeIdx > 0)
                        tracker.Timestamps.RemoveRange(0, removeIdx);

                    long activeCutoff = nowQpc - activeWindowTicks;
                    for (int i = tracker.Timestamps.Count - 1; i >= 0; i--)
                    {
                        if (tracker.Timestamps[i] >= activeCutoff) recentCount++;
                        else break;
                    }
                }
            }

            if (stale)
            {
                _trackers.TryRemove(pid, out _);
                _processNames.TryRemove(pid, out _);
                continue;
            }

            if (recentCount < 2) continue;

            string procName = ResolveProcessName(pid);
            if (procName.Equals("dwm", StringComparison.OrdinalIgnoreCase))
            {
                dwmPid = pid;
                dwmCount = recentCount;
                continue;
            }

            if (pid == fgPid && pid != _selfPid)
            {
                chosenPid = pid;
                break;
            }

            if (recentCount > bestOtherCount)
            {
                bestOtherCount = recentCount;
                bestOtherPid = pid;
            }
        }

        // Priority: Foreground app -> Highest-FPS active 3D/media app -> DWM desktop compositor
        chosenPid ??= (bestOtherCount >= 4 ? bestOtherPid : null) ?? (dwmCount >= 2 ? dwmPid : bestOtherPid);

        if (!chosenPid.HasValue || !_trackers.TryGetValue(chosenPid.Value, out var target))
        {
            snap.Fps = 0;
            snap.TargetProcessName = "画面静止";
            return snap;
        }

        List<long> windowStamps;
        List<long> lowStamps;
        lock (target.Lock)
        {
            long cutoff1 = nowQpc - metricWindowTicks;
            long cutoff2 = nowQpc - lowWindowTicks;
            windowStamps = target.Timestamps.Where(t => t >= cutoff1).ToList();
            lowStamps = target.Timestamps.Where(t => t >= cutoff2).ToList();
        }

        string name = ResolveProcessName(chosenPid.Value);
        snap.TargetProcessName = name.Equals("dwm", StringComparison.OrdinalIgnoreCase) ? "桌面合成" : name;

        if (windowStamps.Count >= 2)
        {
            double elapsedSec = (windowStamps[^1] - windowStamps[0]) / (double)freq;
            double gapSinceLastSec = (nowQpc - windowStamps[^1]) / (double)freq;

            // Continuous rendering (games / videos): precise interval-based FPS avoids +/-1 frame jitter
            // Intermittent UI bursts (idle desktop): raw frames-in-last-1s avoids artificial 160->0 spikes
            double fps = (elapsedSec >= 0.75 && gapSinceLastSec < 0.20)
                ? (windowStamps.Count - 1) / elapsedSec
                : windowStamps.Count;

            snap.Fps = (float)Math.Clamp(fps, 0, 9999);
            if (fps > 0.1)
                snap.FrameTimeMs = (float)(1000.0 / fps);
        }
        else if (windowStamps.Count == 1)
        {
            snap.Fps = 1f;
            snap.FrameTimeMs = 1000f;
        }
        else
        {
            snap.Fps = 0f;
        }

        // Compute 1% Low FPS from frame intervals over 2.5s window
        if (lowStamps.Count >= 12)
        {
            var deltasMs = new List<double>(lowStamps.Count - 1);
            for (int i = 1; i < lowStamps.Count; i++)
            {
                double ms = (lowStamps[i] - lowStamps[i - 1]) * 1000.0 / freq;
                if (ms > 0.05 && ms < 2000.0)
                    deltasMs.Add(ms);
            }

            if (deltasMs.Count >= 10)
            {
                deltasMs.Sort(); // ascending
                int p99Index = Math.Clamp((int)Math.Floor(deltasMs.Count * 0.99), 0, deltasMs.Count - 1);
                double p99Ms = deltasMs[p99Index];
                if (p99Ms > 0.05)
                {
                    double lowFps = 1000.0 / p99Ms;
                    if (snap.Fps.HasValue)
                        lowFps = Math.Min(lowFps, snap.Fps.Value);
                    snap.OnePercentLowFps = (float)Math.Clamp(lowFps, 0, 9999);
                }
            }
        }

        return snap;
    }

    private string ResolveProcessName(int pid)
    {
        if (_processNames.TryGetValue(pid, out var cached))
            return cached;

        string name;
        try
        {
            using var p = Process.GetProcessById(pid);
            name = p.ProcessName;
        }
        catch
        {
            name = $"PID {pid}";
        }

        _processNames[pid] = name;
        return name;
    }

    public static int? GetCurrentDisplayRefreshHz()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency > 0)
                return (int)dm.dmDisplayFrequency;
        }
        catch { }
        return null;
    }

    private static int GetForegroundPid()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            return (int)pid;
        }
        catch { return 0; }
    }

    private static Guid ReadGuid(IntPtr ptr, int offset)
    {
        byte[] bytes = new byte[16];
        Marshal.Copy(IntPtr.Add(ptr, offset), bytes, 0, 16);
        return new Guid(bytes);
    }

    private static void ZeroMemory(IntPtr ptr, int size)
    {
        byte[] zeros = new byte[size];
        Marshal.Copy(zeros, 0, ptr, size);
    }

    private static void StopExistingSession()
    {
        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int totalSize = propsSize + (SessionName.Length + 1) * 2 + 256;
        IntPtr propsPtr = Marshal.AllocHGlobal(totalSize);
        try
        {
            ZeroMemory(propsPtr, totalSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)totalSize },
                LoggerNameOffset = (uint)propsSize
            };
            Marshal.StructureToPtr(props, propsPtr, false);
            _ = ControlTraceW(0, SessionName, propsPtr, EVENT_TRACE_CONTROL_STOP);
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }
    }

    public void Stop()
    {
        _running = false;
        _etwActive = false;

        if (_sessionHandle != 0)
        {
            StopExistingSession();
            _sessionHandle = 0;
        }

        if (_traceHandle != InvalidTraceHandle)
        {
            try { _ = CloseTrace(_traceHandle); } catch { }
            _traceHandle = InvalidTraceHandle;
        }

        try { _traceThread?.Join(500); } catch { }
        _traceThread = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    // ---- Native Win32 ETW & Display Interop (matching Microsoft PerfView evntrace.h x64 layout) ----

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public ulong TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public byte Type;
        public byte Level;
        public ushort Version;
        public int ThreadId;
        public int ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public int MofLength;
        public ETW_BUFFER_CONTEXT BufferContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear;
        public ushort wMonth;
        public ushort wDayOfWeek;
        public ushort wDay;
        public ushort wHour;
        public ushort wMinute;
        public ushort wSecond;
        public ushort wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, Size = 0xAC, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION
    {
        public uint Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? StandardName;
        public SYSTEMTIME StandardDate;
        public uint StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? DaylightName;
        public SYSTEMTIME DaylightDate;
        public uint DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public uint StartBuffers;
        public uint PointerSize;
        public uint EventsLost;
        public uint CpuSpeedInMHz;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint LogFileMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public int BufferSize;
        public int Filled;
        public int EventsLost;
        public EventRecordCallbackDelegate EventCallback;
        public int IsKernelTrace;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong traceHandle, string instanceName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong traceHandle, string instanceName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ref ulong handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
