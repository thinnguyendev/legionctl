using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using LegionCtl.Models;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace LegionCtl.ScreenCapture;

public enum CaptureMode
{
    RegionAndWindow,
    WindowOnly,
    FullScreen,
    Delayed3Seconds
}

public readonly record struct DetectedWindowRect(IntPtr Hwnd, RectInt32 BoundsPx, string Title);

public sealed class ScreenCaptureManager : IDisposable
{
    private const int HOTKEY_ID_SNAP = 0x534E; // 'SN'
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_A = 0x41;

    private const int GWLP_WNDPROC = -4;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_USER_TRAY = 0x0400 + 77;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, nuint wParam, nint lParam);

    private readonly Window _ownerWindow;
    private readonly IntPtr _hwnd;
    private readonly Action<string, string, bool> _notifyCallback;
    private readonly Action _restoreWindowCallback;
    private readonly Action _exitAppCallback;

    private WndProcDelegate? _wndProcDelegate;
    private IntPtr _origWndProc;
    private bool _hotkeyRegistered;
    private bool _trayAdded;
    private IntPtr _hTrayIcon;
    private bool _isCapturing;

    public ScreenCaptureManager(
        Window ownerWindow,
        IntPtr hwnd,
        Action<string, string, bool> notifyCallback,
        Action restoreWindowCallback,
        Action exitAppCallback)
    {
        _ownerWindow = ownerWindow;
        _hwnd = hwnd;
        _notifyCallback = notifyCallback;
        _restoreWindowCallback = restoreWindowCallback;
        _exitAppCallback = exitAppCallback;
    }

    public void AttachToWindow()
    {
        if (_hwnd == IntPtr.Zero || _wndProcDelegate is not null)
            return;

        _wndProcDelegate = CustomWndProc;
        _origWndProc = SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
    }

    public bool SetHotkeyEnabled(bool enabled)
    {
        if (_hwnd == IntPtr.Zero)
            return false;

        if (!enabled)
        {
            if (_hotkeyRegistered)
            {
                UnregisterHotKey(_hwnd, HOTKEY_ID_SNAP);
                _hotkeyRegistered = false;
            }
            return true;
        }

        if (_hotkeyRegistered)
            return true;

        _hotkeyRegistered = RegisterHotKey(_hwnd, HOTKEY_ID_SNAP, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_A);
        return _hotkeyRegistered;
    }

    public void EnsureTrayIcon(bool visible)
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (!visible)
        {
            if (_trayAdded)
            {
                var delData = CreateNotifyData();
                Shell_NotifyIconW(NIM_DELETE, ref delData);
                _trayAdded = false;
            }
            return;
        }

        if (_trayAdded)
            return;

        if (_hTrayIcon == IntPtr.Zero)
        {
            string icoFile = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icoFile))
                _hTrayIcon = LoadImageW(IntPtr.Zero, icoFile, 1 /* IMAGE_ICON */, 32, 32, 0x0010 /* LR_LOADFROMFILE */);

            if (_hTrayIcon == IntPtr.Zero && !string.IsNullOrEmpty(Environment.ProcessPath))
                _hTrayIcon = ExtractIconW(IntPtr.Zero, Environment.ProcessPath, 0);
        }

        var nid = CreateNotifyData();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        nid.uCallbackMessage = WM_USER_TRAY;
        nid.hIcon = _hTrayIcon;
        nid.szTip = "Legion Control — Ctrl+Shift+A chụp màn hình";

        if (Shell_NotifyIconW(NIM_ADD, ref nid))
            _trayAdded = true;
    }

    private NOTIFYICONDATAW CreateNotifyData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private unsafe IntPtr CustomWndProc(IntPtr hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_GETMINMAXINFO && lParam != 0)
        {
            double scale = Math.Max(1.0, GetDpiForWindow(hWnd) / 96.0);
            var mmi = (MINMAXINFO*)lParam;
            mmi->ptMinTrackSize.X = (int)Math.Round(740 * scale);
            mmi->ptMinTrackSize.Y = (int)Math.Round(560 * scale);
            return IntPtr.Zero;
        }

        if (msg == Program.WmShowExistingInstance)
        {
            _restoreWindowCallback();
            return IntPtr.Zero;
        }

        if (msg == WM_HOTKEY && (int)wParam == HOTKEY_ID_SNAP)
        {
            _ownerWindow.DispatcherQueue.TryEnqueue(() =>
            {
                _ = StartCaptureAsync(CaptureMode.RegionAndWindow, hideOwnerWindow: false);
            });
            return IntPtr.Zero;
        }

        if (msg == WM_USER_TRAY)
        {
            int mouseMsg = (int)(lParam & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                _restoreWindowCallback();
                return IntPtr.Zero;
            }
            if (mouseMsg == WM_RBUTTONUP)
            {
                _ownerWindow.DispatcherQueue.TryEnqueue(ShowTrayContextMenu);
                return IntPtr.Zero;
            }
        }

        return CallWindowProcW(_origWndProc, hWnd, msg, wParam, lParam);
    }

    private void ShowTrayContextMenu()
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            bool autoStart = LegionCtl.Hardware.StartupService.IsAutoStartEnabled();
            AppendMenuW(hMenu, MF_STRING, 1, Loc.T("Chụp vùng / cửa sổ (Ctrl+Shift+A)", "Region / Window Snip (Ctrl+Shift+A)"));
            AppendMenuW(hMenu, MF_STRING, 2, Loc.T("Chụp cửa sổ nhanh", "Capture Window"));
            AppendMenuW(hMenu, MF_STRING, 3, Loc.T("Chụp toàn màn hình", "Capture Full Screen"));
            AppendMenuW(hMenu, MF_STRING, 4, Loc.T("Chụp hẹn giờ (3 giây)", "Delayed Capture (3s)"));
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING | (autoStart ? 0x0008u : 0u), 7, Loc.T("Khởi động cùng Windows", "Start with Windows"));
            AppendMenuW(hMenu, MF_STRING, 5, Loc.T("Mở Legion Control", "Open Legion Control"));
            AppendMenuW(hMenu, MF_STRING, 6, Loc.T("Thoát hoàn toàn", "Quit"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, _hwnd, IntPtr.Zero);

            switch (cmd)
            {
                case 1: _ = StartCaptureAsync(CaptureMode.RegionAndWindow, false); break;
                case 2: _ = StartCaptureAsync(CaptureMode.WindowOnly, false); break;
                case 3: _ = StartCaptureAsync(CaptureMode.FullScreen, false); break;
                case 4: _ = StartCaptureAsync(CaptureMode.Delayed3Seconds, false); break;
                case 5: _restoreWindowCallback(); break;
                case 6: _exitAppCallback(); break;
                case 7:
                    try { LegionCtl.Hardware.StartupService.SetAutoStart(!autoStart, true); }
                    catch (Exception ex) { _notifyCallback("Auto Start", ex.Message, true); }
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public async Task StartCaptureAsync(CaptureMode mode, bool hideOwnerWindow)
    {
        if (_isCapturing)
            return;

        _isCapturing = true;
        bool wasVisible = _ownerWindow.AppWindow.IsVisible;

        try
        {
            if (mode == CaptureMode.Delayed3Seconds)
            {
                if (hideOwnerWindow && wasVisible)
                    _ownerWindow.AppWindow.Hide();

                _notifyCallback(
                    Loc.T("Chụp hẹn giờ", "Delayed Capture"),
                    Loc.T("Màn hình sẽ được chụp sau 3 giây...", "Capturing screen in 3 seconds..."),
                    false);
                await Task.Delay(3000);
            }
            else if (hideOwnerWindow && wasVisible)
            {
                _ownerWindow.AppWindow.Hide();
                await Task.Delay(140);
            }

            if (mode == CaptureMode.FullScreen)
            {
                using var fullBmp = CaptureCurrentMonitorBitmap();
                if (hideOwnerWindow && wasVisible)
                    _ownerWindow.AppWindow.Show();

                if (fullBmp is not null)
                {
                    Win32ClipboardAndDialog.SetClipboardBitmap(fullBmp);
                    string savedPath = SaveToScreenshotsFolder(fullBmp);
                    _notifyCallback(
                        Loc.T("Đã chụp toàn màn hình", "Full Screen Captured"),
                        Loc.T(
                            $"Đã sao chép Clipboard & lưu tại Pictures\\Screenshots\\{Path.GetFileName(savedPath)}",
                            $"Copied to Clipboard & saved to Pictures\\Screenshots\\{Path.GetFileName(savedPath)}"),
                        false);
                }
                return;
            }

            var windows = EnumerateVisibleWindows(_hwnd);
            var (screenBmp, virtBoundsPx) = CaptureVirtualScreenBitmap();

            if (screenBmp is null)
                return;

            var overlay = new SnipOverlayWindow(
                screenBmp,
                virtBoundsPx,
                windows,
                windowSnapOnly: mode == CaptureMode.WindowOnly);

            bool completed = await overlay.ShowAndWaitAsync();

            if (hideOwnerWindow && wasVisible)
                _ownerWindow.AppWindow.Show();

            if (completed && !string.IsNullOrEmpty(overlay.CompletionMessage))
            {
                _notifyCallback(Loc.T("Chụp màn hình", "Screen Capture"), overlay.CompletionMessage, false);
            }
        }
        catch (Exception ex)
        {
            if (hideOwnerWindow && wasVisible)
                _ownerWindow.AppWindow.Show();
            _notifyCallback(Loc.T("Lỗi chụp màn hình", "Capture Error"), ex.Message, true);
        }
        finally
        {
            _isCapturing = false;
        }
    }

    private static string SaveToScreenshotsFolder(Bitmap bitmap)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"LegionSnap_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    public static (Bitmap? Bitmap, RectInt32 VirtualBoundsPx) CaptureVirtualScreenBitmap()
    {
        int minX = int.MaxValue, minY = int.MaxValue;
        int maxR = int.MinValue, maxB = int.MinValue;

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                if (mi.rcMonitor.Left < minX) minX = mi.rcMonitor.Left;
                if (mi.rcMonitor.Top < minY) minY = mi.rcMonitor.Top;
                if (mi.rcMonitor.Right > maxR) maxR = mi.rcMonitor.Right;
                if (mi.rcMonitor.Bottom > maxB) maxB = mi.rcMonitor.Bottom;
            }
            return true;
        }, IntPtr.Zero);

        int x, y, w, h;
        if (minX < maxR && minY < maxB)
        {
            x = minX;
            y = minY;
            w = maxR - minX;
            h = maxB - minY;
        }
        else
        {
            x = GetSystemMetrics(76);
            y = GetSystemMetrics(77);
            w = GetSystemMetrics(78);
            h = GetSystemMetrics(79);
            if (w <= 0 || h <= 0)
            {
                w = GetSystemMetrics(0);
                h = GetSystemMetrics(1);
            }
        }

        var bmp = CaptureRegionGdi(x, y, w, h);
        return (bmp, new RectInt32(x, y, w, h));
    }

    private static Bitmap? CaptureCurrentMonitorBitmap()
    {
        GetCursorPos(out var pt);
        IntPtr hMon = MonitorFromPoint(pt, 2);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfoW(hMon, ref mi))
        {
            int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
            int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            return CaptureRegionGdi(mi.rcMonitor.Left, mi.rcMonitor.Top, w, h);
        }
        return CaptureVirtualScreenBitmap().Bitmap;
    }

    private static Bitmap? CaptureRegionGdi(int x, int y, int width, int height)
    {
        IntPtr hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero) return null;

        IntPtr hdcMem = CreateCompatibleDC(hdcScreen);
        IntPtr hBitmap = CreateCompatibleBitmap(hdcScreen, width, height);
        IntPtr hOld = SelectObject(hdcMem, hBitmap);

        BitBlt(hdcMem, 0, 0, width, height, hdcScreen, x, y, 0x40CC0020);

        SelectObject(hdcMem, hOld);
        DeleteDC(hdcMem);
        ReleaseDC(IntPtr.Zero, hdcScreen);

        try
        {
            return Image.FromHbitmap(hBitmap);
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private static readonly HashSet<string> ExcludedWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "CEF-OSC-WIDGET",
        "NVIDIA GeForce Overlay"
    };

    private static List<DetectedWindowRect> EnumerateVisibleWindows(IntPtr ignoreHwnd)
    {
        var list = new List<DetectedWindowRect>();
        EnumWindows((hWnd, _) =>
        {
            if (hWnd == ignoreHwnd || !IsWindowVisible(hWnd) || IsIconic(hWnd))
                return true;

            // Skip click-through transparent overlays (e.g. NVIDIA GeForce Overlay, Discord/GameBar HUDs) and tool windows
            long exStyle = GetWindowLongPtrW(hWnd, -20 /* GWL_EXSTYLE */).ToInt64();
            if ((exStyle & 0x00000020L /* WS_EX_TRANSPARENT */) != 0 ||
                (exStyle & 0x08000000L /* WS_EX_NOACTIVATE */) != 0)
                return true;

            var clsSb = new System.Text.StringBuilder(64);
            GetClassNameW(hWnd, clsSb, clsSb.Capacity);
            string clsName = clsSb.ToString();
            if (ExcludedWindowClasses.Contains(clsName))
                return true;

            if (DwmGetWindowAttribute(hWnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (DwmGetWindowAttribute(hWnd, 9, out RECT rect, Marshal.SizeOf<RECT>()) != 0)
            {
                if (!GetWindowRect(hWnd, out rect))
                    return true;
            }

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w < 48 || h < 48)
                return true;

            var sb = new System.Text.StringBuilder(128);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (ExcludedWindowClasses.Contains(title))
                return true;

            list.Add(new DetectedWindowRect(hWnd, new RectInt32(rect.Left, rect.Top, w, h), title));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public void Dispose()
    {
        SetHotkeyEnabled(false);
        EnsureTrayIcon(false);
        if (_origWndProc != IntPtr.Zero && _hwnd != IntPtr.Zero)
        {
            SetWindowLongPtrW(_hwnd, GWLP_WNDPROC, _origWndProc);
            _origWndProc = IntPtr.Zero;
        }
        if (_hTrayIcon != IntPtr.Zero)
        {
            DestroyIcon(_hTrayIcon);
            _hTrayIcon = IntPtr.Zero;
        }
    }

    #region Win32 Interop

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, uint nIconIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    #endregion
}
