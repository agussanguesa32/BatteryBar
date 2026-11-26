# Completely removes BatteryBar from this PC:
#   - closes the running app
#   - removes it from startup (HKCU\...\Run)
#   - deletes the installed program (%LOCALAPPDATA%\Programs\BatteryBar)
#   - deletes app data / error log (%LOCALAPPDATA%\BatteryBar) and settings (HKCU\Software\BatteryBar)
#   - deletes the tray icon entries Windows stored for it (HKCU\Control Panel\NotifyIconSettings)
# The source code (this repository) is not touched.
$ErrorActionPreference = 'Continue'
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\BatteryBar'
$dataDir = Join-Path $env:LOCALAPPDATA 'BatteryBar'
$exeName = '\Programs\BatteryBar\BatteryBar.exe'

function Step($text) { Write-Host "- $text" }

$procs = Get-Process BatteryBar -ErrorAction SilentlyContinue
if ($procs) {
    $procs | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    Step 'Closed the running app'
}

$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (Get-ItemProperty -Path $run -Name 'BatteryBar' -ErrorAction SilentlyContinue) {
    Remove-ItemProperty -Path $run -Name 'BatteryBar'
    Step 'Removed from startup'
}

$approved = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
if (Get-ItemProperty -Path $approved -Name 'BatteryBar' -ErrorAction SilentlyContinue) {
    Remove-ItemProperty -Path $approved -Name 'BatteryBar'
}

foreach ($dir in $installDir, $dataDir) {
    if (Test-Path $dir) {
        Remove-Item $dir -Recurse -Force
        Step "Deleted $dir"
    }
}

if (Test-Path 'HKCU:\Software\BatteryBar') {
    Remove-Item 'HKCU:\Software\BatteryBar' -Recurse -Force
    Step 'Deleted settings (HKCU\Software\BatteryBar)'
}

$icons = 'HKCU:\Control Panel\NotifyIconSettings'
$removed = 0
if (Test-Path $icons) {
    Get-ChildItem $icons | ForEach-Object {
        $path = (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).ExecutablePath
        if ($path -and $path.EndsWith($exeName, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item $_.PSPath -Recurse -Force
            $removed++
        }
    }
}
if ($removed -gt 0) { Step "Removed $removed tray icon entr$(if ($removed -eq 1) { 'y' } else { 'ies' })" }

Write-Host 'BatteryBar has been uninstalled.'
