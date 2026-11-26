# Builds BatteryBar.exe with the C# compiler included in Windows (.NET Framework 4.8). Nothing to install.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$out = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $out | Out-Null

$ico = Join-Path $root 'res\app.ico'
if (-not (Test-Path $ico)) { & (Join-Path $root 'tools\make-icon.ps1') -Out $ico }

$src = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    "/out:$(Join-Path $out 'BatteryBar.exe')" `
    "/win32manifest:$(Join-Path $root 'src\app.manifest')" `
    "/win32icon:$ico" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    $src
if ($LASTEXITCODE -ne 0) { throw "Falló la compilación" }
Write-Host "OK -> $(Join-Path $out 'BatteryBar.exe')"
