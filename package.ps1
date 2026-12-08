# Builds a release zip in dist\: the program, its installer and docs. Nothing from your own install goes in it.
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1')

$exe = Join-Path $PSScriptRoot 'bin\TaskbarDrawer.exe'
$v = [Reflection.AssemblyName]::GetAssemblyName($exe).Version
$name = "TaskbarDrawer-$($v.Major).$($v.Minor).$($v.Build)"
$dist = Join-Path $PSScriptRoot 'dist'
$stage = Join-Path $dist $name
$zip = "$stage.zip"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

Copy-Item $exe, "$exe.config" $stage
foreach ($f in 'settings.ini', 'install.cmd', 'install.ps1', 'uninstall.ps1', 'clean-taskbar.ps1', 'README.md', 'LICENSE', 'CREDITS.md') {
    Copy-Item (Join-Path $PSScriptRoot $f) $stage
}
Compress-Archive -Path "$stage\*" -DestinationPath $zip
Write-Host "Packaged $zip"
