namespace CoreFan.Models;

public sealed class FanChannelStatus
{
    public string ControlId { get; set; } = string.Empty;
    public string HardwareName { get; set; } = string.Empty;
    public string DefaultName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsGpuFan { get; set; }
    public float? Rpm { get; set; }
    public float? CurrentPwmPercent { get; set; }
    public float? TargetPwmPercent { get; set; }
    public float? SourceTempC { get; set; }
    public bool IsSoftwareControlled { get; set; }
    public bool HasControl { get; set; }
}

public sealed class ExtraTempReading
{
    public string Name { get; set; } = string.Empty;
    public float TempC { get; set; }
}

public sealed class FpsSnapshot
{
    public bool IsEtwActive { get; set; }
    public float? Fps { get; set; }
    public float? OnePercentLowFps { get; set; }
    public float? FrameTimeMs { get; set; }
    public int? DisplayRefreshHz { get; set; }
    public string TargetProcessName { get; set; } = string.Empty;
}

public sealed class HardwareSnapshot
{
    public DateTime Timestamp { get; set; } = DateTime.Now;

    // CPU
    public string CpuName { get; set; } = "检测中...";
    public float? CpuTempC { get; set; }
    public float? CpuLoadPercent { get; set; }
    public float? CpuPowerW { get; set; }
    public float? CpuClockMHz { get; set; }

    // GPU
    public string GpuName { get; set; } = "检测中...";
    public float? GpuTempC { get; set; }
    public float? GpuHotSpotTempC { get; set; }
    public float? GpuMemTempC { get; set; }
    public float? GpuLoadPercent { get; set; }
    public float? GpuCoreClockMHz { get; set; }
    public float? GpuMemClockMHz { get; set; }
    public float? GpuPowerW { get; set; }
    public float? GpuMemUsedMB { get; set; }
    public float? GpuMemTotalMB { get; set; }

    // Memory
    public string MemTypeName { get; set; } = string.Empty;
    public float? MemUsedGB { get; set; }
    public float? MemTotalGB { get; set; }
    public float? MemLoadPercent { get; set; }
    public float? MemClockMHz { get; set; }
    public float? MemTempC { get; set; }
    public List<ExtraTempReading> MemDimmTemps { get; set; } = [];

    // Motherboard
    public string MotherboardName { get; set; } = string.Empty;
    public List<ExtraTempReading> MotherboardTemps { get; set; } = [];

    // Storage (NVMe / SSD / HDD)
    public float? StorageTempC { get; set; }
    public List<ExtraTempReading> StorageTemps { get; set; } = [];

    // Fans (controllable + monitor-only)
    public List<FanChannelStatus> Fans { get; set; } = [];

    // Screen FPS (ETW Present monitoring)
    public FpsSnapshot Fps { get; set; } = new();

    // Diagnostics
    public bool IsAdministrator { get; set; }
    public bool IsPawnIoInstalled { get; set; }
    public bool IsAsusFanServiceRunning { get; set; }
    public string? WarningMessage { get; set; }
}
