using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace LegionCtl.Hardware;

public readonly record struct SystemPowerInfo(bool AcOnline, int BatteryPercent, bool IsCharging);

public static class ElevationHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps);

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool TryRestartAsAdministrator(string extraArgs = "")
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = extraArgs,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static SystemPowerInfo GetSystemPowerInfo()
    {
        if (!GetSystemPowerStatus(out var sps))
            return new SystemPowerInfo(true, 100, false);

        bool ac = sps.ACLineStatus == 1;
        int pct = sps.BatteryLifePercent <= 100 ? sps.BatteryLifePercent : 100;
        bool charging = (sps.BatteryFlag & 0x08) != 0;
        return new SystemPowerInfo(ac, pct, charging);
    }
}
