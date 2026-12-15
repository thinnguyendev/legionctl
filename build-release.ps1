$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Remove-Item -Recurse -Force "$root\dist" -ErrorAction SilentlyContinue

Write-Host "[1/3] Publishing pure CLI (legionctl.exe)..."
dotnet publish "$root\LegionCtl.Cli\LegionCtl.Cli.csproj" -c Release -r win-x64 -o "$root\dist\cli"

Write-Host "[2/3] Publishing WinUI 3 host..."
dotnet publish "$root\LegionCtl.csproj" -c Release -r win-x64 -o "$root\dist\winui3-host"

$skipPrefixes = @(
    "Microsoft.ML.OnnxRuntime",
    "Microsoft.Web.WebView2",
    "WebView2Loader",
    "Microsoft.Windows.AI.",
    "Microsoft.Windows.Widgets."
)

Get-ChildItem -Recurse "$root\dist\winui3-host" -File | ForEach-Object {
    $fn = $_.Name
    if ($fn.EndsWith(".pdb")) {
        Remove-Item -Force $_.FullName
        return
    }
    foreach ($p in $skipPrefixes) {
        if ($fn.StartsWith($p, [System.StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -Force $_.FullName
            return
        }
    }
}

$zipPath = "$root\LegionCtl.Launcher\payload.zip"
Remove-Item -Force $zipPath -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory("$root\dist\winui3-host", $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "[3/3] Building single-file WinUI 3 executable (legionctl-gui.exe)..."
dotnet publish "$root\LegionCtl.Launcher\LegionCtl.Launcher.csproj" -c Release -r win-x64 -o "$root\dist\gui"
Remove-Item -Force $zipPath -ErrorAction SilentlyContinue

Get-Item "$root\dist\cli\legionctl.exe", "$root\dist\gui\legionctl-gui.exe" | Select-Object FullName, Length
