using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoreFan.Models;

namespace CoreFan.Services;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string ConfigDirectory { get; }
    public string ConfigPath { get; }

    public ConfigService()
    {
        ConfigDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CoreFan");
        ConfigPath = Path.Combine(ConfigDirectory, "config.json");
    }

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.Fans ??= new Dictionary<string, FanChannelConfig>();
                    loaded.HiddenMotherboardTemps ??= [];
                    loaded.PollIntervalMs = Math.Clamp(loaded.PollIntervalMs, 500, 5000);
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to default configuration on read/parse error
        }

        return new AppConfig();
    }

    public void Save(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(config, JsonOptions);
            var tmpPath = ConfigPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, ConfigPath, overwrite: true);
        }
        catch
        {
            // Avoid crashing UI on transient file lock
        }
    }

    public static FanChannelConfig GetOrCreateFanConfig(
        AppConfig config,
        string controlId,
        string defaultName,
        bool isGpuFan)
    {
        if (config.Fans.TryGetValue(controlId, out var existing))
        {
            if (existing.CurvePoints is null || existing.CurvePoints.Count < 2)
                existing.CurvePoints = FanChannelConfig.DefaultBalancedCurve();
            return existing;
        }

        var source = isGpuFan
            ? TempSourceKind.Gpu
            : (defaultName.Contains("CPU", StringComparison.OrdinalIgnoreCase)
                ? TempSourceKind.Cpu
                : TempSourceKind.MaxCpuGpu);

        var created = new FanChannelConfig
        {
            ControlId = controlId,
            CustomName = string.Empty,
            Enabled = true,
            CustomMode = CustomFanControlMode.Curve,
            TempSource = source,
            ManualPercent = 50,
            HysteresisC = 2.0,
            RampStepPerSec = 10.0,
            CurvePoints = FanChannelConfig.DefaultBalancedCurve()
        };

        config.Fans[controlId] = created;
        return created;
    }

    public static List<CurvePoint> GetPresetCurve(FanProfileMode mode) => mode switch
    {
        FanProfileMode.Silent => FanChannelConfig.DefaultSilentCurve(),
        FanProfileMode.Balanced => FanChannelConfig.DefaultBalancedCurve(),
        FanProfileMode.Turbo => FanChannelConfig.DefaultTurboCurve(),
        FanProfileMode.FullSpeed => [new(20, 100), new(100, 100)],
        _ => FanChannelConfig.DefaultBalancedCurve()
    };

    public static double EvaluateCurve(IReadOnlyList<CurvePoint> points, double tempC)
    {
        if (points.Count == 0) return 50;
        var sorted = points.OrderBy(p => p.Temperature).ToList();
        if (tempC <= sorted[0].Temperature)
            return Math.Clamp(sorted[0].FanPercent, 0, 100);
        if (tempC >= sorted[^1].Temperature)
            return Math.Clamp(sorted[^1].FanPercent, 0, 100);

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            var p1 = sorted[i];
            var p2 = sorted[i + 1];
            if (tempC >= p1.Temperature && tempC <= p2.Temperature)
            {
                double span = p2.Temperature - p1.Temperature;
                if (span <= 0.001) return Math.Clamp(p2.FanPercent, 0, 100);
                double t = (tempC - p1.Temperature) / span;
                return Math.Clamp(p1.FanPercent + t * (p2.FanPercent - p1.FanPercent), 0, 100);
            }
        }

        return Math.Clamp(sorted[^1].FanPercent, 0, 100);
    }
}
