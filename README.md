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

## Build

```powershell
.\build.ps1
```

This uses the C# compiler that ships with Windows (.NET Framework 4.x), so there's no SDK to install. Output goes to `bin\`.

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
| `src/MonitorApp.cs` | WinForms dashboard and tray app |
| `src/ControlsPanel.cs` | Controls tab: battery test, outlet groups and UPS shutdown |
| `src/VoltageLog.cs` | Voltage history store, minute sampler, chart and Input voltage tab |
| `src/Telegram.cs` | Telegram Bot API client, alert queue with retry, and settings dialog |
| `src/Sqlite.cs` | Minimal P/Invoke wrapper for winsqlite3.dll |
| `src/ProbeProgram.cs` | Console probe tool |

## License

MIT. See [LICENSE](LICENSE).
