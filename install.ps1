# Builds BatteryBar.exe, copies it to %LOCALAPPDATA%\Programs\BatteryBar, registers it to start with Windows and launches it.
# Running it again updates an existing installation. To remove it, use uninstall.ps1.
$ErrorActionPreference = 'Stop'
$dest = Join-Path $env:LOCALAPPDATA 'Programs\BatteryBar'
$exe = Join-Path $dest 'BatteryBar.exe'
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

# Close the running instance so the .exe can be replaced.
Get-Process BatteryBar -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

& (Join-Path $PSScriptRoot 'build.ps1')
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'bin\BatteryBar.exe') $exe -Force
Set-ItemProperty -Path $run -Name 'BatteryBar' -Value "`"$exe`""
Start-Process $exe
Write-Host "Installed to $exe (starts with Windows)."
