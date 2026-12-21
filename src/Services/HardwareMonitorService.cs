using System.Runtime.InteropServices;
using System.Security.Principal;
using CoreFan.Models;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace CoreFan.Services;

public sealed class HardwareMonitorService : IDisposable
{
    private readonly object _sync = new();
    private readonly Computer _computer;
    private readonly FpsMonitorService _fpsService = new();
    private readonly Dictionary<string, FanRuntimeState> _fanStates = new();
    private readonly Dictionary<string, ISensor> _controlSensors = new();
    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasPrevCpuTimes;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private DateTime _lastStorageUpdateUtc = DateTime.MinValue;
    private List<ExtraTempReading> _cachedStorageTemps = [];
    private bool _isOpen;
    private bool _disposed;

    private sealed class FanRuntimeState
    {
        public double? EffectiveTemp;
        public double? LastAppliedPwm;
        public bool IsOverridden;
    }

    public HardwareMonitorService()
    {
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = true,
            IsNetworkEnabled = false,
            IsBatteryEnabled = false,
            IsPsuEnabled = false
        };

        // Seed baseline CPU times for fallback usage calculation
        TryReadSystemCpuLoad(out _);
    }

    public void Open()
    {
        lock (_sync)
        {
            if (_isOpen) return;
            try
            {
                _computer.Open();
                _isOpen = true;
            }
            catch
            {
                _isOpen = false;
            }
            _fpsService.Start();
        }
    }

    public void Reopen()
    {
        lock (_sync)
        {
            _fpsService.Dispose();
            RestoreAllFansToDefaultLocked();
            if (_isOpen)
            {
                try { _computer.Close(); } catch { }
                _isOpen = false;
            }
            _controlSensors.Clear();
            _fanStates.Clear();
            _cachedStorageTemps = [];
            _lastStorageUpdateUtc = DateTime.MinValue;
            Open();
        }
    }

    public HardwareSnapshot PollAndApply(AppConfig config)
    {
        lock (_sync)
        {
            var nowUtc = DateTime.UtcNow;
            double dtSec = Math.Clamp((nowUtc - _lastTickUtc).TotalSeconds, 0.2, 5.0);
            _lastTickUtc = nowUtc;

            var snapshot = new HardwareSnapshot
            {
                Timestamp = DateTime.Now,
                IsAdministrator = CheckIsAdministrator(),
                IsPawnIoInstalled = CheckPawnIoInstalled(),
                IsAsusFanServiceRunning = CheckAsusServiceRunning()
            };

            if (!_isOpen)
                Open();

            if (_isOpen)
            {
                bool pollStorageNow = _cachedStorageTemps.Count == 0 ||
                                      (nowUtc - _lastStorageUpdateUtc).TotalSeconds >= 5.0;

                foreach (var hw in _computer.Hardware)
                {
                    if (hw.HardwareType == HardwareType.Storage && !pollStorageNow)
                        continue;
                    SafeUpdateHardware(hw);
                }

                if (pollStorageNow)
                {
                    _lastStorageUpdateUtc = nowUtc;
                    RefreshCachedStorageTemps();
                }

                ExtractCpu(snapshot);
                ExtractGpu(snapshot);
                ExtractMemory(snapshot);
                ExtractStorage(snapshot);
                ExtractMotherboardAndFans(snapshot, config);
                ApplyFanControl(snapshot, config, dtSec);
            }

            // OS-level fallbacks so CPU load & Memory always display even without PawnIO/admin
            ApplyFallbacks(snapshot);
            snapshot.Fps = _fpsService.Sample();

            if (!snapshot.IsAdministrator)
            {
                snapshot.WarningMessage = "当前未以管理员身份运行：无法读取底层温度或控制主板风扇，请右键以管理员身份运行。";
            }
            else if (!snapshot.IsPawnIoInstalled)
            {
                snapshot.WarningMessage = "未检测到 PawnIO 硬件驱动：CPU 温度与主板风扇调速需要安装 PawnIO 签名驱动（无 Defender 报毒）。";
            }
            else if (snapshot.IsAsusFanServiceRunning && config.ActiveMode != FanProfileMode.BiosAuto)
            {
                snapshot.WarningMessage = "检测到华硕奥创风扇服务仍在运行，可能会与本软件争抢风扇控制权，建议卸载奥创后再调速。";
            }

            return snapshot;
        }
    }

    public void RestoreAllFansToDefault()
    {
        lock (_sync)
        {
            _fpsService.Dispose();
            RestoreAllFansToDefaultLocked();
        }
    }

    private void RestoreAllFansToDefaultLocked()
    {
        foreach (var (id, sensor) in _controlSensors)
        {
            try
            {
                if (_fanStates.TryGetValue(id, out var st) && st.IsOverridden)
                {
                    sensor.Control?.SetDefault();
                    st.IsOverridden = false;
                    st.LastAppliedPwm = null;
                }
            }
            catch
            {
                // Best-effort restore
            }
        }
    }

    private static void SafeUpdateHardware(IHardware hardware)
    {
        try
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
                SafeUpdateHardware(sub);
        }
        catch
        {
            // Ignore transient sensor read errors
        }
    }

    private void ExtractCpu(HardwareSnapshot snap)
    {
        var cpu = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        if (cpu is null) return;

        snap.CpuName = CleanHardwareName(cpu.Name);

        var tempSensors = cpu.Sensors
            .Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 130)
            .ToList();

        var preferredTemp =
            tempSensors.FirstOrDefault(s => s.Name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase)) ??
            tempSensors.FirstOrDefault(s => s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)) ??
            tempSensors.FirstOrDefault(s => s.Name.Contains("Core Average", StringComparison.OrdinalIgnoreCase)) ??
            tempSensors.FirstOrDefault(s => s.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase)) ??
            tempSensors.FirstOrDefault();

        snap.CpuTempC = preferredTemp?.Value;

        var totalLoad = cpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Load &&
            s.Name.Contains("Total", StringComparison.OrdinalIgnoreCase));
        snap.CpuLoadPercent = totalLoad?.Value;

        var power = cpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Power &&
            (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase)));
        snap.CpuPowerW = power?.Value;

        var coreClocks = cpu.Sensors
            .Where(s => s.SensorType == SensorType.Clock &&
                        s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
                        s.Value is > 100)
            .Select(s => s.Value!.Value)
            .ToList();

        if (coreClocks.Count > 0)
            snap.CpuClockMHz = coreClocks.Max();
    }

    private void ExtractGpu(HardwareSnapshot snap)
    {
        var gpu =
            _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuNvidia) ??
            _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuAmd) ??
            _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuIntel);

        if (gpu is null) return;

        snap.GpuName = CleanHardwareName(gpu.Name);

        var coreTemp = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Temperature &&
            s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
            ?? gpu.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Value is > 0);
        snap.GpuTempC = coreTemp?.Value;

        var hotSpot = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Temperature &&
            s.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase));
        snap.GpuHotSpotTempC = hotSpot?.Value;

        var memJunction = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Temperature &&
            s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase));
        snap.GpuMemTempC = memJunction?.Value;

        var load = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Load &&
            s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase));
        snap.GpuLoadPercent = load?.Value;

        var coreClock = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Clock &&
            s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) &&
            s.Value is > 0);
        snap.GpuCoreClockMHz = coreClock?.Value;

        var memClock = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.Clock &&
            s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) &&
            s.Value is > 0);
        snap.GpuMemClockMHz = memClock?.Value;

        var power = gpu.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Power && s.Value is >= 0);
        snap.GpuPowerW = power?.Value;

        var memUsed = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.SmallData &&
            s.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase));
        var memTotal = gpu.Sensors.FirstOrDefault(s =>
            s.SensorType == SensorType.SmallData &&
            s.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase));
        snap.GpuMemUsedMB = memUsed?.Value;
        snap.GpuMemTotalMB = memTotal?.Value;
    }

    private void ExtractMemory(HardwareSnapshot snap)
    {
        var memHardware = _computer.Hardware.Where(h => h.HardwareType == HardwareType.Memory).ToList();
        var totalMem =
            memHardware.FirstOrDefault(h => h.Name.Equals("Total Memory", StringComparison.OrdinalIgnoreCase)) ??
            memHardware.FirstOrDefault(h => !h.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                            h.Sensors.Any(s => s.Name.Equals("Memory Used", StringComparison.OrdinalIgnoreCase))) ??
            memHardware.FirstOrDefault();

        if (totalMem is not null)
        {
            var used = totalMem.Sensors.FirstOrDefault(s =>
                s.SensorType == SensorType.Data &&
                s.Name.Equals("Memory Used", StringComparison.OrdinalIgnoreCase));
            var avail = totalMem.Sensors.FirstOrDefault(s =>
                s.SensorType == SensorType.Data &&
                s.Name.Equals("Memory Available", StringComparison.OrdinalIgnoreCase));
            var load = totalMem.Sensors.FirstOrDefault(s =>
                s.SensorType == SensorType.Load &&
                s.Name.Equals("Memory", StringComparison.OrdinalIgnoreCase));

            if (used?.Value is float u && avail?.Value is float a && (u + a) > 0.1f)
            {
                snap.MemUsedGB = u;
                snap.MemTotalGB = u + a;
                snap.MemLoadPercent = load?.Value ?? (u / (u + a) * 100f);
            }
        }

        // 1. Read RAM frequency & type from SMBIOS (reliable effective MT/s e.g. 3600 MHz DDR4)
        try
        {
            var memDevices = _computer.SMBios?.MemoryDevices;
            if (memDevices is not null && memDevices.Length > 0)
            {
                var activeDevices = memDevices.Where(d => d.Size > 0).ToList();
                if (activeDevices.Count == 0) activeDevices = memDevices.ToList();

                int bestSpeed = activeDevices
                    .Select(d => d.ConfiguredSpeed > 0 ? (int)d.ConfiguredSpeed : (int)d.Speed)
                    .Where(s => s > 0)
                    .DefaultIfEmpty(0)
                    .Max();
                if (bestSpeed > 0)
                    snap.MemClockMHz = bestSpeed;

                var firstType = activeDevices.FirstOrDefault(d => d.Type != MemoryType.Unknown)?.Type;
                if (firstType.HasValue && firstType.Value != MemoryType.Unknown)
                    snap.MemTypeName = firstType.Value.ToString();
            }
        }
        catch { }

        // 2. Scan all Memory hardware nodes & sub-hardware for DIMM SPD temperatures (and optional clock sensors)
        var allMemNodes = new List<(IHardware Hw, bool IsGpu)>();
        foreach (var mh in memHardware)
            CollectHardwareRecursive(mh, false, allMemNodes);

        foreach (var (node, _) in allMemNodes)
        {
            foreach (var ts in node.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 5 and < 115))
            {
                string label = string.IsNullOrWhiteSpace(node.Name) || node.Name.Contains("Total", StringComparison.OrdinalIgnoreCase)
                    ? ts.Name
                    : $"{node.Name} {ts.Name}".Trim();
                snap.MemDimmTemps.Add(new ExtraTempReading { Name = label, TempC = ts.Value!.Value });
            }

            if (!snap.MemClockMHz.HasValue)
            {
                var clk = node.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Clock && s.Value is > 200);
                if (clk?.Value is float c)
                    snap.MemClockMHz = c < 2500 ? c * 2f : c;
            }
        }

        // Also check motherboard / controller sensors explicitly labeled DIMM/DRAM/Memory
        if (snap.MemDimmTemps.Count == 0)
        {
            var mbNodes = new List<(IHardware Hw, bool IsGpu)>();
            foreach (var hw in _computer.Hardware.Where(h => h.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO or HardwareType.EmbeddedController))
                CollectHardwareRecursive(hw, false, mbNodes);

            foreach (var (node, _) in mbNodes)
            {
                foreach (var ts in node.Sensors.Where(s =>
                             s.SensorType == SensorType.Temperature &&
                             s.Value is > 5 and < 115 &&
                             (s.Name.Contains("DIMM", StringComparison.OrdinalIgnoreCase) ||
                              s.Name.Contains("DRAM", StringComparison.OrdinalIgnoreCase) ||
                              s.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                              s.Name.Contains("RAM", StringComparison.OrdinalIgnoreCase))))
                {
                    snap.MemDimmTemps.Add(new ExtraTempReading { Name = ts.Name, TempC = ts.Value!.Value });
                }
            }
        }

        if (snap.MemDimmTemps.Count > 0)
            snap.MemTempC = snap.MemDimmTemps.Max(t => t.TempC);
    }

    private void RefreshCachedStorageTemps()
    {
        var list = new List<ExtraTempReading>();
        var storageNodes = new List<(IHardware Hw, bool IsGpu)>();
        foreach (var root in _computer.Hardware.Where(h => h.HardwareType == HardwareType.Storage))
            CollectHardwareRecursive(root, false, storageNodes);

        foreach (var (hw, _) in storageNodes)
        {
            var validTemps = hw.Sensors
                .Where(s => s.SensorType == SensorType.Temperature &&
                            s.Value is > 0 and < 115 &&
                            !s.Name.Contains("Warning", StringComparison.OrdinalIgnoreCase) &&
                            !s.Name.Contains("Critical", StringComparison.OrdinalIgnoreCase) &&
                            !s.Name.Contains("Limit", StringComparison.OrdinalIgnoreCase) &&
                            !s.Name.Contains("Resolution", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (validTemps.Count == 0)
                continue;

            var preferred =
                validTemps.FirstOrDefault(s => s.Name.Equals("Temperature", StringComparison.OrdinalIgnoreCase)) ??
                validTemps.FirstOrDefault(s => s.Name.Contains("Composite", StringComparison.OrdinalIgnoreCase)) ??
                validTemps.FirstOrDefault(s => s.Name.Equals("Temperature 1", StringComparison.OrdinalIgnoreCase)) ??
                validTemps[0];

            string driveName = string.IsNullOrWhiteSpace(hw.Name) ? "硬盘" : hw.Name.Trim();
            list.Add(new ExtraTempReading
            {
                Name = driveName,
                TempC = preferred.Value!.Value
            });
        }
        _cachedStorageTemps = list;
    }

    private void ExtractStorage(HardwareSnapshot snap)
    {
        snap.StorageTemps = _cachedStorageTemps.ToList();
        if (snap.StorageTemps.Count > 0)
            snap.StorageTempC = snap.StorageTemps.Max(d => d.TempC);
    }

    private void ExtractMotherboardAndFans(HardwareSnapshot snap, AppConfig config)
    {
        var mb = _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard);
        if (mb is not null)
            snap.MotherboardName = mb.Name;

        var allNodes = new List<(IHardware Hw, bool IsGpu)>();
        foreach (var hw in _computer.Hardware)
        {
            bool isGpu = hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
            if (isGpu || hw.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO or HardwareType.EmbeddedController)
            {
                CollectHardwareRecursive(hw, isGpu, allNodes);
            }
        }

        _controlSensors.Clear();
        var fans = new List<FanChannelStatus>();
        var seenControlIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hw, isGpu) in allNodes)
        {
            // Motherboard temps (skip obvious bogus readings <= 0 or >= 115)
            if (!isGpu)
            {
                bool isTufB550M = snap.MotherboardName.Contains("TUF GAMING B550M-PLUS", StringComparison.OrdinalIgnoreCase);
                foreach (var ts in hw.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Value is > 5 and < 105))
                {
                    // On ASUS TUF GAMING B550M-PLUS (Nuvoton NCT6798D), Temperature #3 is an unconnected floating pin (~95°C)
                    if (isTufB550M && ts.Name.Equals("Temperature #3", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (snap.MotherboardTemps.Count < 12 &&
                        !snap.MotherboardTemps.Any(x => x.Name.Equals(ts.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        snap.MotherboardTemps.Add(new ExtraTempReading
                        {
                            Name = ts.Name,
                            TempC = ts.Value!.Value
                        });
                    }
                }
            }

            var rpmSensors = hw.Sensors.Where(s => s.SensorType == SensorType.Fan).ToList();
            var ctrlSensors = hw.Sensors.Where(s => s.SensorType == SensorType.Control && s.Control is not null).ToList();
            var matchedRpmIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ctrl in ctrlSensors)
            {
                var id = ctrl.Identifier.ToString();
                if (!seenControlIds.Add(id)) continue;

                _controlSensors[id] = ctrl;

                // Match RPM sensor by same index first, or same trailing number / name
                var matchedRpm =
                    rpmSensors.FirstOrDefault(r => r.Index == ctrl.Index) ??
                    rpmSensors.FirstOrDefault(r => r.Name.Equals(ctrl.Name, StringComparison.OrdinalIgnoreCase)) ??
                    (isGpu && rpmSensors.Count == 1 ? rpmSensors[0] : null);

                if (matchedRpm is not null)
                    matchedRpmIds.Add(matchedRpm.Identifier.ToString());

                string defaultName = isGpu
                    ? $"显卡风扇 ({ctrl.Name})"
                    : $"主板 {ctrl.Name}";

                var fanCfg = ConfigService.GetOrCreateFanConfig(config, id, defaultName, isGpu);
                string displayName = string.IsNullOrWhiteSpace(fanCfg.CustomName) ? defaultName : fanCfg.CustomName;

                fans.Add(new FanChannelStatus
                {
                    ControlId = id,
                    HardwareName = hw.Name,
                    DefaultName = defaultName,
                    DisplayName = displayName,
                    IsGpuFan = isGpu,
                    Rpm = matchedRpm?.Value,
                    CurrentPwmPercent = ctrl.Value,
                    HasControl = true,
                    IsSoftwareControlled = _fanStates.TryGetValue(id, out var st) && st.IsOverridden
                });
            }

            // Include monitor-only active fans that had no matching Control sensor
            foreach (var rpm in rpmSensors)
            {
                var rid = rpm.Identifier.ToString();
                if (matchedRpmIds.Contains(rid)) continue;
                if (rpm.Value is not > 0) continue;

                fans.Add(new FanChannelStatus
                {
                    ControlId = rid,
                    HardwareName = hw.Name,
                    DefaultName = isGpu ? $"显卡 {rpm.Name}" : $"主板 {rpm.Name} (仅监控)",
                    DisplayName = isGpu ? $"显卡 {rpm.Name}" : $"主板 {rpm.Name} (仅监控)",
                    IsGpuFan = isGpu,
                    Rpm = rpm.Value,
                    HasControl = false
                });
            }
        }

        // Order: Controllable + spinning first, then GPU fans, then remaining controllable headers, then monitor-only
        snap.Fans = fans
            .OrderByDescending(f => f.HasControl)
            .ThenByDescending(f => (f.Rpm ?? 0) > 0)
            .ThenBy(f => f.IsGpuFan)
            .ThenBy(f => f.DefaultName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void ApplyFanControl(HardwareSnapshot snap, AppConfig config, double dtSec)
    {
        foreach (var fan in snap.Fans)
        {
            if (!fan.HasControl || !_controlSensors.TryGetValue(fan.ControlId, out var ctrlSensor) || ctrlSensor.Control is null)
                continue;

            if (!_fanStates.TryGetValue(fan.ControlId, out var state))
            {
                state = new FanRuntimeState();
                _fanStates[fan.ControlId] = state;
            }

            var fanCfg = ConfigService.GetOrCreateFanConfig(config, fan.ControlId, fan.DefaultName, fan.IsGpuFan);
            double? rawTemp = ResolveSourceTemp(snap, fanCfg.TempSource);
            fan.SourceTempC = rawTemp.HasValue ? (float)rawTemp.Value : null;

            bool shouldReleaseToAuto =
                config.ActiveMode == FanProfileMode.BiosAuto ||
                !fanCfg.Enabled ||
                (config.ActiveMode == FanProfileMode.Custom && fanCfg.CustomMode == CustomFanControlMode.Auto);

            if (shouldReleaseToAuto)
            {
                if (state.IsOverridden)
                {
                    try { ctrlSensor.Control.SetDefault(); } catch { }
                    state.IsOverridden = false;
                    state.LastAppliedPwm = null;
                }
                fan.IsSoftwareControlled = false;
                fan.TargetPwmPercent = fan.CurrentPwmPercent;
                continue;
            }

            // Compute desired target PWM
            double targetPwm;
            if (config.ActiveMode == FanProfileMode.FullSpeed)
            {
                targetPwm = 100.0;
            }
            else if (config.ActiveMode == FanProfileMode.Custom && fanCfg.CustomMode == CustomFanControlMode.ManualFixed)
            {
                targetPwm = Math.Clamp(fanCfg.ManualPercent, 0, 100);
            }
            else
            {
                if (!rawTemp.HasValue)
                {
                    // Safety: if sensor temperature is unavailable (e.g. PawnIO missing), never force a low speed
                    if (state.IsOverridden)
                    {
                        try { ctrlSensor.Control.SetDefault(); } catch { }
                        state.IsOverridden = false;
                        state.LastAppliedPwm = null;
                    }
                    fan.IsSoftwareControlled = false;
                    continue;
                }

                // Apply hysteresis to avoid oscillating around curve boundaries
                double effTemp = UpdateEffectiveTemp(state, rawTemp.Value, fanCfg.HysteresisC);
                var curve = config.ActiveMode == FanProfileMode.Custom
                    ? fanCfg.CurvePoints
                    : ConfigService.GetPresetCurve(config.ActiveMode);
                targetPwm = ConfigService.EvaluateCurve(curve, effTemp);
            }

            // Smooth ramp (instant ramp-up if critically hot >= 82°C)
            double minAllowed = ctrlSensor.Control.MinSoftwareValue;
            double maxAllowed = ctrlSensor.Control.MaxSoftwareValue > minAllowed
                ? ctrlSensor.Control.MaxSoftwareValue
                : 100.0;

            targetPwm = Math.Clamp(targetPwm, minAllowed, maxAllowed);

            double appliedPwm = targetPwm;
            bool isCriticalHot = rawTemp is >= 82.0;
            if (!isCriticalHot && state.LastAppliedPwm.HasValue && fanCfg.RampStepPerSec > 0)
            {
                double maxDelta = fanCfg.RampStepPerSec * dtSec;
                double diff = targetPwm - state.LastAppliedPwm.Value;
                if (Math.Abs(diff) > maxDelta)
                    appliedPwm = state.LastAppliedPwm.Value + Math.Sign(diff) * maxDelta;
            }

            appliedPwm = Math.Clamp(appliedPwm, minAllowed, maxAllowed);

            try
            {
                ctrlSensor.Control.SetSoftware((float)appliedPwm);
                state.LastAppliedPwm = appliedPwm;
                state.IsOverridden = true;
                fan.IsSoftwareControlled = true;
                fan.TargetPwmPercent = (float)appliedPwm;
                fan.CurrentPwmPercent ??= (float)appliedPwm;
            }
            catch
            {
                // Ignore if hardware rejects software control on this header
            }
        }
    }

    private static double UpdateEffectiveTemp(FanRuntimeState state, double rawTemp, double hysteresisC)
    {
        if (!state.EffectiveTemp.HasValue)
        {
            state.EffectiveTemp = rawTemp;
            return rawTemp;
        }

        double prev = state.EffectiveTemp.Value;
        if (rawTemp >= prev)
        {
            state.EffectiveTemp = rawTemp;
        }
        else if (rawTemp <= prev - Math.Max(0, hysteresisC))
        {
            state.EffectiveTemp = rawTemp + Math.Max(0, hysteresisC) * 0.5;
        }

        return state.EffectiveTemp.Value;
    }

    private static double? ResolveSourceTemp(HardwareSnapshot snap, TempSourceKind source) => source switch
    {
        TempSourceKind.Cpu => snap.CpuTempC,
        TempSourceKind.Gpu => snap.GpuTempC,
        TempSourceKind.MaxCpuGpu => (snap.CpuTempC, snap.GpuTempC) switch
        {
            (float c, float g) => Math.Max(c, g),
            (float c, null) => c,
            (null, float g) => g,
            _ => null
        },
        _ => snap.CpuTempC ?? snap.GpuTempC
    };

    private static void CollectHardwareRecursive(IHardware hw, bool isGpu, List<(IHardware, bool)> target)
    {
        target.Add((hw, isGpu));
        foreach (var sub in hw.SubHardware)
            CollectHardwareRecursive(sub, isGpu, target);
    }

    private void ApplyFallbacks(HardwareSnapshot snap)
    {
        if (TryReadSystemCpuLoad(out float fallbackCpuLoad) && !snap.CpuLoadPercent.HasValue)
        {
            snap.CpuLoadPercent = fallbackCpuLoad;
        }

        if (!snap.MemTotalGB.HasValue)
        {
            var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref memStatus) && memStatus.ullTotalPhys > 0)
            {
                double totalGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                double availGb = memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                double usedGb = Math.Max(0, totalGb - availGb);
                snap.MemTotalGB = (float)totalGb;
                snap.MemUsedGB = (float)usedGb;
                snap.MemLoadPercent = (float)(usedGb / totalGb * 100.0);
            }
        }
    }

    private static string CleanHardwareName(string name) =>
        name.Replace("AMD ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("6-Core Processor", "", StringComparison.OrdinalIgnoreCase)
            .Replace("8-Core Processor", "", StringComparison.OrdinalIgnoreCase)
            .Trim();

    public static bool CheckIsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool CheckPawnIoInstalled()
    {
        try { return PawnIo.IsInstalled; }
        catch { return false; }
    }

    public static bool CheckAsusServiceRunning()
    {
        IntPtr scm = OpenSCManager(null, null, 0x0001); // SC_MANAGER_CONNECT
        if (scm == IntPtr.Zero) return false;
        try
        {
            foreach (var name in new[] { "AsusFanControlService", "ArmouryCrateService" })
            {
                IntPtr svc = OpenService(scm, name, 0x0004); // SERVICE_QUERY_STATUS
                if (svc == IntPtr.Zero) continue;
                try
                {
                    if (QueryServiceStatus(svc, out var status) && status.dwCurrentState == 4) // SERVICE_RUNNING
                        return true;
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
        return false;
    }

    private bool TryReadSystemCpuLoad(out float cpuPercent)
    {
        cpuPercent = 0;
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return false;

        ulong idleVal = ((ulong)idle.dwHighDateTime << 32) | (uint)idle.dwLowDateTime;
        ulong kernelVal = ((ulong)kernel.dwHighDateTime << 32) | (uint)kernel.dwLowDateTime;
        ulong userVal = ((ulong)user.dwHighDateTime << 32) | (uint)user.dwLowDateTime;

        if (!_hasPrevCpuTimes)
        {
            _prevIdleTime = idleVal;
            _prevKernelTime = kernelVal;
            _prevUserTime = userVal;
            _hasPrevCpuTimes = true;
            return false;
        }

        ulong idleDiff = idleVal - _prevIdleTime;
        ulong kernelDiff = kernelVal - _prevKernelTime;
        ulong userDiff = userVal - _prevUserTime;
        ulong total = kernelDiff + userDiff;

        _prevIdleTime = idleVal;
        _prevKernelTime = kernelVal;
        _prevUserTime = userVal;

        if (total == 0) return false;
        cpuPercent = (float)Math.Clamp((1.0 - (double)idleDiff / total) * 100.0, 0.0, 100.0);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public int dwLowDateTime;
        public int dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public int dwServiceType;
        public int dwCurrentState;
        public int dwControlsAccepted;
        public int dwWin32ExitCode;
        public int dwServiceSpecificExitCode;
        public int dwCheckPoint;
        public int dwWaitHint;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_sync)
        {
            _fpsService.Dispose();
            RestoreAllFansToDefaultLocked();
            if (_isOpen)
            {
                try { _computer.Close(); } catch { }
                _isOpen = false;
            }
        }
    }
}
