# Compiles TaskbarDrawer.exe with Microsoft's C# compiler, against the .NET Framework 4.8 that's part of Windows.
# The compiler is downloaded from nuget.org the first time (23 MB, checked against the hash below) and kept in bin\compiler.
# It's always the same version and leaves out the time, so the same source gives the same TaskbarDrawer.exe, byte for byte.
# (The one that comes with Windows would do too, but it's from 2012, and antivirus programs distrust what it makes.)
# -AppGroup bin\AppGroup.zip also builds bin\with-appgroup\TaskbarDrawer.exe, which installs both.
param([string]$AppGroup)
$ErrorActionPreference = 'Stop'
$version = '5.13.0'
$sha256  = '972D6829F790377DE74906976FCCB1B4BC360C14EA450C0EFF8C72D4E0398A6C'

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$fw\WPF")) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
if (-not (Test-Path "$fw\WPF")) { throw ".NET Framework 4.x not found under $env:WINDIR\Microsoft.NET" }

$src = Join-Path $PSScriptRoot 'src'
$out = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $out | Out-Null

$compiler = Join-Path $out "compiler\$version"
$csc = Join-Path $compiler 'tasks\net472\csc.exe'
if (-not (Test-Path $csc)) {
    $zip = Join-Path $out 'compiler.zip'
    Write-Host "Downloading Microsoft's C# compiler $version"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    (New-Object Net.WebClient).DownloadFile("https://api.nuget.org/v3-flatcontainer/microsoft.net.compilers.toolset/$version/microsoft.net.compilers.toolset.$version.nupkg", $zip)
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sha256) { Remove-Item $zip; throw "The compiler that was downloaded isn't the expected one" }
    if (Test-Path $compiler) { Remove-Item $compiler -Recurse -Force } # half extracted
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $compiler)
    Remove-Item $zip
}

$refs = 'mscorlib', 'System', 'System.Core', 'System.Xml', 'System.Drawing', 'System.Windows.Forms', 'System.Web.Extensions', 'System.IO.Compression',
        'System.Xaml', 'Microsoft.CSharp', 'Microsoft.VisualBasic', 'WPF\PresentationFramework', 'WPF\PresentationCore', 'WPF\WindowsBase',
        'WPF\UIAutomationClient', 'WPF\UIAutomationTypes' | ForEach-Object { "/r:$fw\$_.dll" }

function Compile($to, $extra) {
    & $csc /nologo /noconfig /nostdlib+ /target:winexe /optimize+ /deterministic+ /debug- /langversion:5 /platform:anycpu "/pathmap:$PSScriptRoot=." `
        "/out:$to" "/win32manifest:$src\app.manifest" "/win32icon:$src\TaskbarDrawer.ico" `
        "/res:$src\TaskbarDrawer.ico,TaskbarDrawer.ico" "/res:$src\SettingsStyles.xaml,SettingsStyles.xaml" "/res:$PSScriptRoot\settings.ini,settings.ini" `
        $extra $refs "$src\TaskbarDrawer.cs" "$src\SettingsWindow.cs" "$src\Setup.cs"
    if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)" }
}

Compile "$out\TaskbarDrawer.exe" @()
Copy-Item "$src\TaskbarDrawer.exe.config" $out -Force
Write-Host "Built $out\TaskbarDrawer.exe"

if ($AppGroup) {
    $both = Join-Path $out 'with-appgroup'
    New-Item -ItemType Directory -Force $both | Out-Null
    Compile "$both\TaskbarDrawer.exe" @("/res:$AppGroup,AppGroup.zip", "/res:$out\TaskbarDrawer.exe,TaskbarDrawer.exe")
    Write-Host "Built $both\TaskbarDrawer.exe"
}
