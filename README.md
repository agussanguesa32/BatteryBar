# BatteryBar

A tiny Windows 11 taskbar widget that shows the battery level of your wireless devices (Logitech mice, headsets and keyboards, plus any Bluetooth device that reports its battery) right next to the system tray.

![Taskbar widget](docs/widget.png)

## Why

G HUB and Windows only show battery levels inside their own windows. This widget keeps them visible on the taskbar, so you know when to charge before your mouse or headset dies mid-game.

## Features

- **Lives in the taskbar**, just left of the tray arrow: one icon and percentage per device.
- **Color-coded**: green with a ⚡ while charging, yellow at 20% or less, red at 10% or less. Devices that are off are dimmed.
- **Real-time**: updates instantly when a device connects, turns off, or starts or stops charging. It is event-driven, so it uses no CPU while idle.
- **Click for details**: a Windows 11-style panel with each device's status and the estimated hours left (as calculated by G HUB). It follows light and dark mode automatically.
- **Right-click menu**: start with Windows, open G HUB, exit.
- **Lightweight**: a single small `.exe` that uses about 40 MB of RAM. No runtime to install.
- **English and Spanish**: follows the Windows display language (Spanish for any `es-*` variant, English otherwise).

![Details panel](docs/panel.png)

## Requirements

- Windows 10 or 11
- Nothing else. [Logitech G HUB](https://www.logitechg.com/innovation/g-hub.html) is optional: when it runs, the widget uses it for the most accurate data (calibrated percentage and hours left).

## Install

Download **`BatteryBar-Setup-x.y.z.exe`** from the [Releases](https://github.com/agussanguesa32/BatteryBar/releases/latest) page and run it. No admin rights needed: it installs for your user only, in English or Spanish depending on your Windows language.

- Options: start with Windows (on by default) and a desktop shortcut.
- To uninstall: *Settings > Apps > Installed apps > BatteryBar > Uninstall*. It removes the program, its settings and its startup entry.
- Prefer not to install? Download `BatteryBar-x.y.z-portable.exe` and just run it.

> The installer isn't code-signed, so Windows SmartScreen may show "Windows protected your PC" the first time. Click *More info > Run anyway*.

## Build from source

No SDK needed: the widget builds with the C# compiler included in Windows (.NET Framework 4.8).

```powershell
git clone https://github.com/agussanguesa32/BatteryBar.git
cd BatteryBar
.\build.ps1        # builds bin\BatteryBar.exe
.\install.ps1      # builds, installs to %LOCALAPPDATA%\Programs\BatteryBar, adds it to startup and launches it
.\uninstall.ps1    # removes everything install.ps1 created
.\release.ps1      # builds dist\ (installer + portable exe + SHA256SUMS) for a GitHub release; needs Inno Setup 6
```

The version lives in `src/AssemblyInfo.cs`.

## How it works

The widget combines several sources and shows each physical device once:

| Source | Devices | Notes |
|---|---|---|
| **G HUB** (local WebSocket API, `ws://127.0.0.1:9010`) | Logitech G devices | Most accurate: calibrated %, charging state, hours left. Used whenever G HUB is running. |
| **HID++ (direct)** | Logitech mice and keyboards on LIGHTSPEED / Unifying receivers, USB cable or Bluetooth, including models G HUB doesn't handle (e.g. MX series) | Battery features `0x1004` / `0x1000` / `0x1001`. Connect, disconnect and charging changes are pushed by the receiver. |
| **Centurion (direct)** | Logitech PRO X 2 LIGHTSPEED headset | Vendor protocol on usage page `0xFFA0`. |
| **Windows Bluetooth** | Any Bluetooth device that reports its battery to Windows (the % shown in *Settings > Bluetooth & devices*) | Any brand. |

**Merging:** every device is identified by its hardware IDs (Logitech product IDs such as `046D:40BD`), so the same mouse seen through G HUB, its receiver and a USB cable appears only once. The widget picks the best available source: G HUB if it's running, otherwise whichever source has the device connected.

**Efficiency:** devices already covered by G HUB are not queried directly (the widget only listens passively). If G HUB closes, direct reading takes over immediately. Plugging or unplugging a receiver, cable or Bluetooth device triggers a rescan.

**Hide / show devices:** right-click the widget > *Dispositivos* and tick the ones you want on the taskbar. The choice is remembered.

The widget is a transparent child window of the Windows taskbar, so it moves with the tray and hides with the taskbar when you play in fullscreen.

### Not supported

Non-Logitech wireless devices that use their own USB dongle and protocol (Razer, Corsair, SteelSeries…) unless they also report their battery over Bluetooth.

## Disclaimer

This is an unofficial project, not affiliated with or endorsed by Logitech. G HUB's local API and the HID++ / Centurion protocols are undocumented and could change in future versions or firmware.

## License

[MIT](LICENSE)
