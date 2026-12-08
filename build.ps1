# Builds the UPS tools with the C# compiler that ships with Windows (.NET Framework 4.x).
# No SDK or install needed. Output goes to .\bin (or -Out <folder>).
param([string]$Out)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$bin  = if ($Out) { $Out } else { Join-Path $root 'bin' }
$obj  = Join-Path $bin 'obj'
New-Item -ItemType Directory -Force $bin, $obj | Out-Null

$common = @('src\HidNative.cs', 'src\UsageNames.cs', 'src\UpsDevice.cs') | ForEach-Object { Join-Path $root $_ }

function Invoke-Csc([string]$target, [string]$out, [string[]]$sources, [string[]]$extra) {
    $cscArgs = @('/nologo', '/optimize+', '/codepage:65001', '/platform:anycpu', "/target:$target", "/out:$out") + $extra + $sources
    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $out" }
    Write-Host "Built $out"
}

# App icon (all sizes), drawn by src\AppIcon.cs.
$icon = Join-Path $obj 'app.ico'
Invoke-Csc 'exe' (Join-Path $obj 'IconGen.exe') @((Join-Path $root 'src\AppIcon.cs'), (Join-Path $root 'src\IconGen.cs')) @('/r:System.Drawing.dll')
& (Join-Path $obj 'IconGen.exe') $icon
if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed' }

Invoke-Csc 'exe' (Join-Path $bin 'UpsProbe.exe') ($common + (Join-Path $root 'src\ProbeProgram.cs')) @("/win32icon:$icon")

$app = @('src\AppInfo.cs', 'src\MonitorApp.cs', 'src\Engine.cs', 'src\Service.cs', 'src\Secrets.cs', 'src\AppIcon.cs',
         'src\ControlsPanel.cs', 'src\VoltageLog.cs', 'src\Sqlite.cs', 'src\Telegram.cs', 'src\NutServer.cs',
         'src\HomeKit\HapCrypto.cs', 'src\HomeKit\HapModel.cs', 'src\HomeKit\HapServer.cs', 'src\HomeKit\DnsSd.cs',
         'src\HomeKit\HomeKitUps.cs', 'src\HomeKit\QrCode.cs') | ForEach-Object { Join-Path $root $_ }
Invoke-Csc 'winexe' (Join-Path $bin 'UpsMonitor.exe') ($common + $app) @('/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
    '/r:System.Security.dll', '/r:System.Web.Extensions.dll', '/r:System.Numerics.dll', '/r:System.ServiceProcess.dll', '/r:System.Core.dll',
    "/win32icon:$icon", "/resource:$icon,app.ico")

# Single-file installer: the program files are embedded as resources named payload.<file>.
# It asks for administrator rights (it installs to Program Files and sets up the service).
$payload = @((Join-Path $bin 'UpsMonitor.exe'), (Join-Path $bin 'UpsProbe.exe'), (Join-Path $root 'README.md'),
             (Join-Path $root 'LICENSE'), (Join-Path $root 'switch-to-hid-driver.ps1')) |
    ForEach-Object { "/resource:$_,payload.$(Split-Path $_ -Leaf)" }
Invoke-Csc 'winexe' (Join-Path $bin 'Setup.exe') ($common + @((Join-Path $root 'src\AppInfo.cs'), (Join-Path $root 'src\Setup.cs'))) (
    @('/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.ServiceProcess.dll',
      "/win32icon:$icon", "/win32manifest:$(Join-Path $root 'src\Setup.manifest')") + $payload)
