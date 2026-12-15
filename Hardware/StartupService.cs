using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace LegionCtl.Hardware;

public static class StartupService
{
    public const string TaskName = "LegionControl_AutoStart";
    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "LegionControl";

    private static string SystemTaskFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks", TaskName);

    public static bool IsScheduledTaskInstalled()
    {
        try
        {
            return File.Exists(SystemTaskFilePath);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsRegistryRunInstalled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsAutoStartEnabled() => IsScheduledTaskInstalled() || IsRegistryRunInstalled();

    public static void SetAutoStart(bool enabled, bool startMinimized)
    {
        string exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi.");

        // Always clean up HKCU Run key first to avoid duplicate launches
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, true);
            key?.DeleteValue(RunValueName, false);
        }
        catch { }

        if (!enabled)
        {
            if (IsScheduledTaskInstalled())
            {
                if (!ElevationHelper.IsAdministrator())
                    throw new UnauthorizedAccessException("Cần quyền Administrator để gỡ tác vụ khởi động cao quyền (Task Scheduler).");

                RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            }
            return;
        }

        if (ElevationHelper.IsAdministrator())
        {
            string userId = WindowsIdentity.GetCurrent().Name;
            string args = startMinimized ? "--elevated --minimized" : "--elevated";
            string workDir = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory;

            string xml = $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <RegistrationInfo>
                    <Description>Legion Control auto-start at user logon with Administrator privileges</Description>
                  </RegistrationInfo>
                  <Triggers>
                    <LogonTrigger>
                      <Enabled>true</Enabled>
                      <UserId>{SecurityElement.Escape(userId)}</UserId>
                    </LogonTrigger>
                  </Triggers>
                  <Principals>
                    <Principal id="Author">
                      <UserId>{SecurityElement.Escape(userId)}</UserId>
                      <LogonType>InteractiveToken</LogonType>
                      <RunLevel>HighestAvailable</RunLevel>
                    </Principal>
                  </Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <AllowHardTerminate>true</AllowHardTerminate>
                    <StartWhenAvailable>true</StartWhenAvailable>
                    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                    <AllowStartOnDemand>true</AllowStartOnDemand>
                    <Enabled>true</Enabled>
                    <Hidden>false</Hidden>
                    <RunOnlyIfIdle>false</RunOnlyIfIdle>
                    <WakeToRun>false</WakeToRun>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Priority>5</Priority>
                  </Settings>
                  <Actions Context="Author">
                    <Exec>
                      <Command>{SecurityElement.Escape(exePath)}</Command>
                      <Arguments>{SecurityElement.Escape(args)}</Arguments>
                      <WorkingDirectory>{SecurityElement.Escape(workDir)}</WorkingDirectory>
                    </Exec>
                  </Actions>
                </Task>
                """;

            string tempXml = Path.Combine(Path.GetTempPath(), $"legionctl_task_{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(tempXml, xml, Encoding.Unicode);
                RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");
            }
            finally
            {
                try { File.Delete(tempXml); } catch { }
            }
        }
        else
        {
            // Fallback when running without Administrator privileges
            string cmd = $"\"{exePath}\" --no-elevate{(startMinimized ? " --minimized" : "")}";
            using var key = Registry.CurrentUser.CreateSubKey(RunRegKey);
            key?.SetValue(RunValueName, cmd, RegistryValueKind.String);
        }
    }

    private static void RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Không thể chạy schtasks.exe");
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Task Scheduler lỗi: {stderr.Trim()}");
    }
}
