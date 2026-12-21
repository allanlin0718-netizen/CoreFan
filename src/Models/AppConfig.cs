namespace CoreFan.Models;

public enum FanProfileMode
{
    BiosAuto,
    Silent,
    Balanced,
    Turbo,
    FullSpeed,
    Custom
}

public enum TempSourceKind
{
    Cpu,
    Gpu,
    MaxCpuGpu
}

public enum CustomFanControlMode
{
    Curve,
    ManualFixed,
    Auto
}

public enum RecordingResolutionPreset
{
    Fhd1080p,
    Qhd2K,
    Native4K
}

public sealed class CurvePoint
{
    public double Temperature { get; set; }
    public double FanPercent { get; set; }

    public CurvePoint() { }

    public CurvePoint(double temperature, double fanPercent)
    {
        Temperature = temperature;
        FanPercent = fanPercent;
    }

    public CurvePoint Clone() => new(Temperature, FanPercent);
}

public sealed class FanChannelConfig
{
    public string ControlId { get; set; } = string.Empty;
    public string CustomName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public CustomFanControlMode CustomMode { get; set; } = CustomFanControlMode.Curve;
    public TempSourceKind TempSource { get; set; } = TempSourceKind.MaxCpuGpu;
    public double ManualPercent { get; set; } = 50;
    public double HysteresisC { get; set; } = 2.0;
    public double RampStepPerSec { get; set; } = 10.0;
    public List<CurvePoint> CurvePoints { get; set; } = DefaultBalancedCurve();

    public static List<CurvePoint> DefaultSilentCurve() =>
    [
        new(30, 25),
        new(50, 35),
        new(65, 50),
        new(78, 75),
        new(86, 100)
    ];

    public static List<CurvePoint> DefaultBalancedCurve() =>
    [
        new(30, 30),
        new(50, 45),
        new(65, 65),
        new(75, 85),
        new(83, 100)
    ];

    public static List<CurvePoint> DefaultTurboCurve() =>
    [
        new(30, 45),
        new(45, 60),
        new(60, 80),
        new(72, 100)
    ];
}

public sealed class AppConfig
{
    public FanProfileMode ActiveMode { get; set; } = FanProfileMode.BiosAuto;
    public bool IsLightTheme { get; set; } = false;
    public bool AutoStartInitialized { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool FanSectionExpanded { get; set; } = false;
    public double CompactWindowHeight { get; set; } = 539;
    public double ExpandedWindowHeight { get; set; } = 800;
    public bool ShowOverlay { get; set; } = true;
    public double OverlayLeft { get; set; } = 24;
    public double OverlayTop { get; set; } = 20;
    public double OverlayOpacity { get; set; } = 0.42;
    public bool OverlayShowFps { get; set; } = true;
    public bool OverlayShowCpu { get; set; } = true;
    public bool OverlayShowGpu { get; set; } = true;
    public bool OverlayShowRam { get; set; } = true;

    // Screen Recording (NVENC Hardware Encoding)
    public string RecordingDirectory { get; set; } = string.Empty;
    public RecordingResolutionPreset RecordingResolution { get; set; } = RecordingResolutionPreset.Qhd2K;
    public int RecordingFps { get; set; } = 60;
    public bool RecordSystemAudio { get; set; } = true;
    public bool RecordMicrophone { get; set; } = true;

    public int PollIntervalMs { get; set; } = 1000;
    public Dictionary<string, FanChannelConfig> Fans { get; set; } = new();
    public List<string> HiddenMotherboardTemps { get; set; } = [];
}
