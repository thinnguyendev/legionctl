using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LegionCtl.Hardware;
using LegionCtl.Models;
using LegionCtl.ScreenCapture;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace LegionCtl;

public partial class MainWindow : FluentWindow
{
    private readonly AppConfig _config;
    private readonly DispatcherTimer _telemetryTimer;
    private bool _suppressUiEvents;
    private bool _isRefreshing;
    private PowerMode _editingCurveMode = PowerMode.Balance;
    private int _dragPointIndex = -1;
    private int _lastLiveCpuTemp = -1;
    private CancellationTokenSource? _toastCts;
    private ScreenCaptureManager? _captureManager;
    private bool _coreAttached;
    private bool _startupHardwareApplied;
    private bool _forceExit;

    private NumberBox[] _tempBoxes = [];
    private Slider[] _rpmSliders = [];
    private System.Windows.Controls.TextBlock[] _rpmLabels = [];

    public MainWindow()
    {
        _config = AppConfig.Load();
        InitializeComponent();

        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);

        _tempBoxes = [PtTemp0, PtTemp1, PtTemp2, PtTemp3, PtTemp4];
        _rpmSliders = [PtRpm0, PtRpm1, PtRpm2, PtRpm3, PtRpm4];
        _rpmLabels = [PtRpmLabel0, PtRpmLabel1, PtRpmLabel2, PtRpmLabel3, PtRpmLabel4];

        _telemetryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2.5)
        };
        _telemetryTimer.Tick += async (_, _) => await RefreshTelemetryAsync(fullSync: false);

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += (_, _) =>
        {
            _telemetryTimer.Stop();
            _captureManager?.Dispose();
        };
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_forceExit && (_config.MinimizeToTray && (_config.EnableScreenshotTool || StartupService.IsAutoStartEnabled())))
        {
            e.Cancel = true;
            _telemetryTimer.Stop();
            Hide();
            _captureManager?.EnsureTrayIcon(true);
        }
    }

    public void StartInBackgroundTray()
    {
        _ = new WindowInteropHelper(this).EnsureHandle();
        EnsureCoreServicesAttached();
        _captureManager?.EnsureTrayIcon(true);
        if (_config.EnableScreenshotTool && _config.EnableScreenshotHotkey)
        {
            _captureManager?.SetHotkeyEnabled(true);
        }
        _ = TryRestoreSavedHardwareOnStartupAsync();
    }

    private void EnsureCoreServicesAttached()
    {
        if (_coreAttached)
            return;

        _coreAttached = true;
        _captureManager = new ScreenCaptureManager(
            this,
            (title, msg, isErr) => Dispatcher.Invoke(() =>
            {
                if (IsVisible)
                    ShowToast(title, msg, isErr ? InfoBarSeverity.Error : InfoBarSeverity.Success);
            }),
            () => Dispatcher.Invoke(RestoreFromTray),
            () => Dispatcher.Invoke(() =>
            {
                _forceExit = true;
                Close();
                Application.Current.Shutdown();
            }));
        _captureManager.AttachToWindow();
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
                {
                    GpuService.ApplyOverclock(_config.SavedCoreOffsetMhz, _config.SavedMemoryOffsetMhz);
                }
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

    private void RestoreFromTray()
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        RefreshAutoStartUiState();
        if (!_telemetryTimer.IsEnabled)
        {
            _ = RefreshTelemetryAsync(fullSync: false);
            _telemetryTimer.Start();
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        bool isAdmin = ElevationHelper.IsAdministrator();
        AdminBadge.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        ElevateBtn.Visibility = isAdmin ? Visibility.Collapsed : Visibility.Visible;

        EnsureCoreServicesAttached();

        _suppressUiEvents = true;
        ChkAutoApplyCurve.IsChecked = _config.AutoApplyFanCurveOnModeChange;
        ToggleScreenshotFeature.IsChecked = _config.EnableScreenshotTool;
        ChkEnableSnapHotkey.IsChecked = _config.EnableScreenshotHotkey;
        ChkHideBeforeSnap.IsChecked = _config.HideWindowBeforeCapture;
        ChkMinimizeToTray.IsChecked = _config.MinimizeToTray;
        ChkStartMinimized.IsChecked = _config.StartMinimizedOnBoot;
        ChkRestoreOnStartup.IsChecked = _config.RestoreHardwareOnStartup;
        _suppressUiEvents = false;

        RefreshAutoStartUiState();
        ApplyScreenshotSettings(notifyConflict: false);
        LoadCurveIntoEditor(_editingCurveMode);
        await TryRestoreSavedHardwareOnStartupAsync();
        await RefreshTelemetryAsync(fullSync: true);
        _telemetryTimer.Start();

        if (!isAdmin)
        {
            ShowToast(
                "Chế độ giới hạn quyền",
                "Nhấn 'Cấp quyền Admin' góc trên để mở khóa Power Mode, GPU OC và Quạt EC.",
                InfoBarSeverity.Warning);
        }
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
            // Hero Card 1: CPU & Fans
            int cpuTemp = snap.Sensors.CpuTempC;
            _lastLiveCpuTemp = cpuTemp;
            HeroCpuTempText.Text = cpuTemp > 0 ? $"CPU {cpuTemp}°C" : (ElevationHelper.IsAdministrator() ? "CPU --°C" : "Cần Admin");
            HeroFanRpmText.Text = snap.Sensors.Fan1Rpm >= 0
                ? $"Quạt: {snap.Sensors.Fan1Rpm} / {snap.Sensors.Fan2Rpm} RPM"
                : "Quạt: Cần quyền Admin để đọc";

            // Hero Card 2: GPU
            if (snap.Gpu.Available)
            {
                HeroGpuMainText.Text = $"{snap.Gpu.TemperatureC}°C · {snap.Gpu.UsagePercent}%";
                HeroGpuClocksText.Text = $"Core {snap.Gpu.CoreClockMhz} MHz · Mem {snap.Gpu.MemoryClockMhz} MHz";
                GpuHeaderTitle.Text = $"Ép xung GPU ({snap.Gpu.Name})";
                GpuHeaderSubText.Text = $"Đang áp dụng: Core {snap.Gpu.CoreOffsetMhz:+0;-0;0} MHz · Memory {snap.Gpu.MemoryOffsetMhz:+0;-0;0} MHz";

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
                HeroGpuMainText.Text = "Đang ngủ (dGPU)";
                HeroGpuClocksText.Text = "Hybrid Mode tiết kiệm điện";
            }

            // Hero Card 3: Battery & AC
            string acLabel = snap.PowerInfo.AcOnline
                ? (snap.PowerInfo.IsCharging ? "Đang sạc AC" : "Đã cắm sạc AC")
                : "Đang dùng Pin";
            HeroBatteryMainText.Text = $"{snap.PowerInfo.BatteryPercent}% · {acLabel}";

            if (snap.BatteryMode.HasValue)
            {
                HeroBatterySubText.Text = snap.BatteryMode.Value switch
                {
                    BatteryChargeMode.Conservation => "Bảo vệ pin (giữ 55–60%)",
                    BatteryChargeMode.Rapid => "Sạc nhanh (Rapid Charge)",
                    _ => "Sạc thường (100%)"
                };
                HighlightBatteryMode(snap.BatteryMode.Value);
            }

            // Power Mode
            if (snap.ActivePowerMode.HasValue)
            {
                HighlightPowerMode(snap.ActivePowerMode.Value);
                PowerModeSubText.Text = snap.ActivePowerMode.Value switch
                {
                    PowerMode.Quiet => "Đang chạy: Im lặng (Blue LED) — Giảm nhiệt và tiếng ồn quạt",
                    PowerMode.Performance => "Đang chạy: Hiệu năng cao (Red LED) — Mở tối đa TGP/TDP",
                    PowerMode.Custom => "Đang chạy: Tùy chỉnh (Custom Mode)",
                    _ => "Đang chạy: Cân bằng (White LED) — Tự động điều phối theo tải"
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
                PowerModeSubText.Text = "Cần quyền Administrator để đọc/đổi chế độ WMI LENOVO_GAMEZONE_DATA";
            }

            // FnLock
            if (snap.FnLock.HasValue)
            {
                ToggleFnLock.IsChecked = snap.FnLock.Value;
                FnLockStatusText.Text = snap.FnLock.Value ? "Đang bật · F1–F12 trực tiếp" : "Đang tắt · Phím media mặc định";
            }

            // Microphone
            ToggleMic.IsEnabled = snap.Mic.Available;
            ToggleMic.IsChecked = snap.Mic.Available && snap.Mic.Enabled;
            MicIconText.Text = (!snap.Mic.Available || !snap.Mic.Enabled) ? "\uF781" : "\uE720";
            MicStatusText.Text = !snap.Mic.Available
                ? "Không tìm thấy thiết bị thu"
                : (snap.Mic.Enabled ? $"Đang bật ({snap.Mic.ActiveEndpoints} thiết bị)" : "Đã tắt tiếng (Muted)");

            // Camera
            ToggleCamera.IsChecked = snap.Cam.SoftwareAllowed;
            CamIconText.Text = (snap.Cam.HardwarePresent && snap.Cam.SoftwareAllowed) ? "\uE714" : "\uE960";
            if (!snap.Cam.HardwarePresent)
            {
                CamStatusText.Text = snap.Cam.SoftwareAllowed
                    ? "Công tắc E-Shutter cạnh máy: TẮT"
                    : "Đã chặn · E-Shutter vật lý: TẮT";
            }
            else
            {
                CamStatusText.Text = snap.Cam.SoftwareAllowed ? "Sẵn sàng hoạt động" : "Đã chặn quyền truy cập Camera";
            }

            // Fan Mode Header
            HighlightFanMode(FanControlService.CurrentMode);
            string fanRpmSummary = snap.Sensors.Fan1Rpm >= 0 ? $" · {snap.Sensors.Fan1Rpm}/{snap.Sensors.Fan2Rpm} RPM" : "";
            FanHeaderSubText.Text = FanControlService.CurrentMode switch
            {
                FanOperatingMode.CustomCurve => $"Đang khóa đường quạt EC tùy chỉnh{fanRpmSummary}",
                FanOperatingMode.MaxSpeed => $"Đang chạy tốc độ tối đa (Turbo / Dust Clean){fanRpmSummary}",
                FanOperatingMode.FanLock => $"Đang khóa cố định tốc độ quạt hiện tại{fanRpmSummary}",
                _ => $"Tự động theo BIOS Lenovo{fanRpmSummary}"
            };

            DrawFanCurve();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void HighlightPowerMode(PowerMode mode)
    {
        BtnPowerQuiet.Appearance = mode == PowerMode.Quiet ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnPowerBalance.Appearance = mode == PowerMode.Balance ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnPowerPerf.Appearance = mode is PowerMode.Performance or PowerMode.Custom ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void HighlightBatteryMode(BatteryChargeMode mode)
    {
        BtnBattConservation.Appearance = mode == BatteryChargeMode.Conservation ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnBattNormal.Appearance = mode == BatteryChargeMode.Normal ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnBattRapid.Appearance = mode == BatteryChargeMode.Rapid ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void HighlightFanMode(FanOperatingMode mode)
    {
        BtnFanAuto.Appearance = mode == FanOperatingMode.BiosAuto ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnFanCurve.Appearance = mode == FanOperatingMode.CustomCurve ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnFanMax.Appearance = mode == FanOperatingMode.MaxSpeed ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnFanLock.Appearance = mode == FanOperatingMode.FanLock ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void HighlightCurveTab(PowerMode mode)
    {
        TabCurveQuiet.Appearance = mode == PowerMode.Quiet ? ControlAppearance.Primary : ControlAppearance.Secondary;
        TabCurveBalance.Appearance = mode == PowerMode.Balance ? ControlAppearance.Primary : ControlAppearance.Secondary;
        TabCurvePerf.Appearance = mode == PowerMode.Performance ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private async void ShowToast(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;

        var (glyph, fgHex, bgHex, holdMs) = severity switch
        {
            InfoBarSeverity.Error => ("\uEA39", "#FF99A4", "#2EFF99A4", 4200),
            InfoBarSeverity.Warning => ("\uE7BA", "#FCE100", "#26FCE100", 3800),
            InfoBarSeverity.Informational => ("\uE946", "#60CDFF", "#2660CDFF", 3200),
            _ => ("\uE73E", "#4CC38A", "#264CC38A", 2500)
        };

        ToastTitleText.Text = title;
        ToastMessageText.Text = message;
        ToastIconGlyph.Text = glyph;
        ToastIconGlyph.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString(fgHex)!;
        ToastIconBadge.Background = (SolidColorBrush)new BrushConverter().ConvertFromString(bgHex)!;

        FloatingToastBorder.BeginAnimation(OpacityProperty, null);
        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, null);

        FloatingToastBorder.Opacity = 0;
        ToastTranslate.Y = 14;
        FloatingToastBorder.Visibility = Visibility.Visible;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        FloatingToastBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = easeOut });
        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = easeOut });

        try
        {
            await Task.Delay(holdMs, cts.Token);
            await HideToastAnimatedAsync(cts.Token);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async Task HideToastAnimatedAsync(CancellationToken token)
    {
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        FloatingToastBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(FloatingToastBorder.Opacity, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = easeIn });
        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(ToastTranslate.Y, 10, TimeSpan.FromMilliseconds(200)) { EasingFunction = easeIn });

        await Task.Delay(210, token);
        if (!token.IsCancellationRequested)
        {
            FloatingToastBorder.Visibility = Visibility.Collapsed;
        }
    }

    private async void DismissToastBtn_Click(object sender, RoutedEventArgs e)
    {
        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        try
        {
            await HideToastAnimatedAsync(cts.Token);
        }
        catch (TaskCanceledException)
        {
        }
    }

    #region Header & Mode Events

    private void ElevateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ElevationHelper.TryRestartAsAdministrator("--elevated"))
        {
            _forceExit = true;
            Application.Current.Shutdown();
        }
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshTelemetryAsync(fullSync: true);
    }

    private async void PowerModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not Wpf.Ui.Controls.Button btn || btn.Tag is not string tag)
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
            ShowToast("Đã chuyển chế độ hiệu năng", $"Chế độ hiện tại: {btn.Content}");
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Không thể đổi chế độ hiệu năng", ex.Message, InfoBarSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    private async void BatteryModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || sender is not Wpf.Ui.Controls.Button btn || btn.Tag is not string tag)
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
            ShowToast("Đã cập nhật chế độ sạc pin", $"Chế độ sạc: {btn.Content}");
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi chế độ pin", ex.Message, InfoBarSeverity.Error);
        }
    }

    #endregion

    #region Quick Toggles (FnLock, Mic, Camera)

    private async void ToggleFnLock_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool target = ToggleFnLock.IsChecked == true;
        try
        {
            await Task.Run(() => EnergyDriver.SetFnLock(target));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi FnLock", ex.Message, InfoBarSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    private async void ToggleMic_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool target = ToggleMic.IsChecked == true;
        try
        {
            await Task.Run(() => PrivacyService.SetMicrophoneEnabled(target));
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi Microphone", ex.Message, InfoBarSeverity.Error);
            await RefreshTelemetryAsync(fullSync: false);
        }
    }

    private async void ToggleCamera_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        bool target = ToggleCamera.IsChecked == true;
        try
        {
            await Task.Run(() => PrivacyService.SetCameraEnabled(target));
            var cam = PrivacyService.GetCameraState();
            if (target && !cam.HardwarePresent)
            {
                ShowToast(
                    "Đã bật quyền Camera trên Windows",
                    "Lưu ý: Công tắc E-Shutter vật lý bên cạnh phải laptop đang gạt TẮT. Hãy gạt sang BẬT để kết nối phần cứng Camera.",
                    InfoBarSeverity.Informational);
            }
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi Camera", ex.Message, InfoBarSeverity.Error);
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
        profile.Hysteresis = (int)Math.Round(NumHysteresis.Value ?? 5);
        profile.Acceleration = (int)Math.Round(NumAccel.Value ?? 2);

        for (int i = 0; i < 5; i++)
        {
            int minT = i == 0 ? 35 : profile.Points[i - 1].TempC + 2;
            int rawT = (int)Math.Round(_tempBoxes[i].Value ?? (45 + i * 10));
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
        if (sender is not Wpf.Ui.Controls.Button btn || btn.Tag is not string tag)
            return;

        _editingCurveMode = tag switch
        {
            "Quiet" => PowerMode.Quiet,
            "Performance" => PowerMode.Performance,
            _ => PowerMode.Balance
        };
        LoadCurveIntoEditor(_editingCurveMode);
    }

    private void CurvePointInput_Changed(object sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || _tempBoxes.Length == 0) return;
        SyncEditorToProfile();
        _config.Save();
        DrawFanCurve();
    }

    private void CurvePointSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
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

    private void HysteresisOrAccel_Changed(object sender, NumberBoxValueChangedEventArgs args)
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
        if (_suppressUiEvents || sender is not Wpf.Ui.Controls.Button btn || btn.Tag is not string tag)
            return;

        e.Handled = true;
        try
        {
            switch (tag)
            {
                case "BiosAuto":
                    await Task.Run(FanControlService.ResetToBiosDefault);
                    _config.SavedCustomFanEnabled = false;
                    _config.Save();
                    ShowToast("Quạt tự động BIOS", "Đã trả điều khiển quạt về mặc định firmware Lenovo.");
                    break;
                case "CustomCurve":
                    SyncEditorToProfile();
                    _config.SavedCustomFanEnabled = true;
                    _config.Save();
                    var prof = _config.GetProfileForMode(_editingCurveMode);
                    await Task.Run(() => FanControlService.ApplyCustomCurve(prof));
                    ShowToast("Đã ghi đường quạt EC", $"Đã khóa đường quạt tùy chỉnh ({_editingCurveMode}) xuống EC FE_D5.");
                    break;
                case "MaxSpeed":
                    bool turnOnMax = FanControlService.CurrentMode != FanOperatingMode.MaxSpeed;
                    await Task.Run(() => FanControlService.SetMaxSpeedMode(turnOnMax));
                    ShowToast("Chế độ Max Fan", turnOnMax ? "Quạt đang tăng tốc tối đa." : "Đã tắt Max Fan.");
                    break;
                case "FanLock":
                    bool turnOnLock = FanControlService.CurrentMode != FanOperatingMode.FanLock;
                    await Task.Run(() => FanControlService.SetFanLockMode(turnOnLock));
                    ShowToast("Khóa tốc độ quạt", turnOnLock ? "Đã giữ cố định tốc độ quạt hiện tại." : "Đã mở khóa tốc độ quạt.");
                    break;
            }

            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi điều khiển quạt", ex.Message, InfoBarSeverity.Error);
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
            ShowToast("Đã áp dụng đường quạt EC", $"Đường quạt {_editingCurveMode} đã được nạp và khóa trực tiếp trên EC (không tốn CPU chạy nền).");
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Không thể ghi đường quạt EC", ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void ResetFanBiosBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(FanControlService.ResetToBiosDefault);
            _config.SavedCustomFanEnabled = false;
            _config.Save();
            ShowToast("Đã khôi phục mặc định", "Quạt đã trở về bảng điều khiển gốc của BIOS.");
            await RefreshTelemetryAsync(fullSync: false);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi khôi phục BIOS", ex.Message, InfoBarSeverity.Error);
        }
    }

    #endregion

    #region Interactive Fan Curve Canvas Rendering

    private const double PadLeft = 36;
    private const double PadRight = 14;
    private const double PadTop = 14;
    private const double PadBottom = 24;
    private const double MinGraphTemp = 30;
    private const double MaxGraphTemp = 100;
    private const double MaxGraphRpm = 4600;

    private void FanCurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawFanCurve();

    private Point DataToCanvas(double tempC, double rpm, double w, double h)
    {
        double plotW = Math.Max(10, w - PadLeft - PadRight);
        double plotH = Math.Max(10, h - PadTop - PadBottom);
        double x = PadLeft + ((tempC - MinGraphTemp) / (MaxGraphTemp - MinGraphTemp)) * plotW;
        double y = PadTop + (1.0 - (rpm / MaxGraphRpm)) * plotH;
        return new Point(x, y);
    }

    private (int TempC, int Rpm) CanvasToData(Point pt, double w, double h)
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

        var gridBrush = new SolidColorBrush(Color.FromArgb(32, 140, 140, 150));
        var labelBrush = TryFindResource("TextFillColorTertiaryBrush") as Brush ?? Brushes.Gray;
        var accentBrush = TryFindResource("SystemAccentColorSecondaryBrush") as SolidColorBrush
                          ?? new SolidColorBrush(Color.FromRgb(76, 194, 255));

        // Horizontal RPM grid lines
        foreach (int rpm in new[] { 0, 1500, 3000, 4500 })
        {
            var p1 = DataToCanvas(MinGraphTemp, rpm, w, h);
            var p2 = DataToCanvas(MaxGraphTemp, rpm, w, h);
            FanCurveCanvas.Children.Add(new Line
            {
                X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                Stroke = gridBrush, StrokeThickness = 1
            });

            var lbl = new System.Windows.Controls.TextBlock
            {
                Text = rpm == 0 ? "0" : $"{rpm / 1000.0:0.#}k",
                FontSize = 10,
                Foreground = labelBrush
            };
            Canvas.SetLeft(lbl, 6);
            Canvas.SetTop(lbl, p1.Y - 7);
            FanCurveCanvas.Children.Add(lbl);
        }

        // Vertical Temp grid lines
        foreach (int t in new[] { 40, 60, 80, 95 })
        {
            var p1 = DataToCanvas(t, 0, w, h);
            var p2 = DataToCanvas(t, MaxGraphRpm, w, h);
            FanCurveCanvas.Children.Add(new Line
            {
                X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                Stroke = gridBrush, StrokeThickness = 1
            });

            var lbl = new System.Windows.Controls.TextBlock
            {
                Text = $"{t}°",
                FontSize = 10,
                Foreground = labelBrush
            };
            Canvas.SetLeft(lbl, p1.X - 9);
            Canvas.SetTop(lbl, h - 18);
            FanCurveCanvas.Children.Add(lbl);
        }

        // Live CPU Temp vertical marker
        if (_lastLiveCpuTemp >= 30 && _lastLiveCpuTemp <= 100)
        {
            var cTop = DataToCanvas(_lastLiveCpuTemp, MaxGraphRpm, w, h);
            var cBot = DataToCanvas(_lastLiveCpuTemp, 0, w, h);
            FanCurveCanvas.Children.Add(new Line
            {
                X1 = cTop.X, Y1 = cTop.Y, X2 = cBot.X, Y2 = cBot.Y,
                Stroke = new SolidColorBrush(Color.FromArgb(150, 255, 160, 60)),
                StrokeThickness = 1.5,
                StrokeDashArray = [3, 3]
            });
        }

        var profile = _config.GetProfileForMode(_editingCurveMode);
        if (profile.Points.Count < 5)
            return;

        var polyPoints = new PointCollection();
        double idleRpm = profile.ZeroRpmIdle ? 0 : Math.Max(1400, profile.Points[0].Rpm);
        polyPoints.Add(DataToCanvas(MinGraphTemp, idleRpm, w, h));
        if (profile.ZeroRpmIdle)
        {
            polyPoints.Add(DataToCanvas(Math.Max(MinGraphTemp, profile.Points[0].TempC - 1), 0, w, h));
        }

        for (int i = 0; i < 5; i++)
        {
            polyPoints.Add(DataToCanvas(profile.Points[i].TempC, profile.Points[i].Rpm, w, h));
        }
        polyPoints.Add(DataToCanvas(MaxGraphTemp, Math.Max(profile.Points[4].Rpm, 4200), w, h));

        // Shaded area fill
        var areaPoints = new PointCollection(polyPoints)
        {
            DataToCanvas(MaxGraphTemp, 0, w, h),
            DataToCanvas(MinGraphTemp, 0, w, h)
        };
        var accentCol = accentBrush.Color;
        var fillGrad = new LinearGradientBrush(
            Color.FromArgb(65, accentCol.R, accentCol.G, accentCol.B),
            Color.FromArgb(5, accentCol.R, accentCol.G, accentCol.B),
            90);
        FanCurveCanvas.Children.Add(new Polygon
        {
            Points = areaPoints,
            Fill = fillGrad
        });

        // Main curve line
        FanCurveCanvas.Children.Add(new Polyline
        {
            Points = polyPoints,
            Stroke = accentBrush,
            StrokeThickness = 2.2,
            StrokeLineJoin = PenLineJoin.Round
        });

        // Draggable point handles
        for (int i = 0; i < 5; i++)
        {
            var pt = DataToCanvas(profile.Points[i].TempC, profile.Points[i].Rpm, w, h);
            var dot = new Ellipse
            {
                Width = 11,
                Height = 11,
                Fill = accentBrush,
                Stroke = Brushes.White,
                StrokeThickness = 2,
                Cursor = Cursors.Hand,
                ToolTip = $"Điểm {i + 1}: {profile.Points[i].TempC}°C → {profile.Points[i].Rpm} RPM"
            };
            Canvas.SetLeft(dot, pt.X - 5.5);
            Canvas.SetTop(dot, pt.Y - 5.5);
            FanCurveCanvas.Children.Add(dot);
        }
    }

    private void FanCurveCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(FanCurveCanvas);
        var profile = _config.GetProfileForMode(_editingCurveMode);
        double w = FanCurveCanvas.ActualWidth;
        double h = FanCurveCanvas.ActualHeight;

        for (int i = 0; i < profile.Points.Count; i++)
        {
            var pt = DataToCanvas(profile.Points[i].TempC, profile.Points[i].Rpm, w, h);
            if ((pt - pos).Length <= 14)
            {
                _dragPointIndex = i;
                FanCurveCanvas.CaptureMouse();
                break;
            }
        }
    }

    private void FanCurveCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragPointIndex < 0 || e.LeftButton != MouseButtonState.Pressed)
            return;

        var pos = e.GetPosition(FanCurveCanvas);
        var (temp, rpm) = CanvasToData(pos, FanCurveCanvas.ActualWidth, FanCurveCanvas.ActualHeight);

        _suppressUiEvents = true;
        _tempBoxes[_dragPointIndex].Value = temp;
        _rpmSliders[_dragPointIndex].Value = rpm;
        _suppressUiEvents = false;

        SyncEditorToProfile();
        LoadCurveIntoEditor(_editingCurveMode);
    }

    private void FanCurveCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragPointIndex >= 0)
        {
            _dragPointIndex = -1;
            FanCurveCanvas.ReleaseMouseCapture();
            _config.Save();
        }
    }

    #endregion

    #region GPU Overclock Controls

    private void SliderGpuCore_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || NumGpuCore is null) return;
        _suppressUiEvents = true;
        NumGpuCore.Value = Math.Round(SliderGpuCore.Value);
        _suppressUiEvents = false;
    }

    private void NumGpuCore_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || SliderGpuCore is null) return;
        _suppressUiEvents = true;
        SliderGpuCore.Value = NumGpuCore.Value ?? 0;
        _suppressUiEvents = false;
    }

    private void SliderGpuMem_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || NumGpuMem is null) return;
        _suppressUiEvents = true;
        NumGpuMem.Value = Math.Round(SliderGpuMem.Value);
        _suppressUiEvents = false;
    }

    private void NumGpuMem_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressUiEvents || SliderGpuMem is null) return;
        _suppressUiEvents = true;
        SliderGpuMem.Value = NumGpuMem.Value ?? 0;
        _suppressUiEvents = false;
    }

    private async void ApplyGpuOcBtn_Click(object sender, RoutedEventArgs e)
    {
        int core = (int)Math.Round(NumGpuCore.Value ?? 0);
        int mem = (int)Math.Round(NumGpuMem.Value ?? 0);

        try
        {
            await Task.Run(() => GpuService.ApplyOverclock(core, mem));
            _config.SavedCoreOffsetMhz = core;
            _config.SavedMemoryOffsetMhz = mem;
            _config.Save();
            ShowToast("Đã áp dụng GPU Overclock", $"Core {core:+0;-0;0} MHz · Memory {mem:+0;-0;0} MHz");
            await RefreshTelemetryAsync(fullSync: true);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi ép xung GPU", ex.Message, InfoBarSeverity.Error);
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
            ShowToast("Đã đặt lại xung GPU", "Core +0 MHz · Memory +0 MHz");
            await RefreshTelemetryAsync(fullSync: true);
        }
        catch (Exception ex)
        {
            ShowToast("Lỗi reset GPU OC", ex.Message, InfoBarSeverity.Error);
        }
    }

    #endregion

    #region Screen Capture Controls

    private void ApplyScreenshotSettings(bool notifyConflict)
    {
        bool enabled = _config.EnableScreenshotTool;
        ScreenshotOptionsPanel.IsEnabled = enabled;
        ScreenshotOptionsPanel.Opacity = enabled ? 1.0 : 0.45;

        if (!enabled)
        {
            _captureManager?.SetHotkeyEnabled(false);
            _captureManager?.EnsureTrayIcon(false);
            ScreenshotHeaderSubText.Text = "Đã tắt tính năng chụp màn hình (phím tắt Ctrl + Shift + A được giải phóng)";
            return;
        }

        _captureManager?.EnsureTrayIcon(_config.MinimizeToTray);

        if (_config.EnableScreenshotHotkey)
        {
            bool ok = _captureManager?.SetHotkeyEnabled(true) ?? false;
            if (ok)
            {
                ScreenshotHeaderSubText.Text = "Đang bật phím tắt Ctrl + Shift + A · Chọn vùng, cửa sổ, vẽ chú thích, làm mờ & ghim ảnh";
            }
            else
            {
                ScreenshotHeaderSubText.Text = "Đang bật (Ctrl + Shift + A đang được giữ bởi ứng dụng khác — vẫn chụp được bằng nút bên dưới)";
                if (notifyConflict)
                {
                    ShowToast(
                        "Trùng phím tắt Ctrl + Shift + A",
                        "Một ứng dụng khác đang chiếm Ctrl + Shift + A. Bạn vẫn có thể chụp qua các nút bên dưới hoặc khay hệ thống.",
                        InfoBarSeverity.Warning);
                }
            }
        }
        else
        {
            _captureManager?.SetHotkeyEnabled(false);
            ScreenshotHeaderSubText.Text = "Đang bật công cụ chụp (tắt phím tắt toàn cục Ctrl + Shift + A)";
        }
    }

    private void ToggleScreenshotFeature_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        e.Handled = true;
        _config.EnableScreenshotTool = ToggleScreenshotFeature.IsChecked == true;
        _config.Save();
        ApplyScreenshotSettings(notifyConflict: _config.EnableScreenshotTool);

        ShowToast(
            _config.EnableScreenshotTool ? "Đã bật Chụp màn hình" : "Đã tắt Chụp màn hình",
            _config.EnableScreenshotTool
                ? "Nhấn Ctrl + Shift + A hoặc chọn kiểu chụp để bắt đầu."
                : "Đã giải phóng phím tắt toàn cục Ctrl + Shift + A.");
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

        if (sender is not Wpf.Ui.Controls.Button btn || btn.Tag is not string tag)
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
        ToggleAutoStart.IsChecked = enabled;
        _suppressUiEvents = false;

        if (taskOn)
        {
            string trayPart = _config.StartMinimizedOnBoot ? "khởi động ngầm dưới khay hệ thống" : "mở cửa sổ chính";
            AutoStartSubText.Text = $"Đang bật (Task Scheduler quyền Administrator — không hỏi lại UAC, {trayPart})";
        }
        else if (regOn)
        {
            AutoStartSubText.Text = "Đang bật qua Registry User (hãy bật lại trong chế độ Admin để chạy ngầm không hỏi UAC)";
        }
        else
        {
            AutoStartSubText.Text = "Tự động chạy với quyền Administrator qua Task Scheduler mà không hỏi lại UAC khi đăng nhập";
        }
    }

    private async void ToggleAutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        e.Handled = true;

        bool target = ToggleAutoStart.IsChecked == true;
        bool startMin = _config.StartMinimizedOnBoot;

        try
        {
            await Task.Run(() => StartupService.SetAutoStart(target, startMin));
            RefreshAutoStartUiState();

            if (target && _config.MinimizeToTray)
                _captureManager?.EnsureTrayIcon(true);

            ShowToast(
                target ? "Đã bật Khởi động cùng Windows" : "Đã tắt Khởi động cùng Windows",
                target
                    ? (ElevationHelper.IsAdministrator()
                        ? "Đã đăng ký Task Scheduler quyền cao nhất (không hiện UAC khi mở máy)."
                        : "Đã đăng ký khởi động trong Registry người dùng hiện tại.")
                    : "Đã gỡ tác vụ tự khởi động khi đăng nhập Windows.");
        }
        catch (Exception ex)
        {
            RefreshAutoStartUiState();
            ShowToast("Lỗi cấu hình Auto Start", ex.Message, InfoBarSeverity.Error);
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
