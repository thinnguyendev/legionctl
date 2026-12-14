using System.Management;
using LegionCtl.Models;

namespace LegionCtl.Hardware;

public readonly record struct ThermalSensorSnapshot(
    int CpuTempC,
    int GpuTempC,
    int Fan1Rpm,
    int Fan2Rpm,
    bool Available);

public static class WmiService
{
    private const string WmiNamespace = @"root\WMI";
    private const string GameZoneClass = "LENOVO_GAMEZONE_DATA";
    private const string FanMethodClass = "LENOVO_FAN_METHOD";

    private static ManagementObject GetFirstInstance(string className)
    {
        var scope = new ManagementScope(WmiNamespace);
        scope.Connect();
        using var searcher = new ManagementObjectSearcher(scope, new SelectQuery($"SELECT * FROM {className}"));
        using var collection = searcher.Get();
        foreach (ManagementObject obj in collection)
            return obj;

        throw new InvalidOperationException($"Không tìm thấy WMI instance cho {className}");
    }

    private static int InvokeGameZoneGetInt(string methodName, string outProp = "Data")
    {
        using var instance = GetFirstInstance(GameZoneClass);
        using var outParams = instance.InvokeMethod(methodName, null, null);
        if (outParams is null)
            throw new InvalidOperationException($"{methodName} không trả về dữ liệu");
        return Convert.ToInt32(outParams[outProp]);
    }

    private static void InvokeGameZoneSetInt(string methodName, int data, string inProp = "Data")
    {
        using var instance = GetFirstInstance(GameZoneClass);
        using var inParams = instance.GetMethodParameters(methodName);
        inParams[inProp] = data;
        using var _ = instance.InvokeMethod(methodName, inParams, null);
    }

    public static PowerMode GetPowerMode()
    {
        int val = InvokeGameZoneGetInt("GetSmartFanMode");
        return val switch
        {
            1 => PowerMode.Quiet,
            2 => PowerMode.Balance,
            3 => PowerMode.Performance,
            255 => PowerMode.Custom,
            _ => PowerMode.Balance
        };
    }

    public static void SetPowerMode(PowerMode mode, bool allowOnBattery = false)
    {
        if (mode == PowerMode.Performance && !allowOnBattery && !ElevationHelper.GetSystemPowerInfo().AcOnline)
            throw new InvalidOperationException("Chế độ Performance yêu cầu cắm sạc AC.");

        int current = 0;
        try { current = InvokeGameZoneGetInt("GetSmartFanMode"); } catch { }

        int target = (int)mode;
        // Workaround for Lenovo EC Quiet -> Performance transition quirk
        if (current == (int)PowerMode.Quiet && target == (int)PowerMode.Performance)
        {
            InvokeGameZoneSetInt("SetSmartFanMode", (int)PowerMode.Balance);
            Thread.Sleep(350);
        }

        InvokeGameZoneSetInt("SetSmartFanMode", target);
    }

    public static void EnsureBiosGpuOcEnabled()
    {
        try
        {
            int supported = InvokeGameZoneGetInt("IsBIOSSupportOC");
            if (supported > 0)
            {
                int mode = InvokeGameZoneGetInt("GetBIOSOCMode");
                if (mode == 0)
                    InvokeGameZoneSetInt("SetBIOSOC", 1);
            }
        }
        catch
        {
        }
    }

    public static bool GetMaxFanCooling()
    {
        try
        {
            using var fan = GetFirstInstance(FanMethodClass);
            using var outParams = fan.InvokeMethod("Fan_Get_FullSpeed", null, null);
            if (outParams?["Status"] is not null)
                return Convert.ToBoolean(outParams["Status"]);
        }
        catch
        {
        }

        try
        {
            return InvokeGameZoneGetInt("GetFanCoolingStatus") > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void SetMaxFanCooling(bool enabled)
    {
        bool applied = false;
        try
        {
            using var fan = GetFirstInstance(FanMethodClass);
            using var inParams = fan.GetMethodParameters("Fan_Set_FullSpeed");
            inParams["Status"] = enabled ? 1 : 0;
            using var _ = fan.InvokeMethod("Fan_Set_FullSpeed", inParams, null);
            applied = true;
        }
        catch
        {
        }

        try
        {
            InvokeGameZoneSetInt("SetFanCooling", enabled ? 1 : 0);
            applied = true;
        }
        catch
        {
        }

        if (!applied)
            throw new InvalidOperationException("Không thể đặt chế độ Max Fan qua WMI (cần quyền Administrator).");
    }

    public static ThermalSensorSnapshot GetSensors()
    {
        int cpuTemp = -1, gpuTemp = -1, fan1 = -1, fan2 = -1;

        try
        {
            using var fan = GetFirstInstance(FanMethodClass);

            fan1 = TryFanMethodInt(fan, "Fan_GetCurrentFanSpeed", "FanID", 0, "CurrentFanSpeed");
            fan2 = TryFanMethodInt(fan, "Fan_GetCurrentFanSpeed", "FanID", 1, "CurrentFanSpeed");
            cpuTemp = TryFanMethodInt(fan, "Fan_GetCurrentSensorTemperature", "SensorID", 3, "CurrentSensorTemperature");
            gpuTemp = TryFanMethodInt(fan, "Fan_GetCurrentSensorTemperature", "SensorID", 4, "CurrentSensorTemperature");
        }
        catch
        {
        }

        try
        {
            using var gz = GetFirstInstance(GameZoneClass);
            if (fan1 < 0) fan1 = TryGzInt(gz, "GetFan1Speed");
            if (fan2 < 0) fan2 = TryGzInt(gz, "GetFan2Speed");
            if (cpuTemp <= 0) cpuTemp = TryGzInt(gz, "GetCPUTemp");
            if (gpuTemp <= 0) gpuTemp = TryGzInt(gz, "GetGPUTemp");
        }
        catch
        {
        }

        bool ok = cpuTemp > 0 || fan1 >= 0 || fan2 >= 0;
        return new ThermalSensorSnapshot(cpuTemp, gpuTemp, fan1, fan2, ok);
    }

    private static int TryFanMethodInt(ManagementObject obj, string method, string inName, int inVal, string outName)
    {
        try
        {
            using var inParams = obj.GetMethodParameters(method);
            inParams[inName] = inVal;
            using var outParams = obj.InvokeMethod(method, inParams, null);
            return outParams?[outName] is not null ? Convert.ToInt32(outParams[outName]) : -1;
        }
        catch
        {
            return -1;
        }
    }

    private static int TryGzInt(ManagementObject gz, string method)
    {
        try
        {
            using var outParams = gz.InvokeMethod(method, null, null);
            return outParams?["Data"] is not null ? Convert.ToInt32(outParams["Data"]) : -1;
        }
        catch
        {
            return -1;
        }
    }
}
