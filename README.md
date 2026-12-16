# ASUS ExpertBook B1402CBA — Native Hardware, Thermal & Battery Care Tray + OSD

Lightweight, zero-bloat native Windows 11 background tray and On-Screen Display (OSD) utility built specifically for the **ASUS ExpertBook B1402CBA (Intel Core i3-1215U)** using only the stock **ASUS System Control Interface** driver (`root\wmi` -> `AsusAtkWmi_WMNB` and `ASUSOptimization`), Core Audio, and Win32 hooks (~2–10 MB working set, 0% idle CPU).

## Hardware & Keyboard OSD Indicators

All indicators render in a single reusable, click-through, semi-transparent black-and-white rounded square OSD (`OsdOverlayForm`, ~132x132 px, ~31% dark glass tint with crisp white border & drop-shadowed white vector glyphs so underlying text stays readable while typing) and can be individually enabled or disabled via the **`OSD Notifications`** tray submenu (saved in `C:\ProgramData\ExpertBookOSD\ExpertBookOSD.ini`, all enabled by default):

### UI Preview

#### Thermal / Fan Modes (`Fn + F`)

| Standard (`0`) | Whisper (`1`) | Performance (`2`) |
| :---: | :---: | :---: |
| ![Standard](img/mode-standard.png) | ![Whisper](img/mode-whisper.png) | ![Performance](img/mode-performance.png) |

#### Battery Care (`0x00120057`) & AC Power Status

| Battery Care 80% | Full Capacity 100% | Plugged In | On Battery |
| :---: | :---: | :---: | :---: |
| ![Battery Care 80%](img/batterycare-on.png) | ![Full Capacity 100%](img/batterycare-off.png) | ![Plugged In](img/plugged-in.png) | ![On Battery](img/on-battery.png) |

#### Hardware & Keyboard Toggles

| Touchpad On (`Fn + F6`) | Touchpad Off (`Fn + F6`) | Backlight On (`Fn + F7`) | Backlight Off (`Fn + F7`) |
| :---: | :---: | :---: | :---: |
| ![Touchpad On](img/touchpad-on.png) | ![Touchpad Off](img/touchpad-off.png) | ![Backlight On](img/backlit-on.png) | ![Backlight Off](img/backlit-off.png) |

| Mic Active (`Fn + F9`) | Mic Muted (`Fn + F9`) | Fn Lock On (`Fn + Esc`) | Fn Lock Off (`Fn + Esc`) |
| :---: | :---: | :---: | :---: |
| ![Mic Active](img/mic-on.png) | ![Mic Muted](img/mic-off.png) | ![Fn Lock On](img/fn-lock.png) | ![Fn Lock Off](img/fn-unlock.png) |

| Caps Lock On | Caps Lock Off | Insert On | Insert Off |
| :---: | :---: | :---: | :---: |
| ![Caps Lock On](img/caps-on.png) | ![Caps Lock Off](img/caps-off.png) | ![Insert On](img/insert-on.png) | ![Insert Off](img/insert-off.png) |

### Supported Indicators Summary

1. **Thermal / Fan Policy (`Fn + F` — `0x00110019`):** `Standard` (`0` — `AUTO` emblem surrounded by snowflakes), `Whisper` (`1` — power-saving leaf), `Performance` (`2` — lightning bolt)
2. **Battery Care (`0x00120057`):** `Battery Care 80%` / `Full Capacity 100%`
3. **Touchpad (`Fn + F6`):** `Touchpad On` / `Touchpad Off` (monitors `Customization.ini` `[Touchpad]`, `HKCU\...\PrecisionTouchPad\Status`, and WMI `0x00100021`)
4. **Keyboard Backlight (`Fn + F7`):** `Backlight On` / `Backlight Off` (monitors binary WMI `DSTS(0x00050021)` / `0x00100021`, `KeybdLightLevel`, and `Customization.ini`)
5. **Microphone Mute (`Fn + F9`):** `Mic Active` / `Mic Muted` (zero-polling Core Audio `IMMDeviceEnumerator` -> `eCapture` `IAudioEndpointVolumeCallback`)
6. **Caps Lock:** `Caps Lock On` / `Caps Lock Off` with Padlock-`A` glyph (zero-polling `WH_KEYBOARD_LL` hook on `VK_CAPITAL`)
7. **Insert Mode:** `Insert On` / `Insert Off` (zero-polling `WH_KEYBOARD_LL` hook on unmodified `VK_INSERT`, ignoring `Ctrl+Insert` / `Shift+Insert`)
8. **Fn Lock (`Fn + Esc`):** `Fn Lock On` / `Fn Lock Off` (monitors `Customization.ini` `[FunctionKeyLock]`, `FnSwitch`, and WMI `0x00100023`)
9. **AC Power / Battery Status:** `Plugged In` / `On Battery` (zero-polling `GUID_ACDC_POWER_SOURCE` / `WM_POWERBROADCAST` + `SystemEvents.PowerModeChanged` state-transition listener)

## Verified Hardware & System-Wide Persistence

### 1. Thermal / Fan Policy (`0x00110019`)

| Register Value | Mode | Power Limits (PL1 / PL2) | OSD Display |
| :---: | :--- | :--- | :--- |
| `0` | **Standard / Balanced** | 15W PL1 / 55W PL2 | `Standard` |
| `1` | **Whisper / Quiet** | 12W PL1 / 15W PL2 | `Whisper` |
| `2` | **Performance** | 15W–23W PL1 / 55W PL2 | `Performance` |

- **Read:** `DSTS(0x00110019)` -> `device_status & 0xFF`
- **Write:** `DEVS(0x00110019, <value>)`
- **Automatic `Fn + F` Detection:** Zero-polling event-driven detection via `AsusAtkWmiEvent` WMI events + `Customization.ini` `[FanProfile]` watcher (with a 2s fallback only if WMI events are unavailable, paused on session lock/sleep).

### 2. Battery Care Charge Limit (`0x00120057`) — MyASUS-Identical System-Wide Persistence

| Register Value | Mode | Description | OSD Display |
| :---: | :--- | :--- | :--- |
| `80` | **Battery Care On** | Caps battery charging at 80% for cell longevity | `Battery Care 80%` |
| `100` | **Full Capacity** | Charges battery to 100% full capacity | `Full Capacity 100%` |

Whenever `80%` or `100%` is selected, `ExpertBookOSD.exe` atomically updates **all four** layers used by ASUS firmware and the stock `ASUSOptimization` (`LocalSystem`) service:
1. **`HKLM\SOFTWARE\ASUS\ASUS System Control Interface\AsusOptimization\ASUS Keyboard Hotkeys` -> `ChargingRate` (`REG_DWORD`: `80` or `100`)** — read natively by `ASUSOptimization` (`LocalSystem`) at Windows boot before login, on S3/S4/Modern Standby resume, monitor wake, and battery percentage ticks.
2. **`C:\ProgramData\ASUS\ASUS System Control Interface\AsusOptimization\Customization.ini`** — updates `[BatteryHealthCharging]` (`version=3`, `value=80` or `100`).
3. **ACPI WMI EC Register** — writes `DEVS(0x00120057, 80)` or `DEVS(0x00120057, 100)` immediately.
4. **Shared Config Mirror** — updates `C:\ProgramData\ExpertBookOSD\ExpertBookOSD.ini` (shared across all users and `SYSTEM` boot tasks).

---

## Native Windows Installer (`ExpertBookOSD-Setup.exe`)

Build and package the self-contained x64 Windows installer (`ExpertBookOSD-Setup.exe`) using zero third-party tools:

```powershell
# Build standalone ExpertBookOSD-Setup.exe
.\build-installer.ps1

# Or build and install silently in one step
.\build-installer.ps1 -Install
```

Running `ExpertBookOSD-Setup.exe` (double-click GUI or `.\ExpertBookOSD-Setup.exe --silent` / `/S` / `/quiet`):
- Installs **`C:\Program Files\ExpertBook OSD\ExpertBookOSD.exe`** and **`Uninstall.exe`**
- Stores & migrates shared multi-user configuration in **`C:\ProgramData\ExpertBookOSD\ExpertBookOSD.ini`** (with `Users` Modify permissions)
- Creates the Start Menu shortcut **`C:\ProgramData\Microsoft\Windows\Start Menu\Programs\ExpertBook OSD.lnk`**
- Registers **`ExpertBookBatteryBoot`** (`SYSTEM`) and **`ExpertBookThermalOSD`** (`Administrators` All-Users) pointing to `C:\Program Files\ExpertBook OSD\ExpertBookOSD.exe`
- Registers **`ASUS ExpertBook OSD`** in **Windows Settings -> Apps -> Installed apps** (`HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ExpertBookOSD`)
- Supports silent uninstallation via `"C:\Program Files\ExpertBook OSD\Uninstall.exe" --silent` (or `/S` / `/quiet`), or `ExpertBookOSD.exe --uninstall --silent`

Once installed, `ExpertBookOSD` runs completely independently from `C:\Program Files\ExpertBook OSD`—you can archive `ExpertBookOSD-Setup.exe` anywhere and delete `c:\expertbook-osd` to keep `C:\` clean.

---

## Build Portable `.exe` Only

No external SDKs, NuGet packages, or runtimes are needed—`build.ps1` compiles directly with Windows 11's built-in 64-bit C# compiler (`csc.exe`) into a single ~106 KB standalone `ExpertBookOSD.exe`:

```powershell
# Build standalone ExpertBookOSD.exe
.\build.ps1

# Or build and launch immediately
.\build.ps1 -Run
```

*(You can also double-click `build.cmd` in File Explorer.)*

---

## Usage & Controls

- **Left-Click or Right-Click Tray Icon:** Opens the Windows 11 dark-mode control menu showing:
  - Active thermal mode (`Balanced (15W)`, `Whisper (12W)`, `Performance (23W)`)
  - **`Battery Care (80% Limit)`** toggle (checkmarked when 80% cap is active; updates tooltip to e.g. `Balanced (15W) • Battery 80%` and flashes `Battery Care 80%` or `Full Capacity 100%` OSD)
  - **`Force Battery Limit`** submenu (`Force Apply 80% Cap` / `Force Apply 100% Full`)
  - **`OSD Notifications`** submenu to toggle any of the 9 OSD indicators individually
- **Middle-Click or `Shift + Left-Click` Tray Icon:** Instantly cycles to the next thermal mode (`0 -> 1 -> 2 -> 0`).
- **Press `Fn + F`:** Automatically detects the EC/ACPI register change, updates the tray icon & tooltip, and shows the click-through translucent square OSD (~850ms hold + 180ms fade-out) without stealing focus.

### CLI Arguments

```powershell
.\ExpertBookOSD.exe                     # Launch tray + flash current OSD once
.\ExpertBookOSD.exe --show-osd          # Launch tray / flash current OSD (Start Menu shortcut)
.\ExpertBookOSD.exe --silent            # Launch silently in tray (used at user logon)
.\ExpertBookOSD.exe --apply-boot        # Enforce system-wide Battery Care at boot/wake & exit (SYSTEM)
.\ExpertBookOSD.exe --set 0             # Switch thermal mode: Balanced (0), Whisper (1), Performance (2)
.\ExpertBookOSD.exe --battery 80        # Set system-wide Battery Care: 80 (80% Cap) or 100 (100% Full)
.\ExpertBookOSD.exe --install-startup   # Register SYSTEM boot task + All-Users logon task
.\ExpertBookOSD.exe --uninstall-startup # Remove both scheduled tasks
.\ExpertBookOSD.exe --uninstall         # Launch Uninstall.exe (supports --silent)
```

---

## Startup Registration (Pre-Login Lock Screen + All User Accounts)

Clicking **`Run at Startup (Task Scheduler)`** in the tray menu or running `.\register-startup.ps1` registers two lightweight Windows Scheduled Tasks (both enabled on AC & Battery power):
1. **`ExpertBookBatteryBoot` (`NT AUTHORITY\SYSTEM`)** — runs `ExpertBookOSD.exe --apply-boot` at **Windows system startup (before any user logs in, at the lock screen)** and upon **wake from sleep/hibernate**, then exits immediately.
2. **`ExpertBookThermalOSD` (`BUILTIN\Administrators` — All Users)** — runs `ExpertBookOSD.exe --silent` with `HighestAvailable` privileges at logon for **every user account** on the PC (including Fast User Switching between accounts) with zero UAC prompts.
