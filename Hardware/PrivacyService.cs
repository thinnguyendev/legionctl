using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LegionCtl.Hardware;

public readonly record struct MicrophoneStateInfo(bool Available, bool Enabled, int ActiveEndpoints);
public readonly record struct CameraStateInfo(bool HardwarePresent, bool SoftwareAllowed, bool DeviceEnabled);

public static class PrivacyService
{
    #region CoreAudio WASAPI COM (Microphone)

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out uint pcDevices);
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

    private const int EDataFlowCapture = 1;
    private const uint DeviceStateActive = 0x00000001;
    private const uint ClsCtxAll = 23;

    public static MicrophoneStateInfo GetMicrophoneState()
    {
        try
        {
            var clsid = ClsidMMDeviceEnumerator;
            var iid = IidIMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxAll, ref iid, out var obj) != 0 || obj is not IMMDeviceEnumerator enumerator)
                return new MicrophoneStateInfo(false, false, 0);

            try
            {
                if (enumerator.EnumAudioEndpoints(EDataFlowCapture, DeviceStateActive, out var collection) != 0 || collection is null)
                    return new MicrophoneStateInfo(false, false, 0);

                collection.GetCount(out uint count);
                if (count == 0)
                    return new MicrophoneStateInfo(false, false, 0);

                bool allMuted = true;
                var volIid = IidIAudioEndpointVolume;

                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out var dev) == 0 && dev is not null)
                    {
                        try
                        {
                            if (dev.Activate(ref volIid, ClsCtxAll, IntPtr.Zero, out var volObj) == 0 && volObj is IAudioEndpointVolume vol)
                            {
                                vol.GetMute(out bool muted);
                                if (!muted)
                                    allMuted = false;
                                Marshal.ReleaseComObject(vol);
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(dev);
                        }
                    }
                }

                Marshal.ReleaseComObject(collection);
                return new MicrophoneStateInfo(true, !allMuted, (int)count);
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch
        {
            return new MicrophoneStateInfo(false, false, 0);
        }
    }

    public static void SetMicrophoneEnabled(bool enabled)
    {
        var clsid = ClsidMMDeviceEnumerator;
        var iid = IidIMMDeviceEnumerator;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxAll, ref iid, out var obj);
        if (hr != 0 || obj is not IMMDeviceEnumerator enumerator)
            throw new InvalidOperationException("Không thể truy cập Windows CoreAudio.");

        try
        {
            if (enumerator.EnumAudioEndpoints(EDataFlowCapture, DeviceStateActive, out var collection) != 0 || collection is null)
                return;

            collection.GetCount(out uint count);
            var volIid = IidIAudioEndpointVolume;
            var ctx = Guid.Empty;
            bool mute = !enabled;

            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var dev) == 0 && dev is not null)
                {
                    try
                    {
                        if (dev.Activate(ref volIid, ClsCtxAll, IntPtr.Zero, out var volObj) == 0 && volObj is IAudioEndpointVolume vol)
                        {
                            vol.SetMute(mute, ref ctx);
                            Marshal.ReleaseComObject(vol);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(dev);
                    }
                }
            }

            Marshal.ReleaseComObject(collection);
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    #endregion

    #region Camera (E-Shutter USB Presence + Windows 11 ConsentStore + SetupAPI PnP)

    private static readonly Guid GuidDevClassCamera = new("CA3E7AB9-B4C3-4AE6-8251-579EF933890F");
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIF_PROPERTYCHANGE = 0x00000012;
    private const uint DICS_ENABLE = 0x00000001;
    private const uint DICS_DISABLE = 0x00000002;
    private const uint DICS_FLAG_GLOBAL = 0x00000001;

    private const string WebcamConsentSubKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_CLASSINSTALL_HEADER
    {
        public uint cbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_PROPCHANGE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiSetClassInstallParamsW(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        ref SP_PROPCHANGE_PARAMS classInstallParams,
        uint classInstallParamsSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(
        uint installFunction,
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(
        out uint pulStatus,
        out uint pulProblemNumber,
        uint dnDevInst,
        uint ulFlags);

    public static CameraStateInfo GetCameraState()
    {
        bool hwPresent = false;
        bool devEnabled = true;

        var guid = GuidDevClassCamera;
        IntPtr hDevInfo = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DIGCF_PRESENT);
        if (hDevInfo != IntPtr.Zero && hDevInfo != new IntPtr(-1))
        {
            try
            {
                var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (SetupDiEnumDeviceInfo(hDevInfo, 0, ref devData))
                {
                    hwPresent = true;
                    if (CM_Get_DevNode_Status(out _, out uint problem, devData.DevInst, 0) == 0)
                    {
                        // CM_PROB_DISABLED = 22
                        devEnabled = problem != 22;
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }
        }

        bool userAllow = true;
        bool machineAllow = true;

        try
        {
            using var cu = Registry.CurrentUser.OpenSubKey(WebcamConsentSubKey);
            var v = cu?.GetValue("Value")?.ToString();
            if (string.Equals(v, "Deny", StringComparison.OrdinalIgnoreCase))
                userAllow = false;
        }
        catch { }

        try
        {
            using var lm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam");
            var v = lm?.GetValue("Value")?.ToString();
            if (string.Equals(v, "Deny", StringComparison.OrdinalIgnoreCase))
                machineAllow = false;
        }
        catch { }

        bool swAllowed = userAllow && machineAllow && devEnabled;
        return new CameraStateInfo(hwPresent, swAllowed, devEnabled);
    }

    public static void SetCameraEnabled(bool enabled)
    {
        string val = enabled ? "Allow" : "Deny";

        using (var cu = Registry.CurrentUser.CreateSubKey(WebcamConsentSubKey))
        {
            cu?.SetValue("Value", val, RegistryValueKind.String);
        }

        if (ElevationHelper.IsAdministrator())
        {
            try
            {
                using var lm = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam");
                lm?.SetValue("Value", val, RegistryValueKind.String);
            }
            catch { }

            TrySetPresentCameraPnpEnabled(enabled);
        }
    }

    private static void TrySetPresentCameraPnpEnabled(bool enabled)
    {
        var guid = GuidDevClassCamera;
        IntPtr hDevInfo = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DIGCF_PRESENT);
        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
            return;

        try
        {
            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(hDevInfo, i, ref devData); i++)
            {
                var propParams = new SP_PROPCHANGE_PARAMS
                {
                    ClassInstallHeader = new SP_CLASSINSTALL_HEADER
                    {
                        cbSize = (uint)Marshal.SizeOf<SP_CLASSINSTALL_HEADER>(),
                        InstallFunction = DIF_PROPERTYCHANGE
                    },
                    StateChange = enabled ? DICS_ENABLE : DICS_DISABLE,
                    Scope = DICS_FLAG_GLOBAL,
                    HwProfile = 0
                };

                if (SetupDiSetClassInstallParamsW(hDevInfo, ref devData, ref propParams, (uint)Marshal.SizeOf<SP_PROPCHANGE_PARAMS>()))
                {
                    SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, hDevInfo, ref devData);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }
    }

    #endregion
}
