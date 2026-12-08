# Strips the Windows 11 taskbar down to Start + pinned/open apps + tray, using only the
# official per-user settings (no patching), so it survives updates and works on any Win11 PC.
#   .\clean-taskbar.ps1                      hide Search, Task View, Widgets, Chat, Copilot
#   .\clean-taskbar.ps1 -ThumbnailDelayMs 900  also slow down window-preview thumbnails
#   .\clean-taskbar.ps1 -Undo                 restore what was there before
param([switch]$Undo, [int]$ThumbnailDelayMs = -1, [switch]$NoRestart)
$ErrorActionPreference = 'Stop'

$adv    = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced'
$search = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Search'
$backupDir = Join-Path $env:LOCALAPPDATA 'TaskbarDrawer'
$backup    = Join-Path $backupDir 'taskbar-backup.json'

$targets = @(
    @{ Path = $search; Name = 'SearchboxTaskbarMode'; Value = 0; What = 'Search box/icon' },
    @{ Path = $adv;    Name = 'ShowTaskViewButton';   Value = 0; What = 'Task View button' },
    @{ Path = $adv;    Name = 'TaskbarDa';            Value = 0; What = 'Widgets' },
    @{ Path = $adv;    Name = 'TaskbarMn';            Value = 0; What = 'Chat (older builds)' },
    @{ Path = $adv;    Name = 'ShowCopilotButton';    Value = 0; What = 'Copilot button' }
)
if ($ThumbnailDelayMs -ge 0) {
    $targets += @{ Path = $adv; Name = 'ExtendedUIHoverTime'; Value = $ThumbnailDelayMs; What = "Thumbnail delay ($ThumbnailDelayMs ms)" }
}

function Get-Val($p, $n) { (Get-ItemProperty -Path $p -Name $n -ErrorAction SilentlyContinue).$n }

if ($Undo) {
    if (-not (Test-Path $backup)) { Write-Host 'No backup found; nothing to undo.'; return }
    foreach ($e in (Get-Content $backup -Raw | ConvertFrom-Json)) {
        try {
            if ($null -eq $e.Value) { Remove-ItemProperty -Path $e.Path -Name $e.Name -ErrorAction SilentlyContinue }
            else { Set-ItemProperty -Path $e.Path -Name $e.Name -Value ([int]$e.Value) -Type DWord }
            Write-Host "Restored $($e.Name)"
        } catch { Write-Warning "Could not restore $($e.Name): $($_.Exception.Message)" }
    }
    Remove-Item $backup
} else {
    if (-not (Test-Path $backup)) {
        New-Item -ItemType Directory -Force $backupDir | Out-Null
        $targets | ForEach-Object { [pscustomobject]@{ Path = $_.Path; Name = $_.Name; Value = (Get-Val $_.Path $_.Name) } } |
            ConvertTo-Json | Set-Content $backup
    }
    foreach ($t in $targets) {
        try {
            if (-not (Test-Path $t.Path)) { New-Item -Path $t.Path -Force | Out-Null }
            Set-ItemProperty -Path $t.Path -Name $t.Name -Value $t.Value -Type DWord
            Write-Host "OK   $($t.What)"
        } catch {
            # Recent builds protect TaskbarDa; the Settings toggle still works.
            Write-Warning "$($t.What): blocked by Windows. Turn it off in Settings > Personalization > Taskbar."
        }
    }
}

if (-not $NoRestart) {
    Stop-Process -Name explorer -Force
    Start-Sleep -Seconds 2
    if (-not (Get-Process explorer -ErrorAction SilentlyContinue)) { Start-Process explorer.exe }
}
