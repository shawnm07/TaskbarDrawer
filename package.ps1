# Builds the release in dist\, with and without AppGroup. Nothing from your own install goes in it.
#   TaskbarDrawer.exe                  installs itself when run
#   TaskbarDrawer-x.y.z.zip            the same, zipped
#   TaskbarDrawer-x.y.z-with-AppGroup.zip   also installs AppGroup, for groups of apps
param([switch]$NoAppGroup)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1')

$exe = Join-Path $PSScriptRoot 'bin\TaskbarDrawer.exe'
$v = [Reflection.AssemblyName]::GetAssemblyName($exe).Version
$name = "TaskbarDrawer-$($v.Major).$($v.Minor).$($v.Build)"
$dist = Join-Path $PSScriptRoot 'dist'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

function Package($exe, $name, $readme) {
    $stage = Join-Path $dist $name
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item $exe $stage
    Copy-Item (Join-Path $PSScriptRoot $readme) (Join-Path $stage 'Start here.txt')
    foreach ($f in 'LICENSE', 'CREDITS.md') { Copy-Item (Join-Path $PSScriptRoot $f) $stage }
    Compress-Archive -Path $stage -DestinationPath "$stage.zip" # as a folder, so extracting it doesn't scatter files
    Remove-Item $stage -Recurse
    Write-Host "Packaged $stage.zip"
}

Package $exe $name 'docs\start-here.txt'
# The program on its own. A fixed name keeps its download link the same every release.
Copy-Item $exe $dist

if (-not $NoAppGroup) {
    & (Join-Path $PSScriptRoot 'appgroup.ps1')
    & (Join-Path $PSScriptRoot 'build.ps1') -AppGroup (Join-Path $PSScriptRoot 'bin\AppGroup.zip')
    Package (Join-Path $PSScriptRoot 'bin\with-appgroup\TaskbarDrawer.exe') "$name-with-AppGroup" 'docs\start-here-appgroup.txt'
}
