# Compiles TaskbarDrawer.exe with the C# compiler that ships with .NET Framework 4.8
# (part of every Windows 10/11 install). No SDK or download needed.
$ErrorActionPreference = 'Stop'
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$fw\csc.exe")) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
if (-not (Test-Path "$fw\csc.exe")) { throw ".NET Framework 4.x compiler not found under $env:WINDIR\Microsoft.NET" }

$src = Join-Path $PSScriptRoot 'src'
$out = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $out | Out-Null

$refs = @("$fw\WPF\PresentationFramework.dll", "$fw\WPF\PresentationCore.dll", "$fw\WPF\WindowsBase.dll",
          "$fw\System.Xaml.dll", "$fw\WPF\UIAutomationClient.dll", "$fw\WPF\UIAutomationTypes.dll",
          "System.Drawing.dll", "System.Windows.Forms.dll", "Microsoft.VisualBasic.dll", "Microsoft.CSharp.dll", "System.Core.dll", "System.Web.Extensions.dll") | ForEach-Object { "/r:$_" }

& "$fw\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu `
    "/out:$out\TaskbarDrawer.exe" "/win32manifest:$src\app.manifest" "/win32icon:$src\TaskbarDrawer.ico" `
    "/res:$src\TaskbarDrawer.ico,TaskbarDrawer.ico" "/res:$src\SettingsStyles.xaml,SettingsStyles.xaml" `
    $refs "$src\TaskbarDrawer.cs" "$src\SettingsWindow.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)" }
Copy-Item "$src\TaskbarDrawer.exe.config" $out -Force
Write-Host "Built $out\TaskbarDrawer.exe"
