using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using LegionCtl.Models;
using Microsoft.Win32.SafeHandles;

namespace LegionCtl.Hardware;

public static class FanControlService
{
    // Exact RwDrv.sys IOCTLs verified from LFCSetup.exe (PoC.exe) for Legion 5 15ACH6H (FE_D5 / GKCN65WW)
    private const uint IOCTL_RW_READ_PHYS = 0x00222808;
    private const uint IOCTL_RW_WRITE_PHYS = 0x0022280C;
    private const uint IOCTL_RW_READ_PORT = 0x00222810;
    private const uint IOCTL_RW_WRITE_PORT = 0x00222814;

    // Legion 5 15ACH6H (82JU, GKCN65WW) EC RAM MMIO base = 0xFE00D000 => 0xC500 maps to 0xFE00D500 (FE_D5)
    private const ulong EC_MMIO_BASE = 0xFE00D000UL;
    private const ulong ADDR_CUR_POINT = 0xFE00D534UL;
    private const ulong ADDR_POINT_COUNT = 0xFE00D535UL;
    private const ulong ADDR_CPU_TEMP = 0xFE00D538UL;
    private const ulong ADDR_GPU_TEMP = 0xFE00D53AUL;
    private const ulong ADDR_FAN2_TABLE = 0xFE00D540UL; // 11 bytes (0..10), RPM / 100
    private const ulong ADDR_FAN1_TABLE = 0xFE00D550UL; // 11 bytes (0..10), RPM / 100
    private const ulong ADDR_ACCEL_TABLE = 0xFE00D560UL; // 11 bytes
    private const ulong ADDR_DECEL_TABLE = 0xFE00D570UL; // 11 bytes
    private const ulong ADDR_CPU_UP = 0xFE00D580UL; // 11 bytes
    private const ulong ADDR_CPU_DOWN = 0xFE00D590UL; // 11 bytes
    private const ulong ADDR_GPU_UP = 0xFE00D5A0UL; // 11 bytes
    private const ulong ADDR_GPU_DOWN = 0xFE00D5B0UL; // 11 bytes
    private const ulong ADDR_IC_UP = 0xFE00D5C0UL; // 11 bytes
    private const ulong ADDR_IC_DOWN = 0xFE00D5D0UL; // 11 bytes
    private const ulong ADDR_PROFILE_LOCK = 0xFE00D5F4UL; // bit 0: lock EC curve
    private const ulong ADDR_CHG_CNT1 = 0xFE00D5FEUL;
    private const ulong ADDR_CHG_CNT2 = 0xFE00D5FFUL;
    private const ulong ADDR_FAN1_LIVE = 0xFE00D600UL; // live Fan 1 speed (/100)
    private const ulong ADDR_FAN2_LIVE = 0xFE00D601UL; // live Fan 2 speed (/100)
    private const ulong ADDR_CPU_LVL = 0xFE00D634UL;
    private const ulong ADDR_GPU_LVL = 0xFE00D635UL;
    private const ulong ADDR_IC_LVL = 0xFE00D636UL;

    private const ushort PM_STATUS_CMD_PORT = 0x66;
    private const ushort PM_DATA_PORT = 0x62;

    private static readonly object EcLock = new();
    private static FanOperatingMode _currentMode = FanOperatingMode.BiosAuto;

    public static FanOperatingMode CurrentMode => _currentMode;

    [StructLayout(LayoutKind.Sequential)]
    private struct RwPhysRequest
    {
        public ulong PhysAddress;
        public ulong Length;
        public IntPtr Buffer;
    }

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
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    public static bool IsEcDriverInstalled()
    {
        try
        {
            using var sc = new ServiceController("LFCRW");
            _ = sc.Status;
            return true;
        }
        catch
        {
            return File.Exists(@"C:\Program Files (x86)\LegionFanControl\RwDrv.sys");
        }
    }

    private static SafeFileHandle OpenRwDriver(bool startIfNeeded)
    {
        var handle = CreateFileW(@"\\.\RwDrv", 0xC0000000u, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        if (!startIfNeeded || !ElevationHelper.IsAdministrator())
            return handle;

        try
        {
            using var sc = new ServiceController("LFCRW");
            if (sc.Status == ServiceControllerStatus.Stopped)
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(3));
            }
        }
        catch
        {
        }

        return CreateFileW(@"\\.\RwDrv", 0xC0000000u, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
    }

    private static unsafe byte ReadPhysByte(SafeFileHandle hDriver, ulong physAddr)
    {
        byte val = 0;
        var req = new RwPhysRequest
        {
            PhysAddress = physAddr,
            Length = 1,
            Buffer = (IntPtr)(&val)
        };
        if (!DeviceIoControl(hDriver, IOCTL_RW_READ_PHYS, (IntPtr)(&req), (uint)sizeof(RwPhysRequest), (IntPtr)(&req), (uint)sizeof(RwPhysRequest), out _, IntPtr.Zero))
            throw new InvalidOperationException($"Đọc EC MMIO 0x{physAddr:X} thất bại.");
        return val;
    }

    private static unsafe void WritePhysByte(SafeFileHandle hDriver, ulong physAddr, byte val)
    {
        var req = new RwPhysRequest
        {
            PhysAddress = physAddr,
            Length = 1,
            Buffer = (IntPtr)(&val)
        };
        if (!DeviceIoControl(hDriver, IOCTL_RW_WRITE_PHYS, (IntPtr)(&req), (uint)sizeof(RwPhysRequest), IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new InvalidOperationException($"Ghi EC MMIO 0x{physAddr:X} thất bại.");
    }

    private static unsafe byte ReadIoPort(SafeFileHandle hDriver, ushort port)
    {
        byte* buf = stackalloc byte[256];
        *(ushort*)buf = port;
        DeviceIoControl(hDriver, IOCTL_RW_READ_PORT, (IntPtr)buf, 256, (IntPtr)buf, 256, out _, IntPtr.Zero);
        return buf[4];
    }

    private static unsafe void WriteIoPort(SafeFileHandle hDriver, ushort port, byte value)
    {
        byte* buf = stackalloc byte[256];
        *(ushort*)buf = port;
        buf[4] = value;
        DeviceIoControl(hDriver, IOCTL_RW_WRITE_PORT, (IntPtr)buf, 256, (IntPtr)buf, 256, out _, IntPtr.Zero);
    }

    private static void WaitPmIbe(SafeFileHandle hDriver)
    {
        for (int i = 0; i < 2000; i++)
        {
            if ((ReadIoPort(hDriver, PM_STATUS_CMD_PORT) & 0x02) == 0)
                return;
        }
    }

    private static void WritePmEcReg(SafeFileHandle hDriver, byte reg, byte val)
    {
        WaitPmIbe(hDriver);
        WriteIoPort(hDriver, PM_STATUS_CMD_PORT, 0x81);
        WaitPmIbe(hDriver);
        WriteIoPort(hDriver, PM_DATA_PORT, reg);
        WaitPmIbe(hDriver);
        WriteIoPort(hDriver, PM_DATA_PORT, val);
        WaitPmIbe(hDriver);
    }

    private static bool VerifyFeD5Signature(SafeFileHandle hDriver)
    {
        // On Legion 5 15ACH6H (GKCN65WW), 0xFE00D5C4..C7 = 0x7F and CPU ramp-up bytes are valid temperatures (1..127)
        byte c4 = ReadPhysByte(hDriver, ADDR_IC_UP + 4);
        byte c5 = ReadPhysByte(hDriver, ADDR_IC_UP + 5);
        byte t0 = ReadPhysByte(hDriver, ADDR_CPU_UP);
        return (c4 == 0x7F && c5 == 0x7F) || (t0 > 15 && t0 <= 127);
    }

    public static ThermalSensorSnapshot GetSensors()
    {
        var wmiSnap = WmiService.GetSensors();
        if (wmiSnap.Available && wmiSnap.Fan1Rpm >= 0 && wmiSnap.CpuTempC > 0)
            return wmiSnap;

        lock (EcLock)
        {
            using var hDriver = OpenRwDriver(startIfNeeded: false);
            if (!hDriver.IsInvalid)
            {
                try
                {
                    int cpu = ReadPhysByte(hDriver, ADDR_CPU_TEMP);
                    int gpu = ReadPhysByte(hDriver, ADDR_GPU_TEMP);
                    int f1 = ReadPhysByte(hDriver, ADDR_FAN1_LIVE) * 100;
                    int f2 = ReadPhysByte(hDriver, ADDR_FAN2_LIVE) * 100;
                    if (f1 > 6000) f1 = 0;
                    if (f2 > 6000) f2 = 0;
                    return new ThermalSensorSnapshot(
                        cpu > 0 && cpu < 120 ? cpu : wmiSnap.CpuTempC,
                        gpu > 0 && gpu < 120 ? gpu : wmiSnap.GpuTempC,
                        f1,
                        f2,
                        true);
                }
                catch
                {
                }
            }
        }

        return wmiSnap;
    }

    public static void ApplyCustomCurve(FanProfileConfig profile)
    {
        if (!ElevationHelper.IsAdministrator())
            throw new UnauthorizedAccessException("Điều khiển đường quạt EC yêu cầu quyền Administrator.");

        if (profile.Points.Count < 5)
            throw new ArgumentException("Cần đủ 5 điểm đường quạt.");

        lock (EcLock)
        {
            using var hDriver = OpenRwDriver(startIfNeeded: true);
            if (hDriver.IsInvalid)
                throw new InvalidOperationException("Không thể mở driver EC (LFCRW / RwDrv.sys). Hãy kiểm tra quyền Admin.");

            if (!VerifyFeD5Signature(hDriver))
                throw new InvalidOperationException("Không khớp chữ ký EC FE_D5 của Legion 5 15ACH6H.");

            // Release MaxFan / FanLock first
            try { WmiService.SetMaxFanCooling(false); } catch { }
            WritePmEcReg(hDriver, 0xBD, 0x80);
            WritePmEcReg(hDriver, 0xAB, 0x00);

            // Build 10-point EC table matching LegionFanControl v2 FE_D5 layout:
            // Slots 0..3: idle / low points (0 RPM when ZeroRpmIdle is enabled, else gentle 1400..1700 RPM)
            // Slots 4..8: user's 5 curve points
            // Slot 9: safety ceiling (127C, max RPM of slot 8 or >= 3800 RPM)
            byte[] rpmUnits = new byte[10];
            byte[] cpuUp = new byte[10];
            byte[] cpuDown = new byte[10];
            byte[] gpuUp = new byte[10];
            byte[] gpuDown = new byte[10];
            byte[] icUp = new byte[10];
            byte[] icDown = new byte[10];

            var sorted = profile.Points.OrderBy(p => p.TempC).ToArray();
            int hyst = Math.Clamp(profile.Hysteresis, 2, 8);
            byte accel = (byte)Math.Clamp(profile.Acceleration, 1, 5);

            int firstTemp = Math.Clamp(sorted[0].TempC, 38, 85);
            for (int i = 0; i < 4; i++)
            {
                rpmUnits[i] = profile.ZeroRpmIdle ? (byte)0 : (byte)Math.Clamp(sorted[0].Rpm / 100, 14, 45);
                int stepTemp = Math.Max(25 + i * 4, firstTemp - (4 - i) * 3);
                cpuUp[i] = (byte)Math.Clamp(stepTemp, 25, firstTemp - 1);
                cpuDown[i] = i == 0 ? (byte)0 : (byte)Math.Max(0, cpuUp[i] - hyst);
                gpuUp[i] = 0x7F;
                gpuDown[i] = 0;
                icUp[i] = 0x7F;
                icDown[i] = 0;
            }

            for (int k = 0; k < 5; k++)
            {
                int slot = 4 + k;
                int prevTemp = cpuUp[slot - 1];
                int t = Math.Clamp(Math.Max(sorted[k].TempC, prevTemp + 1), 35, 105);
                int r = Math.Clamp(sorted[k].Rpm / 100, 0, 45);
                if (r > 0 && r < 14) r = 14; // Legion 5 Gen 6 minimum spinning RPM ~1400

                rpmUnits[slot] = (byte)r;
                cpuUp[slot] = (byte)t;
                cpuDown[slot] = (byte)Math.Max(0, t - hyst);
                gpuUp[slot] = (byte)Math.Clamp(t + 2, 40, 105);
                gpuDown[slot] = (byte)Math.Max(0, gpuUp[slot] - hyst);
                icUp[slot] = 0x7F;
                icDown[slot] = 0;
            }

            // Slot 9 safety ceiling
            rpmUnits[9] = (byte)Math.Max((int)rpmUnits[8], 42);
            cpuUp[9] = 127;
            cpuDown[9] = (byte)Math.Max(0, sorted[4].TempC);
            gpuUp[9] = 127;
            gpuDown[9] = (byte)Math.Max(0, sorted[4].TempC);
            icUp[9] = 127;
            icDown[9] = 0;

            // Unlock temporarily, reset counters, write tables, lock EC curve
            byte lockVal = ReadPhysByte(hDriver, ADDR_PROFILE_LOCK);
            WritePhysByte(hDriver, ADDR_PROFILE_LOCK, (byte)(lockVal & ~1));

            WritePhysByte(hDriver, ADDR_CHG_CNT1, 0);
            WritePhysByte(hDriver, ADDR_CHG_CNT2, 0);

            for (uint i = 0; i < 10; i++)
            {
                WritePhysByte(hDriver, ADDR_FAN2_TABLE + i, rpmUnits[i]);
                WritePhysByte(hDriver, ADDR_FAN1_TABLE + i, rpmUnits[i]);
                WritePhysByte(hDriver, ADDR_ACCEL_TABLE + i, accel);
                WritePhysByte(hDriver, ADDR_DECEL_TABLE + i, accel);
                WritePhysByte(hDriver, ADDR_CPU_UP + i, cpuUp[i]);
                WritePhysByte(hDriver, ADDR_CPU_DOWN + i, cpuDown[i]);
                WritePhysByte(hDriver, ADDR_GPU_UP + i, gpuUp[i]);
                WritePhysByte(hDriver, ADDR_GPU_DOWN + i, gpuDown[i]);
                WritePhysByte(hDriver, ADDR_IC_UP + i, icUp[i]);
                WritePhysByte(hDriver, ADDR_IC_DOWN + i, icDown[i]);
            }

            WritePhysByte(hDriver, ADDR_POINT_COUNT, 10);
            WritePhysByte(hDriver, ADDR_CUR_POINT, 0);
            WritePhysByte(hDriver, ADDR_CPU_LVL, 0);
            WritePhysByte(hDriver, ADDR_GPU_LVL, 0);
            WritePhysByte(hDriver, ADDR_IC_LVL, 0);
            WritePhysByte(hDriver, ADDR_CHG_CNT1, 0x64);
            WritePhysByte(hDriver, ADDR_CHG_CNT2, 0x64);

            // Lock profile so EC preserves custom curve without needing a background polling loop
            WritePhysByte(hDriver, ADDR_PROFILE_LOCK, (byte)(lockVal | 1));
            _currentMode = FanOperatingMode.CustomCurve;
        }
    }

    public static void SetMaxSpeedMode(bool enabled)
    {
        if (!ElevationHelper.IsAdministrator())
            throw new UnauthorizedAccessException("Chế độ Max Fan yêu cầu quyền Administrator.");

        lock (EcLock)
        {
            using var hDriver = OpenRwDriver(startIfNeeded: true);
            if (!hDriver.IsInvalid)
            {
                try
                {
                    WritePmEcReg(hDriver, 0xAB, 0x00);
                    WritePmEcReg(hDriver, 0xBD, enabled ? (byte)0x40 : (byte)0x80);
                }
                catch { }
            }

            WmiService.SetMaxFanCooling(enabled);
            _currentMode = enabled ? FanOperatingMode.MaxSpeed : FanOperatingMode.BiosAuto;
        }
    }

    public static void SetFanLockMode(bool enabled)
    {
        if (!ElevationHelper.IsAdministrator())
            throw new UnauthorizedAccessException("Chế độ FanLock yêu cầu quyền Administrator.");

        lock (EcLock)
        {
            using var hDriver = OpenRwDriver(startIfNeeded: true);
            if (hDriver.IsInvalid)
                throw new InvalidOperationException("Không thể mở driver EC (LFCRW) để khóa tốc độ quạt.");

            if (enabled)
            {
                try { WmiService.SetMaxFanCooling(false); } catch { }
                WritePmEcReg(hDriver, 0xBD, 0x80);
                WritePmEcReg(hDriver, 0xAB, 0x08);
                _currentMode = FanOperatingMode.FanLock;
            }
            else
            {
                WritePmEcReg(hDriver, 0xAB, 0x00);
                _currentMode = FanOperatingMode.BiosAuto;
            }
        }
    }

    public static void ResetToBiosDefault()
    {
        if (!ElevationHelper.IsAdministrator())
            throw new UnauthorizedAccessException("Khôi phục quạt BIOS yêu cầu quyền Administrator.");

        lock (EcLock)
        {
            using var hDriver = OpenRwDriver(startIfNeeded: false);
            if (!hDriver.IsInvalid)
            {
                try
                {
                    WritePmEcReg(hDriver, 0xAB, 0x00);
                    WritePmEcReg(hDriver, 0xBD, 0x80);
                    byte lockVal = ReadPhysByte(hDriver, ADDR_PROFILE_LOCK);
                    WritePhysByte(hDriver, ADDR_PROFILE_LOCK, (byte)(lockVal & ~1));
                }
                catch { }
            }

            try { WmiService.SetMaxFanCooling(false); } catch { }

            // Re-applying current SmartFanMode causes Lenovo EC firmware to reload its ROM fan table
            var mode = WmiService.GetPowerMode();
            if (mode is PowerMode.Quiet or PowerMode.Balance or PowerMode.Performance)
                WmiService.SetPowerMode(mode, allowOnBattery: true);

            _currentMode = FanOperatingMode.BiosAuto;
        }
    }
}
