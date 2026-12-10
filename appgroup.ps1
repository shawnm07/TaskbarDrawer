# Builds the AppGroup fork that goes in the "with AppGroup" package: bin\AppGroup.zip.
# Needs git and the .NET 8 SDK or later. Done once, then reused until the commit below changes.
$ErrorActionPreference = 'Stop'
$repo    = 'https://github.com/shawnm07/AppGroup'
$commit  = '3bd53e4ad51f844b59751c15e671de15c3fdb5f0'
$version = '1.6.7' # keep in step with AppGroupSetup.Bundled in src\Setup.cs

$bin = Join-Path $PSScriptRoot 'bin'
$zip = Join-Path $bin 'AppGroup.zip'
$stamp = Join-Path $bin 'AppGroup.commit'
if ((Test-Path $zip) -and (Test-Path $stamp) -and (Get-Content $stamp) -eq $commit) { Write-Host "Using $zip"; return }

$src = Join-Path $bin 'appgroup-src'
$out = Join-Path $bin 'appgroup'
foreach ($d in $src, $out) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
New-Item -ItemType Directory -Force $bin | Out-Null

git init -q $src
git -C $src fetch -q --depth 1 $repo $commit
if ($LASTEXITCODE -ne 0) { throw "Couldn't get AppGroup from $repo" }
git -C $src checkout -q FETCH_HEAD
if ($LASTEXITCODE -ne 0) { throw "Couldn't check out AppGroup" }

dotnet publish (Join-Path $src 'AppGroup\AppGroup.csproj') -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishProfile= `
    "-p:ReleaseVersion=$version" "-p:Version=$version" "-p:AssemblyVersion=$version.0" "-p:FileVersion=$version.0" -o $out -nologo -v q -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw "AppGroup didn't build (exit code $LASTEXITCODE)" }
if ((Get-Item (Join-Path $out 'AppGroup.exe')).VersionInfo.FileVersion -ne "$version.0") { throw 'AppGroup built with the wrong version' }
Get-ChildItem $out -Recurse -Filter *.pdb | Remove-Item
Copy-Item (Join-Path $src 'LICENSE') (Join-Path $out 'LICENSE.txt')

if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($out, $zip, 'Optimal', $false)
Set-Content $stamp $commit
Write-Host "Built $zip"
