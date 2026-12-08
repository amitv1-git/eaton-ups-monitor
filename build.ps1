# Builds the UPS tools with the C# compiler that ships with Windows (.NET Framework 4.x).
# No SDK or install needed. Output goes to .\bin
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$bin  = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null

$common = @('src\HidNative.cs', 'src\UsageNames.cs', 'src\UpsDevice.cs') | ForEach-Object { Join-Path $root $_ }

function Invoke-Csc([string]$target, [string]$out, [string[]]$sources, [string[]]$extra) {
    $cscArgs = @('/nologo', '/optimize+', '/codepage:65001', '/platform:anycpu', "/target:$target", "/out:$out") + $extra + $sources
    & $csc @cscArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $out" }
    Write-Host "Built $out"
}

Invoke-Csc 'exe' (Join-Path $bin 'UpsProbe.exe') ($common + (Join-Path $root 'src\ProbeProgram.cs')) @()

$app = @('src\MonitorApp.cs', 'src\ControlsPanel.cs', 'src\VoltageLog.cs', 'src\Sqlite.cs', 'src\Telegram.cs',
         'src\HomeKit\HapCrypto.cs', 'src\HomeKit\HapModel.cs', 'src\HomeKit\HapServer.cs', 'src\HomeKit\DnsSd.cs',
         'src\HomeKit\HomeKitUps.cs', 'src\HomeKit\QrCode.cs') | ForEach-Object { Join-Path $root $_ }
Invoke-Csc 'winexe' (Join-Path $bin 'UpsMonitor.exe') ($common + $app) @('/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
    '/r:System.Security.dll', '/r:System.Web.Extensions.dll', '/r:System.Numerics.dll')
