# Switches the Eaton UPS (USB VID 0463 / PID FFFF) from Eaton's libusb0 driver
# (oem2.inf = etn_libusb0.inf) to the built-in Windows HID driver.
# Run from an elevated (Administrator) PowerShell.

$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script from an Administrator PowerShell.' }

# Find the published name of Eaton's libusb0 package (oem2.inf at time of writing)
$pkg = (pnputil /enum-drivers | Out-String) -split "(\r?\n){2,}" |
    Where-Object { $_ -match 'etn_libusb0\.inf' } |
    ForEach-Object { if ($_ -match 'Published Name:\s+(\S+)') { $Matches[1] } } |
    Select-Object -First 1

if ($pkg) {
    Write-Host "Removing Eaton libusb0 driver package $pkg ..."
    pnputil /delete-driver $pkg /uninstall /force
} else {
    Write-Host 'Eaton libusb0 driver package not found (already removed?).'
}

Write-Host 'Rescanning devices ...'
pnputil /scan-devices
Start-Sleep -Seconds 5

Get-PnpDevice -PresentOnly |
    Where-Object { $_.InstanceId -match 'VID_0463' -or $_.FriendlyName -match 'UPS|Battery' } |
    Format-Table Status, Class, FriendlyName, InstanceId -AutoSize
