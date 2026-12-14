using LegionCtl.Hardware;
using LegionCtl.Models;

namespace LegionCtl.Cli;

public static class CliRunner
{
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintHelp();
                return 0;
            }
            return Execute(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static int Execute(string[] args)
    {
        string cmd = args[0].ToLowerInvariant();
        switch (cmd)
        {
            case "status":
                PrintStatus();
                return 0;

            case "power":
                if (args.Length < 2)
                {
                    Console.WriteLine($"power mode: {WmiService.GetPowerMode().ToString().ToLowerInvariant()}");
                    return 0;
                }
                var pm = args[1].ToLowerInvariant() switch
                {
                    "quiet" => PowerMode.Quiet,
                    "balance" or "balanced" => PowerMode.Balance,
                    "performance" or "perf" => PowerMode.Performance,
                    _ => throw new ArgumentException($"unknown power mode '{args[1]}' (quiet|balance|performance)")
                };
                WmiService.SetPowerMode(pm);
                Console.WriteLine($"power mode set: {WmiService.GetPowerMode().ToString().ToLowerInvariant()}");
                return 0;

            case "battery":
                if (args.Length < 2)
                {
                    Console.WriteLine($"battery mode: {EnergyDriver.GetBatteryMode().ToString().ToLowerInvariant()}");
                    return 0;
                }
                var bm = args[1].ToLowerInvariant() switch
                {
                    "conservation" or "storage" => BatteryChargeMode.Conservation,
                    "normal" => BatteryChargeMode.Normal,
                    "rapid" or "quick" => BatteryChargeMode.Rapid,
                    _ => throw new ArgumentException($"unknown battery mode '{args[1]}' (conservation|normal|rapid)")
                };
                EnergyDriver.SetBatteryMode(bm);
                Console.WriteLine($"battery mode set: {EnergyDriver.GetBatteryMode().ToString().ToLowerInvariant()}");
                return 0;

            case "fnlock":
                if (args.Length < 2)
                {
                    Console.WriteLine($"fnlock: {(EnergyDriver.GetFnLock() ? "on" : "off")}");
                    return 0;
                }
                bool fnOn = ParseBool(args[1]);
                EnergyDriver.SetFnLock(fnOn);
                Console.WriteLine($"fnlock set: {(EnergyDriver.GetFnLock() ? "on" : "off")}");
                return 0;

            case "mic":
                if (args.Length < 2)
                {
                    var ms = PrivacyService.GetMicrophoneState();
                    Console.WriteLine($"microphone: {(ms.Enabled ? "on" : "muted")} ({ms.ActiveEndpoints} endpoints)");
                    return 0;
                }
                bool micOn = ParseBool(args[1]);
                PrivacyService.SetMicrophoneEnabled(micOn);
                Console.WriteLine($"microphone set: {(micOn ? "on" : "muted")}");
                return 0;

            case "camera":
                if (args.Length < 2)
                {
                    var cs = PrivacyService.GetCameraState();
                    Console.WriteLine($"camera: software={(cs.SoftwareAllowed ? "allow" : "deny")}, e-shutter={(cs.HardwarePresent ? "on" : "off")}");
                    return 0;
                }
                bool camOn = ParseBool(args[1]);
                PrivacyService.SetCameraEnabled(camOn);
                Console.WriteLine($"camera software access set: {(camOn ? "allow" : "deny")}");
                return 0;

            case "gpu":
                return ExecuteGpu(args);

            case "fan":
                return ExecuteFan(args);

            default:
                PrintHelp();
                return 0;
        }
    }

    private static int ExecuteGpu(string[] args)
    {
        if (args.Length < 2 || args[1].Equals("info", StringComparison.OrdinalIgnoreCase))
        {
            var g = GpuService.GetStatus();
            Console.WriteLine($"gpu: {g.Name}");
            Console.WriteLine($"  core:   {g.CoreClockMhz} MHz (offset {g.CoreOffsetMhz:+0;-0;0} MHz)");
            Console.WriteLine($"  memory: {g.MemoryClockMhz} MHz (offset {g.MemoryOffsetMhz:+0;-0;0} MHz)");
            Console.WriteLine($"  usage:  {g.UsagePercent}%");
            Console.WriteLine($"  temp:   {g.TemperatureC}C");
            return 0;
        }

        string sub = args[1].ToLowerInvariant();
        if (sub == "reset")
        {
            GpuService.ApplyOverclock(0, 0);
            Console.WriteLine("gpu oc reset: core +0 MHz, memory +0 MHz");
            return 0;
        }

        if (sub == "oc")
        {
            int core = 0, mem = 0;
            for (int i = 2; i < args.Length - 1; i++)
            {
                if (args[i] == "--core") int.TryParse(args[++i], out core);
                else if (args[i] == "--memory") int.TryParse(args[++i], out mem);
            }
            GpuService.ApplyOverclock(core, mem);
            Console.WriteLine($"gpu oc applied: core {core:+0;-0;0} MHz, memory {mem:+0;-0;0} MHz");
            return 0;
        }

        PrintHelp();
        return 1;
    }

    private static int ExecuteFan(string[] args)
    {
        if (args.Length < 2 || args[1].Equals("info", StringComparison.OrdinalIgnoreCase))
        {
            var s = FanControlService.GetSensors();
            Console.WriteLine($"fans: fan1={s.Fan1Rpm} RPM, fan2={s.Fan2Rpm} RPM | cpu={s.CpuTempC}C, gpu={s.GpuTempC}C");
            return 0;
        }

        string sub = args[1].ToLowerInvariant();
        switch (sub)
        {
            case "auto":
            case "reset":
                FanControlService.ResetToBiosDefault();
                Console.WriteLine("fan mode: bios auto");
                return 0;
            case "max":
                FanControlService.SetMaxSpeedMode(true);
                Console.WriteLine("fan mode: max speed");
                return 0;
            case "lock":
                FanControlService.SetFanLockMode(true);
                Console.WriteLine("fan mode: locked current speed");
                return 0;
            case "curve":
                var cfg = AppConfig.Load();
                var pm = WmiService.GetPowerMode();
                FanControlService.ApplyCustomCurve(cfg.GetProfileForMode(pm));
                Console.WriteLine($"fan mode: custom EC curve applied for {pm}");
                return 0;
            default:
                PrintHelp();
                return 1;
        }
    }

    private static void PrintStatus()
    {
        var pwr = ElevationHelper.GetSystemPowerInfo();
        string pmStr;
        try { pmStr = WmiService.GetPowerMode().ToString().ToLowerInvariant(); }
        catch (Exception e) { pmStr = $"unavailable ({e.Message})"; }

        string bmStr;
        try { bmStr = EnergyDriver.GetBatteryMode().ToString().ToLowerInvariant(); }
        catch (Exception e) { bmStr = $"error ({e.Message})"; }

        string fnStr;
        try { fnStr = EnergyDriver.GetFnLock() ? "on" : "off"; }
        catch (Exception e) { fnStr = $"error ({e.Message})"; }

        var mic = PrivacyService.GetMicrophoneState();
        var cam = PrivacyService.GetCameraState();
        var gpu = GpuService.GetStatus();
        var sensors = FanControlService.GetSensors();

        Console.WriteLine($"admin:        {(ElevationHelper.IsAdministrator() ? "yes" : "no")}");
        Console.WriteLine($"power mode:   {pmStr}");
        Console.WriteLine($"battery:      {bmStr} ({pwr.BatteryPercent}%, {(pwr.AcOnline ? "AC connected" : "on battery")})");
        Console.WriteLine($"fnlock:       {fnStr}");
        Console.WriteLine($"microphone:   {(mic.Available ? (mic.Enabled ? "on" : "muted") : "unavailable")}");
        Console.WriteLine($"camera:       {(cam.SoftwareAllowed ? "allow" : "deny")} (e-shutter: {(cam.HardwarePresent ? "on" : "off")})");
        Console.WriteLine($"fans:         {(sensors.Fan1Rpm >= 0 ? $"{sensors.Fan1Rpm} / {sensors.Fan2Rpm} RPM" : "require admin")} (cpu {(sensors.CpuTempC > 0 ? $"{sensors.CpuTempC}C" : "?")})");
        Console.WriteLine($"gpu:          {gpu.Name}");
        Console.WriteLine($"  clocks:     core {gpu.CoreClockMhz} MHz ({gpu.CoreOffsetMhz:+0;-0;0}), mem {gpu.MemoryClockMhz} MHz ({gpu.MemoryOffsetMhz:+0;-0;0})");
        Console.WriteLine($"  telemetry:  usage {gpu.UsagePercent}%, temp {gpu.TemperatureC}C");
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Legion Control CLI (legionctl) — Lenovo Legion 5 15ACH6H");
        Console.WriteLine("Usage:");
        Console.WriteLine("  legionctl status                  Show full hardware status");
        Console.WriteLine("  legionctl power [quiet|balance|performance]");
        Console.WriteLine("  legionctl battery [conservation|normal|rapid]");
        Console.WriteLine("  legionctl fnlock [on|off]");
        Console.WriteLine("  legionctl mic [on|off]");
        Console.WriteLine("  legionctl camera [on|off]");
        Console.WriteLine("  legionctl gpu [info | reset | oc --core <MHz> --memory <MHz>]");
        Console.WriteLine("  legionctl fan [info | auto | curve | max | lock]");
    }

    private static bool ParseBool(string s) => s.ToLowerInvariant() switch
    {
        "on" or "1" or "true" or "enable" or "allow" => true,
        "off" or "0" or "false" or "disable" or "mute" or "deny" => false,
        _ => throw new ArgumentException($"expected on|off, got '{s}'")
    };
}
