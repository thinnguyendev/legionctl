using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;

namespace LegionCtl.Launcher;

public static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [STAThread]
    public static int Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("winui3_payload.zip");
        if (stream is null)
            return 1;

        string hash;
        using (var sha = SHA256.Create())
        {
            hash = Convert.ToHexString(sha.ComputeHash(stream))[..12].ToLowerInvariant();
        }
        stream.Position = 0;

        string rootCache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "legionctl",
            "winui3-runtime");

        string targetDir = Path.Combine(rootCache, $"v0.4.2-{hash}");
        string readyFile = Path.Combine(targetDir, ".ready");
        string hostExe = Path.Combine(targetDir, "legionctl-winui.exe");

        if (!File.Exists(readyFile) || !File.Exists(hostExe))
        {
            Directory.CreateDirectory(rootCache);

            // Clean up older cached versions quietly
            try
            {
                foreach (var oldDir in Directory.GetDirectories(rootCache))
                {
                    if (!string.Equals(oldDir, targetDir, StringComparison.OrdinalIgnoreCase))
                    {
                        try { Directory.Delete(oldDir, true); } catch { }
                    }
                }
            }
            catch { }

            Directory.CreateDirectory(targetDir);
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                archive.ExtractToDirectory(targetDir, overwriteFiles: true);
            }
            File.WriteAllText(readyFile, hash);
        }

        bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        bool skipElevate = args.Any(a =>
            a.Equals("--no-elevate", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--elevated", StringComparison.OrdinalIgnoreCase));

        string joinedArgs = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));

        if (!isAdmin && !skipElevate)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = hostExe,
                    Arguments = string.IsNullOrEmpty(joinedArgs) ? "--elevated" : $"--elevated {joinedArgs}",
                    WorkingDirectory = targetDir,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                return 0;
            }
            catch
            {
                // User declined UAC -> fall through and open in standard mode so non-admin features still work
                joinedArgs = string.IsNullOrEmpty(joinedArgs) ? "--no-elevate" : $"--no-elevate {joinedArgs}";
            }
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = hostExe,
            Arguments = joinedArgs,
            WorkingDirectory = targetDir,
            UseShellExecute = false
        });
        return 0;
    }
}
