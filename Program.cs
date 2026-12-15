using System.Diagnostics;
using System.Runtime.InteropServices;
using LegionCtl.Hardware;

namespace LegionCtl;

public static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static readonly uint WmShowExistingInstance = RegisterWindowMessageW("LegionCtl_ShowExistingInstance_Msg");
    public static bool StartMinimized { get; private set; }
    public static bool IsBootLaunch { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        StartMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        IsBootLaunch = StartMinimized || args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));

        bool skipElevate = args.Any(a =>
            a.Equals("--no-elevate", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--elevated", StringComparison.OrdinalIgnoreCase));

        if (!skipElevate && !ElevationHelper.IsAdministrator())
        {
            string forwardArgs = "--elevated" + (StartMinimized ? " --minimized" : "");
            if (ElevationHelper.TryRestartAsAdministrator(forwardArgs))
                return 0;
        }

        bool allowMulti = args.Any(a => a.Equals("--allow-multi", StringComparison.OrdinalIgnoreCase));
        using var mutex = new Mutex(true, @"Local\LegionCtl_Fluent2_SingleInstance", out bool createdNew);
        if (!createdNew && !allowMulti)
        {
            try
            {
                // Broadcast message so even if existing instance is hidden in System Tray, it restores cleanly
                PostMessageW(new IntPtr(0xFFFF), WmShowExistingInstance, IntPtr.Zero, IntPtr.Zero);

                var currentId = Environment.ProcessId;
                foreach (var proc in Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName))
                {
                    if (proc.Id != currentId && proc.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(proc.MainWindowHandle, 9);
                        SetForegroundWindow(proc.MainWindowHandle);
                        break;
                    }
                }
            }
            catch { }
            return 0;
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
