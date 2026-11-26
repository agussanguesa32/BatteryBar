# Builds everything needed for a GitHub release into dist\:
#   BatteryBar-Setup-<version>.exe   installer (Inno Setup)
#   BatteryBar-<version>-portable.exe the app alone, no install
#   SHA256SUMS.txt                    checksums to paste into the release notes
# The version comes from src\AssemblyInfo.cs (AssemblyInformationalVersion).
# Requires Inno Setup 6 (winget install JRSoftware.InnoSetup).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

$info = Get-Content (Join-Path $root 'src\AssemblyInfo.cs') -Raw
if ($info -notmatch 'AssemblyInformationalVersion\("([^"]+)"\)') { throw 'Version not found in src\AssemblyInfo.cs' }
$version = $Matches[1]

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup' }

& (Join-Path $root 'build.ps1')

$dist = Join-Path $root 'dist'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory $dist | Out-Null

& $iscc /Q "/DAppVersion=$version" (Join-Path $root 'installer\BatteryBar.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

Copy-Item (Join-Path $root 'bin\BatteryBar.exe') (Join-Path $dist "BatteryBar-$version-portable.exe")

$sums = Get-ChildItem $dist -Filter *.exe | ForEach-Object { "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name }
$sums | Set-Content (Join-Path $dist 'SHA256SUMS.txt')

Write-Host "Release $version ready in $dist"
Get-ChildItem $dist | ForEach-Object { Write-Host ("  {0,-36} {1,8:N0} KB" -f $_.Name, ($_.Length / 1KB)) }
