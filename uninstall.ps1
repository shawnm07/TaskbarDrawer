# Stops TaskbarDrawer and removes it from sign-in. -RemoveData also deletes settings and Items.
param([switch]$RemoveData)
$dest = Join-Path $env:LOCALAPPDATA 'TaskbarDrawer'
$exe  = Join-Path $dest 'TaskbarDrawer.exe'
# Not waited for: a version from before 1.0.2 doesn't know this one and would keep running.
if (Test-Path $exe) { Start-Process $exe -ArgumentList '--exit' -Wait; Start-Sleep -Milliseconds 600; Start-Process $exe -ArgumentList '--restore-preview-delay'; Start-Sleep -Milliseconds 600 }
Get-Process TaskbarDrawer -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarDrawer' -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Startup')) 'TaskbarDrawer.lnk') -ErrorAction SilentlyContinue
if ($RemoveData) { Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue; Write-Host "Removed $dest" }
else { Remove-Item $exe, "$exe.config" -ErrorAction SilentlyContinue; Write-Host "Uninstalled. Settings and Items kept in $dest" }
