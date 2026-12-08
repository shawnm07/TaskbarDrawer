# Installs TaskbarDrawer to %LOCALAPPDATA%\TaskbarDrawer, starts it, and runs it at sign-in.
# Uses the TaskbarDrawer.exe next to this script (a release zip), or builds it from src (a source checkout).
# Re-running upgrades the program and keeps your settings.ini, Items folder and order.
param([switch]$NoStart, [switch]$NoStartup)
$ErrorActionPreference = 'Stop'

$os = [Environment]::OSVersion.Version
if ($os.Major -lt 10 -or $os.Build -lt 17763) { throw "TaskbarDrawer needs Windows 10 1809 or later. This is build $($os.Build)." }
if ($os.Build -lt 22000) { Write-Warning 'TaskbarDrawer is built and tested on Windows 11. On Windows 10 some features may not work.' }
$net = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release
if (-not $net -or $net -lt 528040) { throw 'TaskbarDrawer needs .NET Framework 4.8, available from Windows Update or Microsoft.' }

$from = $PSScriptRoot
if (-not (Test-Path (Join-Path $from 'TaskbarDrawer.exe'))) {
    & (Join-Path $PSScriptRoot 'build.ps1')
    $from = Join-Path $PSScriptRoot 'bin'
}

$dest = Join-Path $env:LOCALAPPDATA 'TaskbarDrawer'
$exe  = Join-Path $dest 'TaskbarDrawer.exe'
$items = Join-Path $dest 'Items'
New-Item -ItemType Directory -Force $dest, $items | Out-Null

$firstInstall = -not (Test-Path $exe)
if (Test-Path $exe) {
    Start-Process $exe -ArgumentList '--exit' -Wait
    Start-Sleep -Milliseconds 600
}
Get-Process TaskbarDrawer -ErrorAction SilentlyContinue | Stop-Process -Force

Copy-Item (Join-Path $from 'TaskbarDrawer.exe'), (Join-Path $from 'TaskbarDrawer.exe.config') $dest -Force
Get-ChildItem $dest -File | Unblock-File
if (-not (Test-Path (Join-Path $dest 'settings.ini'))) { Copy-Item (Join-Path $PSScriptRoot 'settings.ini') $dest }

$ws = New-Object -ComObject WScript.Shell
function New-Link($path) {
    $lnk = $ws.CreateShortcut($path)
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $dest
    $lnk.Description = 'Hover the taskbar to reveal a second row of apps and AppGroup groups'
    $lnk.Save()
}

# TaskbarDrawer starts out in its own drawer, where clicking it opens Settings. Only on a first install,
# so an upgrade doesn't bring it back after you've removed it.
if ($firstInstall) { New-Link (Join-Path $items 'TaskbarDrawer.lnk') }

# An upgrade keeps the choice made in Settings > Start at sign-in.
$startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'TaskbarDrawer.lnk'
if (-not $NoStartup -and ($firstInstall -or (Test-Path $startup))) { New-Link $startup }

if (-not $NoStart) { Start-Process $exe }
Write-Host "Installed to $dest (starts at sign-in)."
Write-Host "Hover the apps on your taskbar to open the drawer. Drag apps onto it to add them."
