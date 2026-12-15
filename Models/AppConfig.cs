using System.IO;
using System.Text.Json;

namespace LegionCtl.Models;

public enum PowerMode
{
    Quiet = 1,
    Balance = 2,
    Performance = 3,
    Custom = 255
}

public enum BatteryChargeMode
{
    Conservation,
    Normal,
    Rapid
}

public enum FanOperatingMode
{
    BiosAuto,
    CustomCurve,
    MaxSpeed,
    FanLock
}

public sealed class FanCurvePoint
{
    public int TempC { get; set; }
    public int Rpm { get; set; }
}

public sealed class FanProfileConfig
{
    public bool ZeroRpmIdle { get; set; } = true;
    public int Hysteresis { get; set; } = 5;
    public int Acceleration { get; set; } = 2;
    public List<FanCurvePoint> Points { get; set; } = [];
}

public sealed class AppConfig
{
    public string Language { get; set; } = Loc.CurrentCode;
    public bool AutoApplyFanCurveOnModeChange { get; set; } = false;
    public bool SavedCustomFanEnabled { get; set; } = false;
    public int SavedCoreOffsetMhz { get; set; } = 0;
    public int SavedMemoryOffsetMhz { get; set; } = 0;

    // Startup settings
    public bool StartMinimizedOnBoot { get; set; } = true;
    public bool RestoreHardwareOnStartup { get; set; } = false;

    // Screen Capture settings (GUI edition only)
    public bool EnableScreenshotTool { get; set; } = true;
    public bool EnableScreenshotHotkey { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool HideWindowBeforeCapture { get; set; } = false;

    public FanProfileConfig QuietFan { get; set; } = CreateDefaultQuiet();
    public FanProfileConfig BalanceFan { get; set; } = CreateDefaultBalance();
    public FanProfileConfig PerformanceFan { get; set; } = CreateDefaultPerformance();

    private static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "legionctl");

    private static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg is not null)
                {
                    Loc.SetLanguage(cfg.Language);
                    return cfg;
                }
            }
        }
        catch
        {
        }

        var fresh = new AppConfig();
        Loc.SetLanguage(fresh.Language);
        fresh.TryImportFromLegionFanControlIni();
        return fresh;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
        }
    }

    private void TryImportFromLegionFanControlIni()
    {
        const string lfcIni = @"C:\Program Files (x86)\LegionFanControl\config.ini";
        if (!File.Exists(lfcIni))
            return;

        try
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(lfcIni))
            {
                var idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                var k = raw[..idx].Trim();
                if (int.TryParse(raw[(idx + 1)..].Trim(), out var v))
                    map[k] = v;
            }

            var hyst = map.GetValueOrDefault("Hysteresis", 5);
            var accel = Math.Clamp(map.GetValueOrDefault("Acceleration", 2), 1, 5);

            ImportMode(QuietFan, "Quiet", map, hyst, accel);
            ImportMode(BalanceFan, "Balance", map, hyst, accel);
            ImportMode(PerformanceFan, "Performance", map, hyst, accel);
        }
        catch
        {
        }
    }

    private static void ImportMode(FanProfileConfig target, string prefix, Dictionary<string, int> map, int hyst, int accel)
    {
        var pts = new List<FanCurvePoint>();
        for (int i = 4; i <= 8; i++)
        {
            if (map.TryGetValue($"{prefix}CurveCPUTempSpeed{i}", out var t) &&
                map.TryGetValue($"{prefix}CurveFanSpeed{i}", out var s))
            {
                pts.Add(new FanCurvePoint
                {
                    TempC = Math.Clamp(t, 35, 100),
                    Rpm = Math.Clamp(s * 100, 0, 4500)
                });
            }
        }

        if (pts.Count == 5)
        {
            target.Points = pts;
            target.Hysteresis = Math.Clamp(hyst, 2, 8);
            target.Acceleration = accel;
        }
    }

    public FanProfileConfig GetProfileForMode(PowerMode mode) => mode switch
    {
        PowerMode.Quiet => QuietFan,
        PowerMode.Performance or PowerMode.Custom => PerformanceFan,
        _ => BalanceFan
    };

    public static FanProfileConfig CreateDefaultQuiet() => new()
    {
        ZeroRpmIdle = true,
        Hysteresis = 5,
        Acceleration = 2,
        Points =
        [
            new() { TempC = 45, Rpm = 1800 },
            new() { TempC = 55, Rpm = 2200 },
            new() { TempC = 68, Rpm = 2600 },
            new() { TempC = 72, Rpm = 2900 },
            new() { TempC = 78, Rpm = 3500 },
        ]
    };

    public static FanProfileConfig CreateDefaultBalance() => new()
    {
        ZeroRpmIdle = true,
        Hysteresis = 5,
        Acceleration = 2,
        Points =
        [
            new() { TempC = 45, Rpm = 1800 },
            new() { TempC = 55, Rpm = 2200 },
            new() { TempC = 68, Rpm = 2600 },
            new() { TempC = 78, Rpm = 3500 },
            new() { TempC = 85, Rpm = 3800 },
        ]
    };

    public static FanProfileConfig CreateDefaultPerformance() => new()
    {
        ZeroRpmIdle = false,
        Hysteresis = 5,
        Acceleration = 2,
        Points =
        [
            new() { TempC = 45, Rpm = 1800 },
            new() { TempC = 55, Rpm = 2700 },
            new() { TempC = 68, Rpm = 3700 },
            new() { TempC = 78, Rpm = 4500 },
            new() { TempC = 91, Rpm = 4500 },
        ]
    };
}
