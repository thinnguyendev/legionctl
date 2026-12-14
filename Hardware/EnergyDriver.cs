using System.ComponentModel;
using System.Runtime.InteropServices;
using LegionCtl.Models;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LegionCtl.Hardware;

public static class EnergyDriver
{
    private const uint IOCTL_ENERGY_SETTINGS = 0x831020E8;
    private const uint IOCTL_ENERGY_BATTERY_CHARGE_MODE = 0x831020F8;
    private const uint GENERIC_READ_WRITE = 0xC0000000;
    private const uint FILE_SHARE_READ_WRITE = 0x00000003;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    private static readonly object SyncLock = new();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref uint lpInBuffer,
        uint nInBufferSize,
        out uint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static uint SendIoctl(uint ioctl, uint input)
    {
        lock (SyncLock)
        {
            using var handle = CreateFileW(
                @"\\.\EnergyDrv",
                GENERIC_READ_WRITE,
                FILE_SHARE_READ_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Không thể mở \\\\.\\EnergyDrv (thiếu Lenovo Energy Driver)");

            if (!DeviceIoControl(handle, ioctl, ref input, sizeof(uint), out uint output, sizeof(uint), out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"EnergyDrv IOCTL 0x{ioctl:X8} thất bại");

            return output;
        }
    }

    public static BatteryChargeMode GetBatteryMode()
    {
        uint state = SendIoctl(IOCTL_ENERGY_BATTERY_CHARGE_MODE, 0xFF);
        if ((state & 0x20) != 0)
            return BatteryChargeMode.Conservation;
        if ((state & 0x04) != 0)
            return BatteryChargeMode.Rapid;
        return BatteryChargeMode.Normal;
    }

    public static void SetBatteryMode(BatteryChargeMode mode)
    {
        uint[] codes = mode switch
        {
            BatteryChargeMode.Conservation => [0x08u, 0x03u],
            BatteryChargeMode.Normal => [0x05u, 0x08u],
            BatteryChargeMode.Rapid => [0x05u, 0x07u],
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        foreach (var c in codes)
            SendIoctl(IOCTL_ENERGY_BATTERY_CHARGE_MODE, c);

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Lenovo\VantageService\AddinData\IdeaNotebookAddin");
            var regVal = mode switch
            {
                BatteryChargeMode.Conservation => "Storage",
                BatteryChargeMode.Rapid => "Quick",
                _ => "Normal"
            };
            key?.SetValue("BatteryChargeMode", regVal, RegistryValueKind.String);
        }
        catch
        {
        }
    }

    // Legion 5 Gen 6 (82JU): bit 10 of IOCTL_ENERGY_SETTINGS(0x02) is inverted:
    // bit10 == 0 => FnLock ON, bit10 == 1 => FnLock OFF.
    // Writing 0x0F sets FnLock ON; writing 0x0E sets FnLock OFF.
    public static bool GetFnLock()
    {
        uint state = SendIoctl(IOCTL_ENERGY_SETTINGS, 0x02);
        bool rawBit10 = ((state >> 10) & 1) != 0;
        return !rawBit10;
    }

    public static void SetFnLock(bool enabled)
    {
        uint cmd = enabled ? 0x0Fu : 0x0Eu;
        SendIoctl(IOCTL_ENERGY_SETTINGS, cmd);
    }
}
