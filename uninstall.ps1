# Stops TaskbarDrawer and removes it from sign-in. -RemoveData also deletes settings and Items.
param([switch]$RemoveData)
$dest = Join-Path $env:LOCALAPPDATA 'TaskbarDrawer'
$exe  = Join-Path $dest 'TaskbarDrawer.exe'
if (Test-Path $exe) { Start-Process $exe -ArgumentList '--exit' -Wait; Start-Sleep -Milliseconds 600 }
Get-Process TaskbarDrawer -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath('Startup')) 'TaskbarDrawer.lnk') -ErrorAction SilentlyContinue
if ($RemoveData) { Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue; Write-Host "Removed $dest" }
else { Remove-Item $exe, "$exe.config" -ErrorAction SilentlyContinue; Write-Host "Uninstalled. Settings and Items kept in $dest" }
