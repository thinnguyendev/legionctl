using System.Runtime.InteropServices;
using System.Text;

namespace LegionCtl.Hardware;

public readonly record struct GpuStatusInfo(
    bool Available,
    string Name,
    int CoreClockMhz,
    int MemoryClockMhz,
    int UsagePercent,
    int TemperatureC,
    int CoreOffsetMhz,
    int MemoryOffsetMhz,
    int MinCoreOffsetMhz,
    int MaxCoreOffsetMhz,
    int MinMemOffsetMhz,
    int MaxMemOffsetMhz);

public static class GpuService
{
    private const uint IdInitialize = 0x0150E828;
    private const uint IdEnumPhysicalGpus = 0xE5AC921F;
    private const uint IdGetFullName = 0xCEEE8E9F;
    private const uint IdGetAllClockFrequencies = 0xDCB616C3;
    private const uint IdGetThermalSettings = 0xE3640A56;
    private const uint IdGetDynamicPstatesInfoEx = 0x60DED2ED;
    private const uint IdGetClockBoostRanges = 0x64B43A6A;
    private const uint IdGetClockBoostTable = 0x23F1B133;
    private const uint IdSetClockBoostTable = 0x0733E009;
    private const uint IdEnableOverclockedPstates = 0xB23B70EE;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvInitDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvEnumGpusDelegate([Out] IntPtr[] handles, out int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGpuBufferDelegate(IntPtr gpu, byte[] buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGpuThermalDelegate(IntPtr gpu, uint sensorIndex, byte[] buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGpuHandleOnlyDelegate(IntPtr gpu);

    private static bool _initialized;

    private static bool TryGetGpuHandle(out IntPtr gpuHandle)
    {
        gpuHandle = IntPtr.Zero;
        try
        {
            if (!_initialized)
            {
                var pInit = QueryInterface(IdInitialize);
                if (pInit == IntPtr.Zero) return false;
                var init = Marshal.GetDelegateForFunctionPointer<NvInitDelegate>(pInit);
                if (init() != 0) return false;
                _initialized = true;
            }

            var pEnum = QueryInterface(IdEnumPhysicalGpus);
            if (pEnum == IntPtr.Zero) return false;
            var enumGpus = Marshal.GetDelegateForFunctionPointer<NvEnumGpusDelegate>(pEnum);
            var handles = new IntPtr[64];
            if (enumGpus(handles, out int count) != 0 || count <= 0)
                return false;

            gpuHandle = handles[0];
            return gpuHandle != IntPtr.Zero;
        }
        catch
        {
            _initialized = false;
            return false;
        }
    }

    private readonly record struct BoostRangeInfo(
        bool Valid,
        byte GfxFirst,
        byte GfxLast,
        int GfxMinMhz,
        int GfxMaxMhz,
        bool HasMem,
        byte MemFirst,
        byte MemLast,
        int MemMinMhz,
        int MemMaxMhz);

    private static BoostRangeInfo ReadBoostRanges(IntPtr gpu)
    {
        var pFn = QueryInterface(IdGetClockBoostRanges);
        if (pFn == IntPtr.Zero)
            return default;

        var fn = Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pFn);
        const int sz = 2344;
        var buf = new byte[sz];
        BitConverter.GetBytes((1u << 16) | (uint)sz).CopyTo(buf, 0);

        if (fn(gpu, buf) != 0)
            return default;

        uint numClocks = Math.Min(BitConverter.ToUInt32(buf, 4), 32u);
        bool hasGfx = false, hasMem = false;
        byte gfxFirst = 0, gfxLast = 0, memFirst = 0, memLast = 0;
        int gfxMin = -500, gfxMax = 500, memMin = -1000, memMax = 3000;

        for (int i = 0; i < numClocks; i++)
        {
            int baseOff = 40 + i * 72;
            uint domain = BitConverter.ToUInt32(buf, baseOff + 4);
            int maxKhz = BitConverter.ToInt32(buf, baseOff + 40);
            int minKhz = BitConverter.ToInt32(buf, baseOff + 44);
            byte firstIdx = buf[baseOff + 48];
            byte lastIdx = buf[baseOff + 49];

            if (domain == 0 && lastIdx > 0) // Graphics
            {
                hasGfx = true;
                gfxFirst = firstIdx;
                gfxLast = lastIdx;
                // Driver reports 2x range in V1 boost ranges on Ampere; clamp practical safe range to +-500 MHz
                gfxMax = Math.Clamp(maxKhz / 2000, 100, 500);
                gfxMin = Math.Clamp(minKhz / 2000, -500, -100);
            }
            else if (domain == 4 && lastIdx > 0) // Memory
            {
                hasMem = true;
                memFirst = firstIdx;
                memLast = lastIdx;
                memMax = Math.Clamp(maxKhz / 1000, 200, 3000);
                memMin = Math.Clamp(minKhz / 1000, -2000, -100);
            }
        }

        return new BoostRangeInfo(hasGfx, gfxFirst, gfxLast, gfxMin, gfxMax, hasMem, memFirst, memLast, memMin, memMax);
    }

    private static (int CoreMhz, int MemMhz) ReadActiveOffsets(IntPtr gpu, BoostRangeInfo ranges)
    {
        if (!ranges.Valid)
            return (0, 0);

        var pGet = QueryInterface(IdGetClockBoostTable);
        if (pGet == IntPtr.Zero)
            return (0, 0);

        var fnGet = Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pGet);
        const int sz = 9248;
        var buf = new byte[sz];

        // Prefer struct version 2 (adjusted curve, 1:1 kHz) with fallback to V1
        int structVer = 2;
        BitConverter.GetBytes((2u << 16) | (uint)sz).CopyTo(buf, 0);
        if (fnGet(gpu, buf) != 0)
        {
            structVer = 1;
            Array.Clear(buf);
            BitConverter.GetBytes((1u << 16) | (uint)sz).CopyTo(buf, 0);
            if (fnGet(gpu, buf) != 0)
                return (0, 0);
        }

        int coreDiv = structVer == 2 ? 1000 : 2000;
        int coreMhz = ReadRangeDelta(buf, ranges.GfxFirst, ranges.GfxLast) / coreDiv;
        int memMhz = ranges.HasMem ? ReadRangeDelta(buf, ranges.MemFirst, ranges.MemLast) / 1000 : 0;
        return (coreMhz, memMhz);
    }

    private static int ReadRangeDelta(byte[] tableBuf, byte firstIdx, byte lastIdx)
    {
        int maxIdx = Math.Min((int)lastIdx, 254);
        for (int i = firstIdx; i <= maxIdx; i++)
        {
            int entryOff = 68 + i * 36;
            uint pointMode = BitConverter.ToUInt32(tableBuf, entryOff);
            if (pointMode == 0)
                return BitConverter.ToInt32(tableBuf, entryOff + 20);
        }
        return 0;
    }

    public static GpuStatusInfo GetStatus()
    {
        if (!TryGetGpuHandle(out var gpu))
            return new GpuStatusInfo(false, "NVIDIA GPU (Offline / Hybrid Sleep)", 0, 0, 0, 0, 0, 0, -500, 500, -1000, 3000);

        string name = "NVIDIA GeForce RTX 3060 Laptop GPU";
        try
        {
            var pName = QueryInterface(IdGetFullName);
            if (pName != IntPtr.Zero)
            {
                var nameBuf = new byte[64];
                if (Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pName)(gpu, nameBuf) == 0)
                {
                    int nul = Array.IndexOf(nameBuf, (byte)0);
                    name = Encoding.ASCII.GetString(nameBuf, 0, nul >= 0 ? nul : nameBuf.Length).Trim();
                }
            }
        }
        catch { }

        int coreClock = 0, memClock = 0;
        try
        {
            var pClk = QueryInterface(IdGetAllClockFrequencies);
            if (pClk != IntPtr.Zero)
            {
                // NV_GPU_CLOCK_FREQUENCIES_V2: size = 8 + 32 * 8 = 264 bytes; ClockType = 0 (Current) at +4
                const int clkSz = 264;
                var clkBuf = new byte[clkSz];
                BitConverter.GetBytes((2u << 16) | (uint)clkSz).CopyTo(clkBuf, 0);
                BitConverter.GetBytes(0u).CopyTo(clkBuf, 4);
                if (Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pClk)(gpu, clkBuf) == 0)
                {
                    // Domain 0 = Graphics (+8), Domain 4 = Memory (+8 + 4*8 = +40)
                    if ((BitConverter.ToUInt32(clkBuf, 8) & 1) != 0)
                        coreClock = (int)(BitConverter.ToUInt32(clkBuf, 12) / 1000);
                    if ((BitConverter.ToUInt32(clkBuf, 40) & 1) != 0)
                        memClock = (int)(BitConverter.ToUInt32(clkBuf, 44) / 1000);
                }
            }
        }
        catch { }

        int tempC = 0;
        try
        {
            var pTherm = QueryInterface(IdGetThermalSettings);
            if (pTherm != IntPtr.Zero)
            {
                // NV_GPU_THERMAL_SETTINGS_V2: 4 + 4 + 3 * 20 = 68 bytes
                const int thermSz = 68;
                var thermBuf = new byte[thermSz];
                BitConverter.GetBytes((2u << 16) | (uint)thermSz).CopyTo(thermBuf, 0);
                if (Marshal.GetDelegateForFunctionPointer<NvGpuThermalDelegate>(pTherm)(gpu, 15u, thermBuf) == 0)
                {
                    // First sensor CurrentTemp at +8 + 12 = +20
                    tempC = BitConverter.ToInt32(thermBuf, 20);
                }
            }
        }
        catch { }

        int usagePct = 0;
        try
        {
            var pDyn = QueryInterface(IdGetDynamicPstatesInfoEx);
            if (pDyn != IntPtr.Zero)
            {
                // NV_GPU_DYNAMIC_PSTATES_INFO_EX V1: 4 + 4 + 8 * 8 = 72 bytes
                const int dynSz = 72;
                var dynBuf = new byte[dynSz];
                BitConverter.GetBytes((1u << 16) | (uint)dynSz).CopyTo(dynBuf, 0);
                if (Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pDyn)(gpu, dynBuf) == 0)
                {
                    if ((BitConverter.ToUInt32(dynBuf, 8) & 1) != 0)
                        usagePct = (int)BitConverter.ToUInt32(dynBuf, 12);
                }
            }
        }
        catch { }

        var ranges = ReadBoostRanges(gpu);
        var (coreOff, memOff) = ReadActiveOffsets(gpu, ranges);

        return new GpuStatusInfo(
            true,
            name,
            coreClock,
            memClock,
            usagePct,
            tempC,
            coreOff,
            memOff,
            ranges.Valid ? ranges.GfxMinMhz : -500,
            ranges.Valid ? ranges.GfxMaxMhz : 500,
            ranges.HasMem ? ranges.MemMinMhz : -1000,
            ranges.HasMem ? ranges.MemMaxMhz : 3000);
    }

    public static void ApplyOverclock(int coreOffsetMhz, int memoryOffsetMhz)
    {
        if (!ElevationHelper.IsAdministrator())
            throw new UnauthorizedAccessException("Ép xung GPU yêu cầu chạy với quyền Administrator.");

        if (!TryGetGpuHandle(out var gpu))
            throw new InvalidOperationException("Không tìm thấy NVIDIA GPU hoạt động.");

        WmiService.EnsureBiosGpuOcEnabled();

        var ranges = ReadBoostRanges(gpu);
        if (!ranges.Valid)
            throw new InvalidOperationException("Driver NVIDIA không hỗ trợ bảng xung nhịp V/F trên thiết bị này.");

        coreOffsetMhz = Math.Clamp(coreOffsetMhz, ranges.GfxMinMhz, ranges.GfxMaxMhz);
        memoryOffsetMhz = Math.Clamp(memoryOffsetMhz, ranges.MemMinMhz, ranges.MemMaxMhz);

        try
        {
            var pEn = QueryInterface(IdEnableOverclockedPstates);
            if (pEn != IntPtr.Zero)
                Marshal.GetDelegateForFunctionPointer<NvGpuHandleOnlyDelegate>(pEn)(gpu);
        }
        catch { }

        var pGet = QueryInterface(IdGetClockBoostTable);
        var pSet = QueryInterface(IdSetClockBoostTable);
        if (pGet == IntPtr.Zero || pSet == IntPtr.Zero)
            throw new InvalidOperationException("Không tìm thấy API ClockBoostTable trong nvapi64.dll.");

        var fnGet = Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pGet);
        var fnSet = Marshal.GetDelegateForFunctionPointer<NvGpuBufferDelegate>(pSet);

        const int sz = 9248;
        var buf = new byte[sz];
        int structVer = 2;
        BitConverter.GetBytes((2u << 16) | (uint)sz).CopyTo(buf, 0);
        int rc = fnGet(gpu, buf);
        if (rc != 0)
        {
            structVer = 1;
            Array.Clear(buf);
            BitConverter.GetBytes((1u << 16) | (uint)sz).CopyTo(buf, 0);
            rc = fnGet(gpu, buf);
            if (rc != 0)
                throw new InvalidOperationException($"Đọc bảng xung GPU thất bại (NVAPI code {rc}).");
        }

        int coreDeltaKhz = coreOffsetMhz * (structVer == 2 ? 1000 : 2000);
        int memDeltaKhz = memoryOffsetMhz * 1000;

        int gfxEnd = Math.Min((int)ranges.GfxLast, 254);
        for (int i = ranges.GfxFirst; i <= gfxEnd; i++)
        {
            int entryOff = 68 + i * 36;
            if (BitConverter.ToUInt32(buf, entryOff) == 0)
                BitConverter.GetBytes(coreDeltaKhz).CopyTo(buf, entryOff + 20);
        }

        if (ranges.HasMem)
        {
            int memEnd = Math.Min((int)ranges.MemLast, 254);
            for (int i = ranges.MemFirst; i <= memEnd; i++)
            {
                int entryOff = 68 + i * 36;
                if (BitConverter.ToUInt32(buf, entryOff) == 0)
                    BitConverter.GetBytes(memDeltaKhz).CopyTo(buf, entryOff + 20);
            }
        }

        int setRc = fnSet(gpu, buf);
        if (setRc != 0)
            throw new InvalidOperationException($"Áp dụng ép xung GPU thất bại (NVAPI code {setRc}).");
    }
}
