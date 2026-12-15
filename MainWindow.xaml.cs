using System.IO;
using System.Runtime.InteropServices;
using LegionCtl.Hardware;
using LegionCtl.Models;
using LegionCtl.ScreenCapture;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;
using Color = Windows.UI.Color;

namespace LegionCtl;

public enum ToastSeverity
{
    Success,
    Informational,
    Warning,
    Error
}

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly AppConfig _config;
    private readonly DispatcherQueueTimer _telemetryTimer;
    private readonly IntPtr _hwnd;
    private bool _suppressUiEvents;
    private bool _isRefreshing;
    private PowerMode _editingCurveMode = PowerMode.Balance;
    private int _dragPointIndex = -1;
    private int _lastLiveCpuTemp = -1;
    private CancellationTokenSource? _toastCts;
    private ScreenCaptureManager? _captureManager;
    private bool _coreAttached;
    private bool _uiLoadedOnce;
    private bool _startupHardwareApplied;
    private bool _forceExit;

    private NumberBox[] _tempBoxes = [];
    private Slider[] _rpmSliders = [];
    private TextBlock[] _rpmLabels = [];

    public MainWindow()
    {
        _config = AppConfig.Load();
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);

        // Native WinUI 3 Mica Backdrop + Tall Custom TitleBar
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBarDragRegion);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var tb = AppWindow.TitleBar;
            tb.PreferredHeightOption = TitleBarHeightOption.Tall;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        string icoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
            TitleBarAppIcon.Source = new BitmapImage(new Uri(icoPath));
        }

        ConfigureInitialWindowBounds();

        _tempBoxes = [PtTemp0, PtTemp1, PtTemp2, PtTemp3, PtTemp4];
        _rpmSliders = [PtRpm0, PtRpm1, PtRpm2, PtRpm3, PtRpm4];
        _rpmLabels = [PtRpmLabel0, PtRpmLabel1, PtRpmLabel2, PtRpmLabel3, PtRpmLabel4];

        // Guarantee continuous smooth scrolling even if a nested WinUI 3 C++ control marks wheel event Handled
        MainScrollViewer.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnMainScrollViewerWheelFallback),
            handledEventsToo: true);

        _telemetryTimer = DispatcherQueue.CreateTimer();
        _telemetryTimer.Interval = TimeSpan.FromSeconds(2.5);
        _telemetryTimer.Tick += async (_, _) => await RefreshTelemetryAsync(fullSync: false);

        AppWindow.Closing += OnAppWindowClosing;
        Closed += (_, _) =>
        {
            _telemetryTimer.Stop();
            _captureManager?.Dispose();
        };
    }

    private void OnMainScrollViewerWheelFallback(object sender, PointerRoutedEventArgs e)
    {
        if (!e.Handled || ReferenceEquals(e.OriginalSource, MainScrollViewer))
            return;

        int delta = e.GetCurrentPoint(MainScrollViewer).Properties.MouseWheelDelta;
        if (delta != 0 && MainScrollViewer.ScrollableHeight > 0)
        {
            double target = Math.Clamp(
                MainScrollViewer.VerticalOffset - delta * 0.9,
                0,
                MainScrollViewer.ScrollableHeight);
            MainScrollViewer.ChangeView(null, target, null, disableAnimation: false);
        }
    }

    private void ConfigureInitialWindowBounds()
    {
        double scale = Math.Max(1.0, GetDpiForWindow(_hwnd) / 96.0);
        IntPtr hMon = MonitorFromWindow(_hwnd, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 96)
        {
            scale = dpiX / 96.0;
        }

        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        int maxW = display is not null ? display.WorkArea.Width - 40 : 1920;
        int maxH = display is not null ? display.WorkArea.Height - 40 : 1080;

        int wPx = Math.Min(maxW, (int)Math.Round(900 * scale));
        int hPx = Math.Min(maxH, (int)Math.Round(820 * scale));
        AppWindow.Resize(new SizeInt32(wPx, hPx));

        if (display is not null)
        {
            var work = display.WorkArea;
            int x = work.X + Math.Max(0, (work.Width - wPx) / 2);
            int y = work.Y + Math.Max(0, (work.Height - hPx) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
    }

    public void InitializeAndActivate()
    {
        EnsureCoreServicesAttached();
        InitializeUiStateAsync();
        Activate();
    }

    public void StartInBackgroundTray()
    {
        EnsureCoreServicesAttached();
        _captureManager?.EnsureTrayIcon(true);
        if (_config.EnableScreenshotTool && _config.EnableScreenshotHotkey)
        {
            _captureManager?.SetHotkeyEnabled(true);
        }
        _ = TryRestoreSavedHardwareOnStartupAsync();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_forceExit && _config.MinimizeToTray && (_config.EnableScreenshotTool || StartupService.IsAutoStartEnabled()))
        {
            args.Cancel = true;
            _telemetryTimer.Stop();
            AppWindow.Hide();
            _captureManager?.EnsureTrayIcon(true);
        }
    }

    private void EnsureCoreServicesAttached()
    {
        if (_coreAttached)
            return;

        _coreAttached = true;
        _captureManager = new ScreenCaptureManager(
            this,
            _hwnd,
            (title, msg, isErr) => DispatcherQueue.TryEnqueue(() =>
            {
                if (AppWindow.IsVisible)
                    ShowToast(title, msg, isErr ? ToastSeverity.Error : ToastSeverity.Success);
            }),
            () => DispatcherQueue.TryEnqueue(RestoreFromTray),
            () => DispatcherQueue.TryEnqueue(() =>
            {
                _forceExit = true;
                Close();
            }));
        _captureManager.AttachToWindow();
    }

    private void RestoreFromTray()
    {
        if (!_uiLoadedOnce)
        {
            InitializeUiStateAsync();
        }

        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized)
        {
            p.Restore();
        }
        Activate();
        SetForegroundWindow(_hwnd);

        RefreshAutoStartUiState();
        if (!_telemetryTimer.IsRunning)
        {
            _ = RefreshTelemetryAsync(fullSync: false);
            _telemetryTimer.Start();
        }
    }

    private async void InitializeUiStateAsync()
    {
        _uiLoadedOnce = true;
        bool isAdmin = ElevationHelper.IsAdministrator();
        AdminBadge.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        ElevateBtn.Visibility = isAdmin ? Visibility.Collapsed : Visibility.Visible;

        _suppressUiEvents = true;
        ChkAutoApplyCurve.IsChecked = _config.AutoApplyFanCurveOnModeChange;
        ToggleScreenshotFeature.IsOn = _config.EnableScreenshotTool;
        ChkEnableSnapHotkey.IsChecked = _config.EnableScreenshotHotkey;
        ChkHideBeforeSnap.IsChecked = _config.HideWindowBeforeCapture;
        ChkMinimizeToTray.IsChecked = _config.MinimizeToTray;
        ChkStartMinimized.IsChecked = _config.StartMinimizedOnBoot;
        ChkRestoreOnStartup.IsChecked = _config.RestoreHardwareOnStartup;
        _suppressUiEvents = false;

        ApplyLanguageToUi();
        RefreshAutoStartUiState();
        ApplyScreenshotSettings(notifyConflict: false);
        LoadCurveIntoEditor(_editingCurveMode);
        MainScrollViewer.ChangeView(0, 0, null, true);
        await TryRestoreSavedHardwareOnStartupAsync();
        await RefreshTelemetryAsync(fullSync: true);
        MainScrollViewer.ChangeView(0, 0, null, true);
        _telemetryTimer.Start();

        if (!isAdmin)
        {
            ShowToast(
                Loc.T("Chế độ giới hạn quyền", "Limited Privilege Mode"),
                Loc.T(
                    "Nhấn 'Cấp quyền Admin' góc trên để mở khóa Power Mode, GPU OC và Quạt EC.",
                    "Click 'Run as Admin' at the top bar to unlock Power Mode, GPU OC, and EC Fan Control."),
                ToastSeverity.Warning);
        }
    }

    private async void LangSwitchBtn_Click(object sender, RoutedEventArgs e)
    {
        string next = Loc.IsVi ? "en" : "vi";
        Loc.SetLanguage(next);
        _config.Language = next;
        _config.Save();

        ApplyLanguageToUi();
        RefreshAutoStartUiState();
        ApplyScreenshotSettings(notifyConflict: false);
        await RefreshTelemetryAsync(fullSync: false);
    }

    private void ApplyLanguageToUi()
    {
        LangSwitchText.Text = Loc.IsVi ? "VI" : "EN";
        ElevateBtnText.Text = Loc.T("Cấp quyền Admin", "Run as Admin");
        ToolTipService.SetToolTip(RefreshHeaderBtn, Loc.T("Làm mới trạng thái phần cứng", "Refresh hardware status"));

        LblHeroCpuFans.Text = Loc.T("CPU & Quạt tản nhiệt", "CPU & Cooling Fans");
        LblHeroBattery.Text = Loc.T("Pin & Nguồn điện", "Battery & Power");

        SecPowerHeader.Text = Loc.T("Hiệu năng & Nguồn điện", "Performance & Power");
        LblPowerModeTitle.Text = Loc.T("Chế độ hiệu năng (Power Mode)", "Thermal & Power Mode");
        BtnPowerQuiet.Content = Loc.T("Im lặng", "Quiet");
        BtnPowerBalance.Content = Loc.T("Cân bằng", "Balance");
        BtnPowerPerf.Content = Loc.T("Hiệu năng", "Performance");

        LblBatteryModeTitle.Text = Loc.T("Chế độ sạc pin (Battery Mode)", "Battery Charge Mode");
        LblBatteryModeSub.Text = Loc.T(
            "Giới hạn sạc 55–60% khi cắm sạc liên tục để bảo vệ tuổi thọ pin",
            "Limit charge to 55–60% while plugged in to extend battery lifespan");
        BtnBattConservation.Content = Loc.T("Bảo vệ 60%", "Conservation");
        BtnBattNormal.Content = Loc.T("Thường", "Normal");
        BtnBattRapid.Content = Loc.T("Sạc nhanh", "Rapid");

        SecPrivacyHeader.Text = Loc.T("Phím chức năng & Quyền riêng tư", "Function Keys & Privacy");

        SecCaptureHeader.Text = Loc.T("Chụp màn hình & Chú thích nhanh", "Screen Capture & Annotation");
        LblScreenshotTitle.Text = Loc.T("Chụp màn hình nhanh (Ctrl + Shift + A)", "Quick Screen Capture (Ctrl + Shift + A)");
        TxtCapRegion.Text = Loc.T("Vùng / Cửa sổ", "Region / Window");
        TxtCapWindow.Text = Loc.T("Chụp cửa sổ", "Window Snip");
        TxtCapFull.Text = Loc.T("Toàn màn hình", "Full Screen");
        TxtCapDelay.Text = Loc.T("Hẹn giờ 3 giây", "3s Delay");
        ChkEnableSnapHotkey.Content = Loc.T("Phím tắt Ctrl + Shift + A", "Global Hotkey Ctrl + Shift + A");
        ChkHideBeforeSnap.Content = Loc.T("Ẩn cửa sổ khi bấm nút chụp", "Hide app window before capture");
        ChkMinimizeToTray.Content = Loc.T("Thu xuống khay hệ thống (Tray) khi đóng", "Minimize to System Tray on close");

        SecThermalGpuHeader.Text = Loc.T("Tản nhiệt EC & Ép xung GPU", "EC Fan Control & GPU Overclock");
        LblFanCardTitle.Text = Loc.T("Điều khiển quạt (Legion 5 15ACH6H · EC FE_D5)", "Fan Control (Legion 5 15ACH6H · EC FE_D5)");
        BtnFanAuto.Content = "BIOS Auto";
        BtnFanCurve.Content = Loc.T("Đường quạt EC", "EC Curve");
        BtnFanMax.Content = "Max Fan";
        BtnFanLock.Content = Loc.T("Khóa RPM", "Lock RPM");
        ToolTipService.SetToolTip(BtnFanLock, Loc.T("Giữ cố định tốc độ quạt hiện tại (EC 0xAB)", "Lock fans at current speed (EC 0xAB)"));

        TabCurveQuiet.Content = Loc.T("Im lặng", "Quiet");
        TabCurveBalance.Content = Loc.T("Cân bằng", "Balance");
        TabCurvePerf.Content = Loc.T("Hiệu năng", "Performance");
        ChkZeroRpmIdle.Content = Loc.T("Zero-RPM khi mát", "Zero-RPM at idle");
        ChkAutoApplyCurve.Content = Loc.T("Tự áp dụng khi đổi chế độ", "Auto-apply on mode switch");

        LblColPoint.Text = Loc.T("Mốc", "Point");
        LblColTemp.Text = Loc.T("Nhiệt độ (°C)", "Temp (°C)");
        LblColSpeed.Text = Loc.T("Tốc độ quạt", "Fan Speed");
        LblPt1.Text = Loc.T("Điểm 1", "Point 1");
        LblPt2.Text = Loc.T("Điểm 2", "Point 2");
        LblPt3.Text = Loc.T("Điểm 3", "Point 3");
        LblPt4.Text = Loc.T("Điểm 4", "Point 4");
        LblPt5.Text = Loc.T("Điểm 5", "Point 5");

        LblHysteresis.Text = Loc.T("Độ trễ:", "Hysteresis:");
        LblAccel.Text = Loc.T("Gia tốc:", "Accel:");
        BtnResetFanBios.Content = Loc.T("Khôi phục BIOS gốc", "Reset BIOS Default");
        TxtApplyFanEc.Text = Loc.T("Áp dụng xuống EC", "Apply to EC");

        LblGpuCoreTitle.Text = Loc.T("Xung nhân (Core Offset)", "Core Clock Offset");
        LblGpuCoreRange.Text = Loc.T("MHz (-500 đến +500)", "MHz (-500 to +500)");
        LblGpuMemTitle.Text = Loc.T("Xung bộ nhớ (Memory)", "Memory Clock Offset");
        LblGpuMemRange.Text = Loc.T("MHz (-1000 đến +3000)", "MHz (-1000 to +3000)");
        BtnResetGpuOc.Content = Loc.T("Reset mặc định (0 MHz)", "Reset Stock (0 MHz)");
        TxtApplyGpuOc.Text = Loc.T("Áp dụng GPU OC", "Apply GPU OC");

        SecStartupHeader.Text = Loc.T("Hệ thống & Khởi động", "System & Startup");
        LblAutoStartTitle.Text = Loc.T("Khởi động cùng Windows (Auto Start)", "Start with Windows (Auto Start)");
        ChkStartMinimized.Content = Loc.T("Khởi động thu gọn dưới khay hệ thống (System Tray)", "Start minimized to System Tray");
        ChkRestoreOnStartup.Content = Loc.T("Tự nạp lại GPU OC & đường quạt EC đã lưu khi mở máy", "Restore saved GPU OC & EC fan curve on logon");
    }

    private async Task TryRestoreSavedHardwareOnStartupAsync()
    {
        if (_startupHardwareApplied)
            return;

        _startupHardwareApplied = true;
        if (!_config.RestoreHardwareOnStartup || !ElevationHelper.IsAdministrator())
            return;

        await Task.Run(() =>
        {
            try
            {
                if (_config.SavedCoreOffsetMhz != 0 || _config.SavedMemoryOffsetMhz != 0)
                    GpuService.ApplyOverclock(_config.SavedCoreOffsetMhz, _config.SavedMemoryOffsetMhz);
            }
            catch { }

            try
            {
                if (_config.SavedCustomFanEnabled)
                {
                    var mode = WmiService.GetPowerMode();
                    FanControlService.ApplyCustomCurve(_config.GetProfileForMode(mode));
                }
            }
            catch { }
        });
    }

    private sealed record HardwareSnapshot(
        SystemPowerInfo PowerInfo,
        PowerMode? ActivePowerMode,
        BatteryChargeMode? BatteryMode,
        bool? FnLock,
        MicrophoneStateInfo Mic,
        CameraStateInfo Cam,
        GpuStatusInfo Gpu,
        ThermalSensorSnapshot Sensors);

    private async Task RefreshTelemetryAsync(bool fullSync)
    {
        if (_isRefreshing)
            return;

        _isRefreshing = true;
        try
        {
            var snap = await Task.Run(() =>
            {
                var pwr = ElevationHelper.GetSystemPowerInfo();
                PowerMode? pm = null;
                try { pm = WmiService.GetPowerMode(); } catch { }

                BatteryChargeMode? bm = null;
                try { bm = EnergyDriver.GetBatteryMode(); } catch { }

                bool? fn = null;
                try { fn = EnergyDriver.GetFnLock(); } catch { }

                var mic = PrivacyService.GetMicrophoneState();
                var cam = PrivacyService.GetCameraState();
                var gpu = GpuService.GetStatus();
                var sensors = FanControlService.GetSensors();

                return new HardwareSnapshot(pwr, pm, bm, fn, mic, cam, gpu, sensors);
            });

            ApplySnapshotToUi(snap, fullSync);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ApplySnapshotToUi(HardwareSnapshot snap, bool fullSync)
    {
        _suppressUiEvents = true;
        try
        {
            int cpuTemp = snap.Sensors.CpuTempC;
            _lastLiveCpuTemp = cpuTemp;
            HeroCpuTempText.Text = cpuTemp > 0
                ? $"CPU {cpuTemp}°C"
                : (ElevationHelper.IsAdministrator() ? "CPU --°C" : Loc.T("Cần Admin", "Admin Required"));
            HeroFanRpmText.Text = snap.Sensors.Fan1Rpm >= 0
                ? Loc.T($"Quạt: {snap.Sensors.Fan1Rpm} / {snap.Sensors.Fan2Rpm} RPM", $"Fans: {snap.Sensors.Fan1Rpm} / {snap.Sensors.Fan2Rpm} RPM")
                : Loc.T("Quạt: Cần quyền Admin để đọc", "Fans: Requires Admin");

            if (snap.Gpu.Available)
            {
                HeroGpuMainText.Text = $"{snap.Gpu.TemperatureC}°C · {snap.Gpu.UsagePercent}%";
                HeroGpuClocksText.Text = $"Core {snap.Gpu.CoreClockMhz} MHz · Mem {snap.Gpu.MemoryClockMhz} MHz";
                GpuHeaderTitle.Text = Loc.T($"Ép xung GPU ({snap.Gpu.Name})", $"GPU Overclock ({snap.Gpu.Name})");
                GpuHeaderSubText.Text = Loc.T(
                    $"Đang áp dụng: Core {snap.Gpu.CoreOffsetMhz:+0;-0;0} MHz · Memory {snap.Gpu.MemoryOffsetMhz:+0;-0;0} MHz",
                    $"Active offsets: Core {snap.Gpu.CoreOffsetMhz:+0;-0;0} MHz · Memory {snap.Gpu.MemoryOffsetMhz:+0;-0;0} MHz");

                if (fullSync)
                {
                    SliderGpuCore.Minimum = snap.Gpu.MinCoreOffsetMhz;
                    SliderGpuCore.Maximum = snap.Gpu.MaxCoreOffsetMhz;
                    NumGpuCore.Minimum = snap.Gpu.MinCoreOffsetMhz;
                    NumGpuCore.Maximum = snap.Gpu.MaxCoreOffsetMhz;

                    SliderGpuMem.Minimum = snap.Gpu.MinMemOffsetMhz;
                    SliderGpuMem.Maximum = snap.Gpu.MaxMemOffsetMhz;
                    NumGpuMem.Minimum = snap.Gpu.MinMemOffsetMhz;
                    NumGpuMem.Maximum = snap.Gpu.MaxMemOffsetMhz;

                    SliderGpuCore.Value = snap.Gpu.CoreOffsetMhz;
                    NumGpuCore.Value = snap.Gpu.CoreOffsetMhz;
                    SliderGpuMem.Value = snap.Gpu.MemoryOffsetMhz;
                    NumGpuMem.Value = snap.Gpu.MemoryOffsetMhz;
                }
            }
            else
            {
                HeroGpuMainText.Text = Loc.T("Đang ngủ (dGPU)", "Sleeping (dGPU)");
                HeroGpuClocksText.Text = Loc.T("Hybrid Mode tiết kiệm điện", "Hybrid power-saving mode");
            }

            string acLabel = snap.PowerInfo.AcOnline
                ? (snap.PowerInfo.IsCharging ? Loc.T("Đang sạc AC", "Charging (AC)") : Loc.T("Đã cắm sạc AC", "AC Connected"))
                : Loc.T("Đang dùng Pin", "On Battery");
            HeroBatteryMainText.Text = $"{snap.PowerInfo.BatteryPercent}% · {acLabel}";

            if (snap.BatteryMode.HasValue)
            {
                HeroBatterySubText.Text = snap.BatteryMode.Value switch
                {
                    BatteryChargeMode.Conservation => Loc.T("Bảo vệ pin (giữ 55–60%)", "Conservation (55–60% limit)"),
                    BatteryChargeMode.Rapid => Loc.T("Sạc nhanh (Rapid Charge)", "Rapid Charge"),
                    _ => Loc.T("Sạc thường (100%)", "Normal Charge (100%)")
                };
                HighlightBatteryMode(snap.BatteryMode.Value);
            }

            if (snap.ActivePowerMode.HasValue)
            {
                HighlightPowerMode(snap.ActivePowerMode.Value);
                PowerModeSubText.Text = snap.ActivePowerMode.Value switch
                {
                    PowerMode.Quiet => Loc.T(
                        "Đang chạy: Im lặng (Blue LED) — Giảm nhiệt và tiếng ồn quạt",
                        "Active: Quiet (Blue LED) — Lower power limits & low fan noise"),
                    PowerMode.Performance => Loc.T(
                        "Đang chạy: Hiệu năng cao (Red LED) — Mở tối đa TGP/TDP",
                        "Active: Performance (Red LED) — Maximum sustained CPU/GPU power"),
                    PowerMode.Custom => Loc.T("Đang chạy: Tùy chỉnh (Custom Mode)", "Active: Custom Mode"),
                    _ => Loc.T(
                        "Đang chạy: Cân bằng (White LED) — Tự động điều phối theo tải",
                        "Active: Balance (White LED) — Dynamic performance scaling")
                };

                if (fullSync)
                {
                    _editingCurveMode = snap.ActivePowerMode.Value is PowerMode.Quiet or PowerMode.Performance
                        ? snap.ActivePowerMode.Value
                        : PowerMode.Balance;
                    LoadCurveIntoEditor(_editingCurveMode);
                }
            }
            else if (!ElevationHelper.IsAdministrator())
            {
                PowerModeSubText.Text = Loc.T(
                    "Cần quyền Administrator để đọc/đổi chế độ WMI LENOVO_GAMEZONE_DATA",
                    "Requires Administrator privileges to access LENOVO_GAMEZONE_DATA WMI");
            }

            if (snap.FnLock.HasValue)
            {
                ToggleFnLock.IsOn = snap.FnLock.Value;
                FnLockStatusText.Text = snap.FnLock.Value
                    ? Loc.T("Đang bật · F1–F12 trực tiếp", "Enabled · Direct F1–F12 keys")
                    : Loc.T("Đang tắt · Phím media mặc định", "Disabled · Default media hotkeys");
            }

            ToggleMic.IsEnabled = snap.Mic.Available;
            ToggleMic.IsOn = snap.Mic.Available && snap.Mic.Enabled;
            MicIconGlyph.Glyph = (!snap.Mic.Available || !snap.Mic.Enabled) ? "\uF781" : "\uE720";
            MicStatusText.Text = !snap.Mic.Available
                ? Loc.T("Không tìm thấy thiết bị thu", "No capture endpoint found")
                : (snap.Mic.Enabled
                    ? Loc.T($"Đang bật ({snap.Mic.ActiveEndpoints} thiết bị)", $"Active ({snap.Mic.ActiveEndpoints} endpoints)")
                    : Loc.T("Đã tắt tiếng (Muted)", "Muted"));

            ToggleCamera.IsOn = snap.Cam.SoftwareAllowed;
            CamIconGlyph.Glyph = (snap.Cam.HardwarePresent && snap.Cam.SoftwareAllowed) ? "\uE714" : "\uE960";
            CamStatusText.Text = !snap.Cam.HardwarePresent
                ? (snap.Cam.SoftwareAllowed
                    ? Loc.T("Công tắc E-Shutter cạnh máy: TẮT", "Side E-Shutter switch: OFF")
                    : Loc.T("Đã chặn · E-Shutter vật lý: TẮT", "Blocked · Side E-Shutter: OFF"))
                : (snap.Cam.SoftwareAllowed
                    ? Loc.T("Sẵn sàng hoạt động", "Ready")
                    : Loc.T("Đã chặn quyền truy cập Camera", "Camera access blocked"));

            HighlightFanMode(FanControlService.CurrentMode);
            string fanRpmSummary = snap.Sensors.Fan1Rpm >= 0 ? $" · {snap.Sensors.Fan1Rpm}/{snap.Sensors.Fan2Rpm} RPM" : "";
            FanHeaderSubText.Text = FanControlService.CurrentMode switch
            {
                FanOperatingMode.CustomCurve => Loc.T($"Đang khóa đường quạt EC tùy chỉnh{fanRpmSummary}", $"Custom EC fan curve locked{fanRpmSummary}"),
                FanOperatingMode.MaxSpeed => Loc.T($"Đang chạy tốc độ tối đa (Turbo / Dust Clean){fanRpmSummary}", $"Running full speed (Turbo / Dust Clean){fanRpmSummary}"),
                FanOperatingMode.FanLock => Loc.T($"Đang khóa cố định tốc độ quạt hiện tại{fanRpmSummary}", $"Current fan speed locked{fanRpmSummary}"),
                _ => Loc.T($"Tự động theo BIOS Lenovo{fanRpmSummary}", $"Automatic Lenovo BIOS curve{fanRpmSummary}")
            };

            DrawFanCurve();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private static void SetPillActive(Button btn, bool active)
    {
        var key = active ? "AccentButtonStyle" : "DefaultButtonStyle";
        if (Application.Current.Resources.TryGetValue(key, out var styleObj) && styleObj is Style s)
            btn.Style = s;
    }

    private void HighlightPowerMode(PowerMode mode)
    {
        SetPillActive(BtnPowerQuiet, mode == PowerMode.Quiet);
        SetPillActive(BtnPowerBalance, mode == PowerMode.Balance);
        SetPillActive(BtnPowerPerf, mode is PowerMode.Performance or PowerMode.Custom);
    }

    private void HighlightBatteryMode(BatteryChargeMode mode)
    {
        SetPillActive(BtnBattConservation, mode == BatteryChargeMode.Conservation);
        SetPillActive(BtnBattNormal, mode == BatteryChargeMode.Normal);
        SetPillActive(BtnBattRapid, mode == BatteryChargeMode.Rapid);
    }

    private void HighlightFanMode(FanOperatingMode mode)
    {
        SetPillActive(BtnFanAuto, mode == FanOperatingMode.BiosAuto);
        SetPillActive(BtnFanCurve, mode == FanOperatingMode.CustomCurve);
        SetPillActive(BtnFanMax, mode == FanOperatingMode.MaxSpeed);
        SetPillActive(BtnFanLock, mode == FanOperatingMode.FanLock);
    }

    private void HighlightCurveTab(PowerMode mode)
    {
        SetPillActive(TabCurveQuiet, mode == PowerMode.Quiet);
        SetPillActive(TabCurveBalance, mode == PowerMode.Balance);
        SetPillActive(TabCurvePerf, mode == PowerMode.Performance);
    }

    #region Smooth WinUI 3 Floating Toast

    private async void ShowToast(string title, string message, ToastSeverity severity = ToastSeverity.Success)
    {
        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;

        var (glyph, fg, bg, holdMs) = severity switch
        {
            ToastSeverity.Error => ("\uEA39", Color.FromArgb(255, 255, 153, 164), Color.FromArgb(46, 255, 153, 164), 4200),
            ToastSeverity.Warning => ("\uE7BA", Color.FromArgb(255, 252, 225, 0), Color.FromArgb(38, 252, 225, 0), 3800),
            ToastSeverity.Informational => ("\uE946", Color.FromArgb(255, 96, 205, 255), Color.FromArgb(38, 96, 205, 255), 3200),
            _ => ("\uE73E", Color.FromArgb(255, 76, 195, 138), Color.FromArgb(38, 76, 195, 138), 2500)
        };

        ToastTitleText.Text = title;
        ToastMessageText.Text = message;
        ToastIconGlyph.Glyph = glyph;
        ToastIconGlyph.Foreground = new SolidColorBrush(fg);
        ToastIconBadge.Background = new SolidColorBrush(bg);

        FloatingToastBorder.Opacity = 0;
        ToastTranslate.Y = 14;
        FloatingToastBorder.Visibility = Visibility.Visible;

        try
        {
            for (int step = 1; step <= 8; step++)
            {
                double t = step / 8.0;
                double ease = 1.0 - Math.Pow(1.0 - t, 3);
                FloatingToastBorder.Opacity = ease;
                ToastTranslate.Y = 14 * (1.0 - ease);
                await Task.Delay(18, cts.Token);
            }

            await Task.Delay(holdMs, cts.Token);
            await HideToastAnimatedAsync(cts.Token);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async Task HideToastAnimatedAsync(CancellationToken token)
    {
        double startOp = FloatingToastBorder.Opacity;
        for (int step = 1; step <= 8; step++)
        {
            double t = step / 8.0;
            FloatingToastBorder.Opacity = startOp * (1.0 - t);
            ToastTranslate.Y = 10 * t;
            await Task.Delay(18, token);
        }
        if (!token.IsCancellationRequested)
            FloatingToastBorder.Visibility = Visibility.Collapsed;
    }

    private async void DismissToastBtn_Click(object sender, RoutedEventArgs e)
    {
        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        try { await HideToastAnimatedAsync(cts.Token); }
        catch (TaskCanceledException) { }
    }

    #endregion

    #region Header & Power / Battery Modes

    private void ElevateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ElevationHelper.TryRestartAsAdministrator("--elevated"))
        {
            _forceExit = true;
            Close();
        }
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshTelemetryAsync(fullSync: true);
    }

    private async void PowerModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not Button btn || btn.Tag is not string tag)
            return;

        var target = tag switch
        {
            "Quiet" => PowerMode.Quiet,
            "Performance" => PowerMode.Performance,
            _ => PowerMode.Balance
        };

        try
        {
            await Task.Run(() =>
            {
                WmiService.SetPowerMode(target);
                if (_config.AutoApplyFanCurveOnModeChange)
                {
                    Thread.Sleep(450);
                    FanControlService.ApplyCustomCurve(_config.GetProfileForMode(target));
                }
            });

            _editingCurveMode = target;
            LoadCurveIntoEditor(target);
            ShowToast(
                Loc.T("Đã chuyển chế độ hiệu năng", "Power Mode Switched"),
                Loc.T($"Chế độ hiện tại: {btn.Content}", $"Current mode: {btn.Content}"));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Không thể đổi chế độ hiệu năng", "Power Mode Error"), ex.Message, ToastSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    private async void BatteryModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not Button btn || btn.Tag is not string tag)
            return;

        var target = tag switch
        {
            "Conservation" => BatteryChargeMode.Conservation,
            "Rapid" => BatteryChargeMode.Rapid,
            _ => BatteryChargeMode.Normal
        };

        try
        {
            await Task.Run(() => EnergyDriver.SetBatteryMode(target));
            ShowToast(
                Loc.T("Đã cập nhật chế độ sạc pin", "Battery Mode Updated"),
                Loc.T($"Chế độ sạc: {btn.Content}", $"Charge mode: {btn.Content}"));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Lỗi chế độ pin", "Battery Mode Error"), ex.Message, ToastSeverity.Error);
        }
    }

    #endregion

    #region Quick Toggles (FnLock, Mic, Camera)

    private async void ToggleFnLock_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool target = ToggleFnLock.IsOn;
        try
        {
            await Task.Run(() => EnergyDriver.SetFnLock(target));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi FnLock", ex.Message, ToastSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    private async void ToggleMic_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool target = ToggleMic.IsOn;
        try
        {
            await Task.Run(() => PrivacyService.SetMicrophoneEnabled(target));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi Microphone", ex.Message, ToastSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    private async void ToggleCamera_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool target = ToggleCamera.IsOn;
        try
        {
            await Task.Run(() => PrivacyService.SetCameraEnabled(target));
            var cam = PrivacyService.GetCameraState();
            if (target && !cam.HardwarePresent)
            {
                ShowToast(
                    Loc.T("Đã bật quyền Camera trên Windows", "Windows Camera Access Allowed"),
                    Loc.T(
                        "Công tắc E-Shutter vật lý cạnh phải laptop đang gạt TẮT. Hãy gạt sang BẬT để kết nối phần cứng Camera.",
                        "The physical E-Shutter switch on the right side is OFF. Slide it ON to power the camera."),
                    ToastSeverity.Informational);
            }
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi Camera", ex.Message, ToastSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    #endregion

    #region Fan Curve & EC Control

    private void LoadCurveIntoEditor(PowerMode mode)
    {
        _suppressUiEvents = true;
        try
        {
            HighlightCurveTab(mode);
            var profile = _config.GetProfileForMode(mode);
            ChkZeroRpmIdle.IsChecked = profile.ZeroRpmIdle;
            NumHysteresis.Value = profile.Hysteresis;
            NumAccel.Value = profile.Acceleration;

            for (int i = 0; i < 5 && i < profile.Points.Count; i++)
            {
                _tempBoxes[i].Value = profile.Points[i].TempC;
                _rpmSliders[i].Value = profile.Points[i].Rpm;
                _rpmLabels[i].Text = $"{profile.Points[i].Rpm}";
            }

            DrawFanCurve();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void SyncEditorToProfile()
    {
        var profile = _config.GetProfileForMode(_editingCurveMode);
        profile.ZeroRpmIdle = ChkZeroRpmIdle.IsChecked == true;
        profile.Hysteresis = double.IsNaN(NumHysteresis.Value) ? 5 : (int)Math.Round(NumHysteresis.Value);
        profile.Acceleration = double.IsNaN(NumAccel.Value) ? 2 : (int)Math.Round(NumAccel.Value);

        for (int i = 0; i < 5; i++)
        {
            int minT = i == 0 ? 35 : profile.Points[i - 1].TempC + 2;
            int rawT = double.IsNaN(_tempBoxes[i].Value) ? (45 + i * 10) : (int)Math.Round(_tempBoxes[i].Value);
            int clampedT = Math.Clamp(rawT, minT, 96 + i);

            int minR = i == 0 ? (profile.ZeroRpmIdle ? 0 : 1400) : Math.Max(1400, profile.Points[i - 1].Rpm);
            int rawR = ((int)Math.Round(_rpmSliders[i].Value / 100.0)) * 100;
            if (rawR > 0 && rawR < 1400) rawR = 1400;
            int clampedR = Math.Clamp(rawR, minR, 4500);

            profile.Points[i].TempC = clampedT;
            profile.Points[i].Rpm = clampedR;
            _rpmLabels[i].Text = $"{clampedR}";
        }
    }

    private void CurveProfileTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
            return;

        _editingCurveMode = tag switch
        {
            "Quiet" => PowerMode.Quiet,
            "Performance" => PowerMode.Performance,
            _ => PowerMode.Balance
        };
        LoadCurveIntoEditor(_editingCurveMode);
    }

    private void CurvePointInput_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || _tempBoxes.Length == 0) return;
        SyncEditorToProfile();
        _config.Save();
        DrawFanCurve();
    }

    private void CurvePointSlider_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || _rpmSliders.Length == 0) return;
        SyncEditorToProfile();
        _config.Save();
        DrawFanCurve();
    }

    private void FanCurveOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _tempBoxes.Length == 0) return;
        SyncEditorToProfile();
        _config.Save();
        DrawFanCurve();
    }

    private void HysteresisOrAccel_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || _tempBoxes.Length == 0) return;
        SyncEditorToProfile();
        _config.Save();
    }

    private void AutoApplyCurve_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.AutoApplyFanCurveOnModeChange = ChkAutoApplyCurve.IsChecked == true;
        _config.Save();
    }

    private async void FanQuickMode_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not Button btn || btn.Tag is not string tag)
            return;

        try
        {
            switch (tag)
            {
                case "BiosAuto":
                    await Task.Run(FanControlService.ResetToBiosDefault);
                    _config.SavedCustomFanEnabled = false;
                    _config.Save();
                    ShowToast(
                        Loc.T("Quạt tự động BIOS", "BIOS Auto Fan"),
                        Loc.T("Đã trả điều khiển quạt về mặc định firmware Lenovo.", "Restored factory Lenovo BIOS fan curve."));
                    break;
                case "CustomCurve":
                    SyncEditorToProfile();
                    _config.SavedCustomFanEnabled = true;
                    _config.Save();
                    var prof = _config.GetProfileForMode(_editingCurveMode);
                    await Task.Run(() => FanControlService.ApplyCustomCurve(prof));
                    ShowToast(
                        Loc.T("Đã ghi đường quạt EC", "EC Fan Curve Applied"),
                        Loc.T($"Đã khóa đường quạt tùy chỉnh ({_editingCurveMode}) xuống EC FE_D5.", $"Locked custom {_editingCurveMode} fan curve onto EC FE_D5."));
                    break;
                case "MaxSpeed":
                    bool turnOnMax = FanControlService.CurrentMode != FanOperatingMode.MaxSpeed;
                    await Task.Run(() => FanControlService.SetMaxSpeedMode(turnOnMax));
                    ShowToast(
                        Loc.T("Chế độ Max Fan", "Max Fan Mode"),
                        turnOnMax ? Loc.T("Quạt đang tăng tốc tối đa.", "Fans ramping to maximum speed.") : Loc.T("Đã tắt Max Fan.", "Max Fan disabled."));
                    break;
                case "FanLock":
                    bool turnOnLock = FanControlService.CurrentMode != FanOperatingMode.FanLock;
                    await Task.Run(() => FanControlService.SetFanLockMode(turnOnLock));
                    ShowToast(
                        Loc.T("Khóa tốc độ quạt", "Fan Speed Lock"),
                        turnOnLock ? Loc.T("Đã giữ cố định tốc độ quạt hiện tại.", "Locked current fan RPM.") : Loc.T("Đã mở khóa tốc độ quạt.", "Unlocked fan RPM."));
                    break;
            }

            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Lỗi điều khiển quạt", "Fan Control Error"), ex.Message, ToastSeverity.Error);
        }
    }

    private async void ApplyFanCurveBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SyncEditorToProfile();
            _config.SavedCustomFanEnabled = true;
            _config.Save();
            var prof = _config.GetProfileForMode(_editingCurveMode);
            await Task.Run(() => FanControlService.ApplyCustomCurve(prof));
            ShowToast(
                Loc.T("Đã áp dụng đường quạt EC", "EC Fan Curve Applied"),
                Loc.T($"Đường quạt {_editingCurveMode} đã được nạp và khóa trực tiếp trên EC.", $"Loaded & locked {_editingCurveMode} fan curve directly onto EC."));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Không thể ghi đường quạt EC", "EC Write Error"), ex.Message, ToastSeverity.Error);
        }
    }

    private async void ResetFanBiosBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(FanControlService.ResetToBiosDefault);
            _config.SavedCustomFanEnabled = false;
            _config.Save();
            ShowToast(
                Loc.T("Đã khôi phục mặc định", "BIOS Default Restored"),
                Loc.T("Quạt đã trở về bảng điều khiển gốc của BIOS.", "Fans restored to stock Lenovo BIOS table."));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Lỗi khôi phục BIOS", "Restore Error"), ex.Message, ToastSeverity.Error);
        }
    }

    #endregion

    #region Interactive WinUI 3 Fan Curve Canvas

    private const double PadLeft = 36;
    private const double PadRight = 14;
    private const double PadTop = 14;
    private const double PadBottom = 24;
    private const double MinGraphTemp = 30;
    private const double MaxGraphTemp = 100;
    private const double MaxGraphRpm = 4600;

    private void FanCurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawFanCurve();

    private static Point DataToCanvas(double tempC, double rpm, double w, double h)
    {
        double plotW = Math.Max(10, w - PadLeft - PadRight);
        double plotH = Math.Max(10, h - PadTop - PadBottom);
        double x = PadLeft + ((tempC - MinGraphTemp) / (MaxGraphTemp - MinGraphTemp)) * plotW;
        double y = PadTop + (1.0 - (rpm / MaxGraphRpm)) * plotH;
        return new Point(x, y);
    }

    private static (int TempC, int Rpm) CanvasToData(Point pt, double w, double h)
    {
        double plotW = Math.Max(10, w - PadLeft - PadRight);
        double plotH = Math.Max(10, h - PadTop - PadBottom);
        double tNorm = Math.Clamp((pt.X - PadLeft) / plotW, 0, 1);
        double rNorm = Math.Clamp(1.0 - (pt.Y - PadTop) / plotH, 0, 1);
        int temp = (int)Math.Round(MinGraphTemp + tNorm * (MaxGraphTemp - MinGraphTemp));
        int rpm = ((int)Math.Round((rNorm * 4500) / 100.0)) * 100;
        return (temp, rpm);
    }

    private void DrawFanCurve()
    {
        if (FanCurveCanvas is null || FanCurveCanvas.ActualWidth < 50 || FanCurveCanvas.ActualHeight < 50)
            return;

        double w = FanCurveCanvas.ActualWidth;
        double h = FanCurveCanvas.ActualHeight;
        FanCurveCanvas.Children.Clear();

        var gridBrush = new SolidColorBrush(Color.FromArgb(36, 150, 150, 160));
        var labelBrush = new SolidColorBrush(Color.FromArgb(175, 165, 170, 180));
        var accentCol = Color.FromArgb(255, 96, 205, 255);
        var accentBrush = new SolidColorBrush(accentCol);

        foreach (int rpm in new[] { 0, 1500, 3000, 4500 })
        {
            var p1 = DataToCanvas(MinGraphTemp, rpm, w, h);
            var p2 = DataToCanvas(MaxGraphTemp, rpm, w, h);
            FanCurveCanvas.Children.Add(new Line { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = gridBrush, StrokeThickness = 1 });

            var lbl = new TextBlock
            {
                Text = rpm == 0 ? "0" : $"{rpm / 1000.0:0.#}k",
                FontSize = 10,
                Foreground = labelBrush
            };
            Canvas.SetLeft(lbl, 6);
            Canvas.SetTop(lbl, p1.Y - 7);
            FanCurveCanvas.Children.Add(lbl);
        }

        foreach (int t in new[] { 40, 60, 80, 95 })
        {
            var p1 = DataToCanvas(t, 0, w, h);
            var p2 = DataToCanvas(t, MaxGraphRpm, w, h);
            FanCurveCanvas.Children.Add(new Line { X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y, Stroke = gridBrush, StrokeThickness = 1 });

            var lbl = new TextBlock { Text = $"{t}°", FontSize = 10, Foreground = labelBrush };
            Canvas.SetLeft(lbl, p1.X - 9);
            Canvas.SetTop(lbl, h - 18);
            FanCurveCanvas.Children.Add(lbl);
        }

        if (_lastLiveCpuTemp >= 30 && _lastLiveCpuTemp <= 100)
        {
            var cTop = DataToCanvas(_lastLiveCpuTemp, MaxGraphRpm, w, h);
            var cBot = DataToCanvas(_lastLiveCpuTemp, 0, w, h);
            var dashLine = new Line
            {
                X1 = cTop.X, Y1 = cTop.Y, X2 = cBot.X, Y2 = cBot.Y,
                Stroke = new SolidColorBrush(Color.FromArgb(170, 255, 165, 60)),
                StrokeThickness = 1.5,
                StrokeDashArray = [3, 3]
            };
            FanCurveCanvas.Children.Add(dashLine);
        }

        var profile = _config.GetProfileForMode(_editingCurveMode);
        if (profile.Points.Count < 5)
            return;

        var polyPoints = new PointCollection();
        double idleRpm = profile.ZeroRpmIdle ? 0 : Math.Max(1400, profile.Points[0].Rpm);
        polyPoints.Add(DataToCanvas(MinGraphTemp, idleRpm, w, h));
        if (profile.ZeroRpmIdle)
            polyPoints.Add(DataToCanvas(Math.Max(MinGraphTemp, profile.Points[0].TempC - 1), 0, w, h));

        for (int i = 0; i < 5; i++)
            polyPoints.Add(DataToCanvas(profile.Points[i].TempC, profile.Points[i].Rpm, w, h));

        polyPoints.Add(DataToCanvas(MaxGraphTemp, Math.Max(profile.Points[4].Rpm, 4200), w, h));

        var areaPoints = new PointCollection();
        foreach (var p in polyPoints) areaPoints.Add(p);
        areaPoints.Add(DataToCanvas(MaxGraphTemp, 0, w, h));
        areaPoints.Add(DataToCanvas(MinGraphTemp, 0, w, h));

        var fillGrad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        fillGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(65, accentCol.R, accentCol.G, accentCol.B), Offset = 0 });
        fillGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(5, accentCol.R, accentCol.G, accentCol.B), Offset = 1 });

        FanCurveCanvas.Children.Add(new Polygon { Points = areaPoints, Fill = fillGrad });
        FanCurveCanvas.Children.Add(new Polyline
        {
            Points = polyPoints,
            Stroke = accentBrush,
            StrokeThickness = 2.2,
            StrokeLineJoin = PenLineJoin.Round
        });

        for (int i = 0; i < 5; i++)
        {
            var pt = DataToCanvas(profile.Points[i].TempC, profile.Points[i].Rpm, w, h);
            var dot = new Ellipse
            {
                Width = 11,
                Height = 11,
                Fill = accentBrush,
                Stroke = new SolidColorBrush(Colors.White),
                StrokeThickness = 2
            };
            ToolTipService.SetToolTip(dot, Loc.T(
                $"Điểm {i + 1}: {profile.Points[i].TempC}°C → {profile.Points[i].Rpm} RPM",
                $"Point {i + 1}: {profile.Points[i].TempC}°C → {profile.Points[i].Rpm} RPM"));
            Canvas.SetLeft(dot, pt.X - 5.5);
            Canvas.SetTop(dot, pt.Y - 5.5);
            FanCurveCanvas.Children.Add(dot);
        }
    }

    private void FanCurveCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(FanCurveCanvas).Position;
        var profile = _config.GetProfileForMode(_editingCurveMode);
        double w = FanCurveCanvas.ActualWidth;
        double h = FanCurveCanvas.ActualHeight;

        for (int i = 0; i < profile.Points.Count; i++)
        {
            var pt = DataToCanvas(profile.Points[i].TempC, profile.Points[i].Rpm, w, h);
            double dist = Math.Sqrt(Math.Pow(pt.X - pos.X, 2) + Math.Pow(pt.Y - pos.Y, 2));
            if (dist <= 14)
            {
                _dragPointIndex = i;
                FanCurveCanvas.CapturePointer(e.Pointer);
                break;
            }
        }
    }

    private void FanCurveCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointIndex < 0)
            return;

        var ptProp = e.GetCurrentPoint(FanCurveCanvas);
        if (!ptProp.Properties.IsLeftButtonPressed)
            return;

        var (temp, rpm) = CanvasToData(ptProp.Position, FanCurveCanvas.ActualWidth, FanCurveCanvas.ActualHeight);

        _suppressUiEvents = true;
        _tempBoxes[_dragPointIndex].Value = temp;
        _rpmSliders[_dragPointIndex].Value = rpm;
        _suppressUiEvents = false;

        SyncEditorToProfile();
        LoadCurveIntoEditor(_editingCurveMode);
    }

    private void FanCurveCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointIndex >= 0)
        {
            _dragPointIndex = -1;
            FanCurveCanvas.ReleasePointerCapture(e.Pointer);
            _config.Save();
        }
    }

    #endregion

    #region GPU Overclock Controls

    private void SliderGpuCore_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || NumGpuCore is null) return;
        _suppressUiEvents = true;
        NumGpuCore.Value = Math.Round(SliderGpuCore.Value);
        _suppressUiEvents = false;
    }

    private void NumGpuCore_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || SliderGpuCore is null) return;
        _suppressUiEvents = true;
        SliderGpuCore.Value = double.IsNaN(NumGpuCore.Value) ? 0 : NumGpuCore.Value;
        _suppressUiEvents = false;
    }

    private void SliderGpuMem_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents || NumGpuMem is null) return;
        _suppressUiEvents = true;
        NumGpuMem.Value = Math.Round(SliderGpuMem.Value);
        _suppressUiEvents = false;
    }

    private void NumGpuMem_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || SliderGpuMem is null) return;
        _suppressUiEvents = true;
        SliderGpuMem.Value = double.IsNaN(NumGpuMem.Value) ? 0 : NumGpuMem.Value;
        _suppressUiEvents = false;
    }

    private async void ApplyGpuOcBtn_Click(object sender, RoutedEventArgs e)
    {
        int core = double.IsNaN(NumGpuCore.Value) ? 0 : (int)Math.Round(NumGpuCore.Value);
        int mem = double.IsNaN(NumGpuMem.Value) ? 0 : (int)Math.Round(NumGpuMem.Value);

        try
        {
            await Task.Run(() => GpuService.ApplyOverclock(core, mem));
            _config.SavedCoreOffsetMhz = core;
            _config.SavedMemoryOffsetMhz = mem;
            _config.Save();
            ShowToast(
                Loc.T("Đã áp dụng GPU Overclock", "GPU Overclock Applied"),
                $"Core {core:+0;-0;0} MHz · Memory {mem:+0;-0;0} MHz");
            await RefreshTelemetryAsync(fullSync: true);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Lỗi ép xung GPU", "GPU Overclock Error"), ex.Message, ToastSeverity.Error);
        }
    }

    private async void ResetGpuOcBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(() => GpuService.ApplyOverclock(0, 0));
            _config.SavedCoreOffsetMhz = 0;
            _config.SavedMemoryOffsetMhz = 0;
            _config.Save();
            ShowToast(Loc.T("Đã đặt lại xung GPU", "GPU Clocks Reset"), "Core +0 MHz · Memory +0 MHz");
            await RefreshTelemetryAsync(fullSync: true);
        }
        catch (Exception ex)
        {
            ShowToast(Loc.T("Lỗi reset GPU OC", "GPU Reset Error"), ex.Message, ToastSeverity.Error);
        }
    }

    #endregion

    #region Screen Capture Controls

    private void ApplyScreenshotSettings(bool notifyConflict)
    {
        bool enabled = _config.EnableScreenshotTool;
        ScreenshotOptionsPanel.Opacity = enabled ? 1.0 : 0.45;
        foreach (var child in ScreenshotOptionsPanel.Children)
        {
            if (child is Control c) c.IsEnabled = enabled;
            else if (child is Panel p)
            {
                foreach (var sub in p.Children)
                    if (sub is Control sc) sc.IsEnabled = enabled;
            }
        }

        if (!enabled)
        {
            _captureManager?.SetHotkeyEnabled(false);
            if (!StartupService.IsAutoStartEnabled())
                _captureManager?.EnsureTrayIcon(false);
            ScreenshotHeaderSubText.Text = Loc.T(
                "Đã tắt tính năng chụp màn hình (phím tắt Ctrl + Shift + A được giải phóng)",
                "Screen capture disabled (Ctrl + Shift + A global shortcut released)");
            return;
        }

        _captureManager?.EnsureTrayIcon(_config.MinimizeToTray);

        if (_config.EnableScreenshotHotkey)
        {
            bool ok = _captureManager?.SetHotkeyEnabled(true) ?? false;
            if (ok)
            {
                ScreenshotHeaderSubText.Text = Loc.T(
                    "Đang bật phím tắt Ctrl + Shift + A · Chọn vùng, cửa sổ, vẽ chú thích, làm mờ & ghim ảnh",
                    "Ctrl + Shift + A active · Smart window/region snip, annotations, mosaic blur & pin");
            }
            else
            {
                ScreenshotHeaderSubText.Text = Loc.T(
                    "Đang bật (Ctrl + Shift + A đang được giữ bởi ứng dụng khác — vẫn chụp được bằng nút bên dưới)",
                    "Enabled (Ctrl + Shift + A is in use by another app — capture buttons & tray still work)");
                if (notifyConflict)
                {
                    ShowToast(
                        Loc.T("Trùng phím tắt Ctrl + Shift + A", "Shortcut Ctrl + Shift + A Busy"),
                        Loc.T(
                            "Một ứng dụng khác đang chiếm Ctrl + Shift + A. Bạn vẫn có thể chụp qua các nút bên dưới hoặc khay hệ thống.",
                            "Another app is holding Ctrl + Shift + A. You can still capture using the buttons below or System Tray."),
                        ToastSeverity.Warning);
                }
            }
        }
        else
        {
            _captureManager?.SetHotkeyEnabled(false);
            ScreenshotHeaderSubText.Text = Loc.T(
                "Đang bật công cụ chụp (tắt phím tắt toàn cục Ctrl + Shift + A)",
                "Screen capture enabled (global shortcut Ctrl + Shift + A turned off)");
        }
    }

    private void ToggleScreenshotFeature_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.EnableScreenshotTool = ToggleScreenshotFeature.IsOn;
        _config.Save();
        ApplyScreenshotSettings(notifyConflict: _config.EnableScreenshotTool);

        ShowToast(
            _config.EnableScreenshotTool
                ? Loc.T("Đã bật Chụp màn hình", "Screen Capture Enabled")
                : Loc.T("Đã tắt Chụp màn hình", "Screen Capture Disabled"),
            _config.EnableScreenshotTool
                ? Loc.T("Nhấn Ctrl + Shift + A hoặc chọn kiểu chụp để bắt đầu.", "Press Ctrl + Shift + A or click a capture mode below.")
                : Loc.T("Đã giải phóng phím tắt toàn cục Ctrl + Shift + A.", "Released global shortcut Ctrl + Shift + A."));
    }

    private void ScreenshotSubOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.EnableScreenshotHotkey = ChkEnableSnapHotkey.IsChecked == true;
        _config.HideWindowBeforeCapture = ChkHideBeforeSnap.IsChecked == true;
        _config.MinimizeToTray = ChkMinimizeToTray.IsChecked == true;
        _config.Save();
        ApplyScreenshotSettings(notifyConflict: _config.EnableScreenshotHotkey);
    }

    private async void CaptureModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_config.EnableScreenshotTool || _captureManager is null)
            return;

        if (sender is not Button btn || btn.Tag is not string tag)
            return;

        var mode = tag switch
        {
            "WindowOnly" => ScreenCapture.CaptureMode.WindowOnly,
            "FullScreen" => ScreenCapture.CaptureMode.FullScreen,
            "Delayed3Seconds" => ScreenCapture.CaptureMode.Delayed3Seconds,
            _ => ScreenCapture.CaptureMode.RegionAndWindow
        };

        await _captureManager.StartCaptureAsync(mode, hideOwnerWindow: _config.HideWindowBeforeCapture);
    }

    #endregion

    #region Auto Start & System Boot Controls

    private void RefreshAutoStartUiState()
    {
        bool taskOn = StartupService.IsScheduledTaskInstalled();
        bool regOn = StartupService.IsRegistryRunInstalled();
        bool enabled = taskOn || regOn;

        _suppressUiEvents = true;
        ToggleAutoStart.IsOn = enabled;
        _suppressUiEvents = false;

        if (taskOn)
        {
            string trayPart = _config.StartMinimizedOnBoot
                ? Loc.T("khởi động ngầm dưới khay hệ thống", "starts minimized in System Tray")
                : Loc.T("mở cửa sổ chính", "opens main window");
            AutoStartSubText.Text = Loc.T(
                $"Đang bật (Task Scheduler quyền Administrator — không hỏi lại UAC, {trayPart})",
                $"Enabled (Administrator Task Scheduler — UAC-free at logon, {trayPart})");
        }
        else if (regOn)
        {
            AutoStartSubText.Text = Loc.T(
                "Đang bật qua Registry User (hãy bật lại trong chế độ Admin để chạy ngầm không hỏi UAC)",
                "Enabled via User Registry (toggle in Admin mode for UAC-free logon task)");
        }
        else
        {
            AutoStartSubText.Text = Loc.T(
                "Tự động chạy với quyền Administrator qua Task Scheduler mà không hỏi lại UAC khi đăng nhập",
                "Automatically launch with Administrator privileges via Task Scheduler without UAC prompt at logon");
        }
    }

    private async void ToggleAutoStart_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;

        bool target = ToggleAutoStart.IsOn;
        bool startMin = _config.StartMinimizedOnBoot;

        try
        {
            await Task.Run(() => StartupService.SetAutoStart(target, startMin));
            RefreshAutoStartUiState();

            if (target && _config.MinimizeToTray)
                _captureManager?.EnsureTrayIcon(true);

            ShowToast(
                target
                    ? Loc.T("Đã bật Khởi động cùng Windows", "Auto Start Enabled")
                    : Loc.T("Đã tắt Khởi động cùng Windows", "Auto Start Disabled"),
                target
                    ? (ElevationHelper.IsAdministrator()
                        ? Loc.T("Đã đăng ký Task Scheduler quyền cao nhất (không hiện UAC khi mở máy).", "Registered HighestAvailable logon task (no UAC prompt on boot).")
                        : Loc.T("Đã đăng ký khởi động trong Registry người dùng hiện tại.", "Registered startup entry in current user Registry."))
                    : Loc.T("Đã gỡ tác vụ tự khởi động khi đăng nhập Windows.", "Removed Windows logon auto-start entry."));
        }
        catch (Exception ex)
        {
            RefreshAutoStartUiState();
            ShowToast(Loc.T("Lỗi cấu hình Auto Start", "Auto Start Error"), ex.Message, ToastSeverity.Error);
        }
    }

    private async void AutoStartSubOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _config.StartMinimizedOnBoot = ChkStartMinimized.IsChecked == true;
        _config.RestoreHardwareOnStartup = ChkRestoreOnStartup.IsChecked == true;
        _config.Save();

        if (StartupService.IsAutoStartEnabled())
        {
            try
            {
                bool startMin = _config.StartMinimizedOnBoot;
                await Task.Run(() => StartupService.SetAutoStart(true, startMin));
            }
            catch { }
        }

        RefreshAutoStartUiState();
    }

    #endregion
}
