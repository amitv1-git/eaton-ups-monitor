# Eaton UPS Monitor

A small Windows monitor for an Eaton UPS connected over USB. It was built and tested on a Powerware 9130.
It reads the UPS directly through the Windows HID driver (`hid.dll`), with no Eaton software or NUT needed.

Prebuilt binaries are on the [Releases](../../releases) page.

## Screenshots

**Dashboard with input-voltage history.** Live status tiles are on top. Below them is the last hour of input voltage, showing the per-minute min–max band and the average line.

![Dashboard with input voltage chart](docs/screenshots/dashboard-voltage.png)

**Controls tab.** It has the battery self-test, the two switchable outlet groups, and whole-UPS shutdown with automatic restart.

![Controls tab](docs/screenshots/controls.png)

**Telegram alerts.** Opened with the **Telegram...** header button. It has the bot token, chat ID detection, a test message, and which events to send.

![Telegram alerts dialog](docs/screenshots/telegram.png)

**Apple Home (HomeKit).** Opened with the **HomeKit...** header button. Scan the QR code with the Home app, or type the setup code. The code and QR shown here come from a throwaway demo accessory.

![HomeKit dialog](docs/screenshots/homekit.png)

## Install

Download `Setup.exe` from the [Releases](../../releases) page and run it. It is a single file and asks for administrator rights.

- **Program:** `C:\Program Files\Eaton UPS Monitor`.
- **Data:** `C:\ProgramData\Eaton UPS Monitor`, holding the history database, settings and `ups-events.log`.
- **Windows service:** the monitoring runs as the **Eaton UPS Monitor** service (`UpsMonitor`).
  - It runs as LocalSystem and starts automatically, and Windows restarts it if it fails.
  - Power alerts, voltage history, Telegram, Apple Home and Home Assistant keep working even when nobody is signed in.
- **Tray app:** `UpsMonitor.exe` without arguments shows the dashboard and tray icon and connects to the service. It starts when anyone signs in.
  - Closing the tray icon doesn't stop the monitoring.
  - Tray notifications appear for whoever is signed in.
- Options:
  - Start menu and desktop shortcuts.
  - The tray icon at sign-in.
  - Windows Firewall rules for Apple Home and Home Assistant: TCP 51826, UDP 5353 and TCP 3493, from the local subnet only.
  - Switching the UPS to the Windows HID driver. This is only offered when the UPS isn't already on it.
- Running Setup again updates the app in place. History and settings are kept.
  If an earlier copy of UPS Monitor is found (running, or the per-user install from Setup 1.3 previews), Setup moves its history and settings, including the Telegram token and HomeKit pairing, into the data folder. It then removes that copy.
- Settings secrets (Telegram token, HomeKit keys, NUT password) are encrypted with DPAPI for the machine, so both the service and the tray app can read them. Users of the PC can open the data folder.
- To uninstall, use **Settings → Apps** (Eaton UPS Monitor). This removes the service, the firewall rules and the shortcuts, and you choose whether to keep the history and settings.
- For unattended installs, use `Setup.exe --quiet` with any of these options:
  `--dir <folder>`, `--data-dir <folder>`, `--no-service`, `--no-shortcuts`, `--desktop`, `--no-tray`, `--no-firewall`, `--driver`, `--no-launch`, `--import <old folder>` and `--log <file>`.
  To uninstall quietly, run `Setup.exe --uninstall --quiet [--delete-data]`.
- **Portable mode:** with no service installed, `UpsMonitor.exe` does the monitoring itself and keeps its data next to the exe, as before. This is how the build in `bin\` runs.

## Build

```powershell
.\build.ps1
```

This uses the C# compiler that ships with Windows (.NET Framework 4.x), so there's no SDK to install. Output goes to `bin\`, including `Setup.exe`, the installer with the program files embedded.

## Programs

- `bin\UpsMonitor.exe`: dashboard and tray icon.
  - The X button hides the window to the tray. Use **Exit** in the tray menu to quit.
  - The tray menu also has **Start with Windows**, which starts the monitor hidden in the tray.
  - It shows a notification for power failure and restore, low battery, overload, battery replacement and faults.
  - Every event is appended to `bin\ups-events.log`.
  - **Input voltage** tab: a chart for anything from the last hour up to everything stored, showing the min–max band, the average line and periods on battery.
    - Every minute is stored in a SQLite database, `bin\data\ups-history.db`, with avg/min/max input V, Hz, output V, load % and on-battery.
      The database uses Windows' built-in `winsqlite3.dll`, so nothing extra is needed.
    - **Keep history for N days** (default 31) sets how long data is kept. Older rows are deleted at startup, every hour, and when you click **Apply & clean up**.
    - **Export CSV...** saves the selected time range at 1-minute resolution.
    - Earlier `bin\logs\input-voltage-*.csv` files were imported once and are no longer written.
  - **Controls** tab:
    - Battery quick, deep or abort test, with the last result shown.
    - Outlet groups 1 and 2: turn off, turn on or power-cycle each one after a delay, or cancel.
    - Whole-UPS output shutdown with optional automatic restart, or cancel.
    - Anything that cuts power asks for confirmation first.
  - The header button and the tray menu mute, unmute, enable or disable the beeper.
  - **Telegram alerts** (the **Telegram...** header button, or the tray menu) send power failure, power restored (with the outage length), battery low and other alarms to a Telegram chat. Each kind can be turned on or off.
    1. In Telegram, message **@BotFather**, send `/newbot`, and copy the token it gives you.
    2. Paste the token into the dialog. Open your new bot and send it any message, such as `/start`.
    3. Click **Find chat ID**, then **Send test message**. Tick **Send UPS alerts to Telegram** and click **Save**.

    The token is stored in the history database, encrypted for your Windows user with DPAPI.
    If the internet is down during an outage (for example, the router isn't on the UPS), alerts are retried every 30 s for up to 12 hours and are marked with the time the event happened.
  - **Apple Home (HomeKit)**: the app itself is a HomeKit accessory, so no Homebridge, Bonjour or other installs are needed. Open it with the **HomeKit...** header button, or the tray menu.
    - In Apple Home you get:
      - **Mains power**: a contact sensor that is *open* while the UPS runs on battery. Turn on its notifications in Home, or use it in automations.
      - **UPS battery**: level, charging and low battery.
      - **UPS outlet group 1 / 2**: on/off from Home or Siri. You can turn this off in the dialog.
      - **Input / Output voltage**: shown as light sensors, where lux = volts. HomeKit has no voltage type.
      - **UPS load**: shown as a humidity sensor, where % = load %.
    - To add it: tick **Show this UPS in Apple Home**. Then, in the Home app, tap **+ → Add Accessory** and scan the **QR code** shown in the dialog. Tap **Add Anyway** at the uncertified warning.
      You can also tap **More options… → Eaton UPS** and type the 8-digit setup code instead.
    - The iPhone must be on the same network as the PC. Windows Firewall must allow inbound TCP **51826** (and mDNS UDP 5353) from the local subnet.
      For example, from an elevated PowerShell:
      ```powershell
      New-NetFirewallRule -DisplayName 'UPS Monitor - HomeKit (TCP 51826)' -Direction Inbound -Action Allow -Program "<path>\UpsMonitor.exe" -Protocol TCP -LocalPort 51826 -RemoteAddress LocalSubnet
      New-NetFirewallRule -DisplayName 'UPS Monitor - HomeKit discovery (mDNS UDP 5353)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 5353 -RemoteAddress LocalSubnet
      ```
    - Pairing keys are stored in the history database. The accessory's secret key and the setup code are encrypted for your Windows user with DPAPI.
      **Reset pairing...** forgets every Home pairing and makes a new setup code.
    - Bonjour advertising uses Windows' built-in DNS-SD API (Windows 10 1809 or later).
      The HomeKit protocol, including SRP, Ed25519, X25519 and ChaCha20-Poly1305, is implemented in `src/HomeKit/` and checked against the RFC test vectors.
  - **Home Assistant (NUT server)**: the app can act as a NUT (Network UPS Tools) server on TCP **3493**, so Home Assistant's built-in **Network UPS Tools (NUT)** integration can read the UPS without any add-on.
    Other NUT clients, such as `upsmon`, Synology DSM, TrueNAS or Proxmox, can use the same server. Open it with the **Home Assistant...** header button, or the tray menu.
    1. Tick **Share this UPS over NUT** and click **Save**. The UPS name is `eaton` by default.
    2. In Home Assistant, go to **Settings → Devices & services → Add integration → Network UPS Tools (NUT)**.
       Enter this PC's IP address and port 3493.
    3. Home Assistant shows status, battery charge, runtime and voltage, load, real and apparent power, input/output voltage and frequency, output current, temperature, beeper status and the last self-test result.
    - Reading needs no login. To run commands from Home Assistant, set a **username and password** in the dialog and enter the same ones in Home Assistant.
      You get the beeper (enable, disable, mute) and the battery test (quick, deep, stop).
      **Allow power commands** also adds outlet groups 1/2 on, off and power-cycle, plus UPS output shutdown. It is off by default.
    - The password is stored encrypted for your Windows user with DPAPI. Commands are logged with the client's address.
    - Windows Firewall must allow inbound TCP 3493 from the Home Assistant machine, for example:
      ```powershell
      New-NetFirewallRule -DisplayName 'UPS Monitor - NUT (TCP 3493)' -Direction Inbound -Action Allow -Program "<path>\UpsMonitor.exe" -Protocol TCP -LocalPort 3493 -RemoteAddress LocalSubnet
      ```
    - If Home Assistant runs in WSL2 or Docker on the same PC, use the Windows host's address as seen from inside it, such as the default gateway in WSL (`ip route`) or `host.docker.internal`.
      Also allow that virtual subnet in the firewall rule. With WSL mirrored networking, `127.0.0.1` works.
- `bin\UpsProbe.exe`: dumps every HID field with raw details. `UpsProbe.exe --watch` shows live values instead.

## Notes

- The UPS must use the Windows **HID** driver, shown as "HID UPS Battery" in Device Manager. Eaton's libusb0 driver hides it.
  `switch-to-hid-driver.ps1` switches it to HID; run that script as Administrator.
- HID units are based on g and cm, so voltage and power fields carry an exponent of 7. `HidField.EffectiveExp` corrects for this.
- Values are read with NUT-style paths, for example `UPS.PowerSummary.RemainingCapacity`. The full list is on the **All values** tab.

## Source

| File | Purpose |
|---|---|
| `src/HidNative.cs` | P/Invoke declarations for hid.dll, cfgmgr32 and kernel32 |
| `src/UsageNames.cs` | Names for the Power Device (0x84) and Battery System (0x85) usage pages |
| `src/UpsDevice.cs` | Finds the UPS, discovers its fields and reads and scales them |
| `src/MonitorApp.cs` | Entry point, WinForms dashboard and tray app |
| `src/Engine.cs` | Monitoring engine: polling, power events, history, Telegram, HomeKit and NUT |
| `src/Service.cs` | Windows service host, and the named-pipe link between the service and the tray app |
| `src/Secrets.cs` | DPAPI encryption for saved secrets (per user, or per machine for the service) |
| `src/AppIcon.cs` | App icon and live tray icon (drawn with GDI+; build writes the multi-size `.ico`) |
| `src/ControlsPanel.cs` | Controls tab: battery test, outlet groups and UPS shutdown |
| `src/VoltageLog.cs` | Voltage history store, minute sampler, chart and Input voltage tab |
| `src/Telegram.cs` | Telegram Bot API client, alert queue with retry, and settings dialog |
| `src/NutServer.cs` | NUT (Network UPS Tools) protocol server for Home Assistant and other NUT clients, plus its settings dialog |
| `src/HomeKit/HapCrypto.cs` | Ed25519, X25519, ChaCha20-Poly1305, HKDF-SHA512 and SRP-6a for .NET Framework |
| `src/HomeKit/HapModel.cs` | TLV8, the HomeKit accessory database (JSON) and pairing storage |
| `src/HomeKit/HapServer.cs` | HomeKit Accessory Protocol server: pairing, encrypted sessions, characteristics and events |
| `src/HomeKit/DnsSd.cs` | Bonjour advertisement through Windows' DNS-SD API |
| `src/HomeKit/HomeKitUps.cs` | Maps UPS values to HomeKit services, plus the HomeKit dialog |
| `src/HomeKit/QrCode.cs` | Small QR code encoder for the HomeKit setup code (`X-HM://` payload) |
| `src/Setup.cs` | Single-file installer and uninstaller (`Setup.exe`) |
| `src/Sqlite.cs` | Minimal P/Invoke wrapper for winsqlite3.dll |
| `src/ProbeProgram.cs` | Console probe tool |

## License

MIT. See [LICENSE](LICENSE).
