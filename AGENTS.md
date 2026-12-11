# VibeWorkers — Project Guide & AI Engineering Rules

> **Note for AI Agents:** This file is automatically loaded when opening `d:\_Tool\VibeWorkers`. Read and follow all design rules, Win32 invariants, and directory conventions below before making any changes.

---

## 1. Project Overview & Tech Stack
- **App Name:** VibeWorkers (extensible Windows multi-tool productivity suite)
- **Framework:** C# WPF + WinForms interop (`net9.0-windows`, `ApplicationHighDpiMode=PerMonitorV2`)
- **Output:** Single-file framework-dependent executable (`VibeWorkers.exe`) published directly to the project root, plus lightweight detached companion watchdog (`data\VibeWorkersGuard.exe`).
- **Local .NET 9 SDK Path:** `%LOCALAPPDATA%\Microsoft\dotnet` (`DOTNET_ROOT` configured in User environment variables).
- **User Environment:** Windows 11, **3-monitor setup**, actively uses **Unreal Engine**, **Maya**, **Steam**, and **Windows Explorer**.
- **Language Preference:** Chat responses in concise **Vietnamese**; app UI labels in crisp **English** (Unreal Engine 5 Editor style).

---

## 2. Strict Directory & Build Conventions
Keep the root folder `d:\_Tool\VibeWorkers\` completely clean — **ONLY** these top-level entries belong in root:
```text
d:\_Tool\VibeWorkers\
├── AGENTS.md           # This AI project guide (auto-loaded by Antigravity & modern coding agents)
├── VibeWorkers.exe     # Published single-file executable (run directly from here)
├── data\               # Runtime user data (vibeworkers_data.json, lock_session.dat, VibeWorkersGuard.exe) — NEVER delete user presets/lists
└── src\                # Entire C# WPF project (VibeWorkers.csproj, Assets/, Models/, Services/, Views/, Guard/, bin/, obj/)
```
- **Never** leave `.cs`, `.xaml`, `.csproj`, `bin/`, `obj/`, or `dist/` in the root folder.
- **Exact Publish Command** (always stop running `VibeWorkers` first so the `.exe` isn't file-locked):
  ```powershell
  Get-Process -Name VibeWorkers, VibeWorkersGuard -ErrorAction SilentlyContinue | Stop-Process -Force
  $dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
  & $dotnet publish "d:\_Tool\VibeWorkers\src\VibeWorkers.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o "d:\_Tool\VibeWorkers"
  ```
- **Rebuild Companion Guard (`data\VibeWorkersGuard.exe`)** whenever `src\Guard\VibeWorkersGuard.cs` changes:
  ```powershell
  & 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:winexe /optimize+ /platform:anycpu /out:'d:\_Tool\VibeWorkers\data\VibeWorkersGuard.exe' /win32icon:'d:\_Tool\VibeWorkers\src\Assets\app_icon.ico' /reference:System.dll /reference:System.Core.dll /reference:System.Runtime.Serialization.dll /reference:System.Security.dll 'd:\_Tool\VibeWorkers\src\Guard\VibeWorkersGuard.cs'
  ```
- **Data Persistence:** `DataService` reads/writes `Path.Combine(AppContext.BaseDirectory, "data", "vibeworkers_data.json")` (with automatic legacy migration from `vibework_data.json` and `D:\_Tool\LocknApp\data\config.json`).

---

## 3. Visual Design System (Unreal Engine 5 Slate Dark + Brand Cyan)
Maintain a sharp, technical **Unreal Engine 5 Editor** look (`CornerRadius="3"` or `"4"`, `1px` hairline borders, recessed inputs, no soft purple/neon gradients):

| Role | Hex Color | Usage |
| :--- | :--- | :--- |
| Deep Recessed | `#0F0F0F` | Native dark titlebar, TextBox/ComboBox wells, preview canvas, status bar |
| Viewport Base | `#151515` | Main window & dialog background |
| Panel Surface | `#1A1A1A` | Outliner panels, cards, toolbars |
| Header Strip | `#242424` | UE5-style section header bars (`SAVED LAYOUTS`, `MY LISTS`, `LOCK LISTS`, `ZONES ON SCREEN X`) |
| Control Fill / Hover | `#2A2A2A` / `#343434` | Secondary buttons & interactive controls |
| Hairline Borders | `#2E2E2E` / `#3F3F3F` | Crisp 1px panel & button borders |
| **Brand Accent (Primary)** | **`#48D4DF`** | Matches logo cyan! Hover `#6CE1EA`, Pressed `#2CBAC6`. Use **dark text `#0D1618` (SemiBold)** on solid `#48D4DF` buttons/checkmarks/highlights for high contrast |
| Subtle Cyan Tint | `#122D31` / `#132D31` | Selected ListBox rows, `SCREEN X` badges, pinned badges (with `#48D4DF` border & `#7CEAF2` text) |
| Play / Launch Green | `#2D9E5B` | `▶ Open All`, `▲ Bring Group to Front`, `Save All Screens`, active status dot, `✓ Verify & Unlock` |
| Content Browser Amber | `#D99B26` | Item type badges (`FOLDER`, `STEAM GAME`, `APP / GAME`), low-time countdown warning |
| Danger Red | `#C73E3E` | Delete buttons (`#2D1D1D` idle -> `#C73E3E` hover), active lock indicator, blocked alert border |

### Mandatory UI & WPF Layout Rules
1. **App Icon:** Multi-resolution `src/Assets/app_icon.ico` (16..256px) + `src/Assets/app_icon.png` embedded as WPF `<Resource>` and `<ApplicationIcon>` — used for `.exe`, Taskbar, all Windows/Dialogs, Sidebar logo, and System Tray `NotifyIcon`.
2. **Dark Win11 Titlebar:** Every new `Window` / dialog MUST call `Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle)` in `SourceInitialized`.
3. **NEVER use horizontal `<DockPanel>` with default `LastChildFill="True"`** for a left label + right button/controls — WPF stretches the last child right into the left text. Always use `<Grid ColumnDefinitions="*,Auto">` with generous right `Margin` on Column 0!
4. **Right-aligned badges inside `ListBox`:** Always set `HorizontalContentAlignment="Stretch"` on the `ListBox` (e.g. `PresetsListBox`, `ZonesListBox`, `LockListsBox`).
5. **`DataTemplate` element lookups:** Do not rely on `FrameworkElement.FindName()` inside `DataTemplate` items; inspect `Grid.Children` directly (as done in `SetDropIndicators` / `SetRowDropIndicators`).
6. **Consistent Drag-and-Drop Reordering across ALL 3 modules & sidebar:** The left **`MODULES`** rail (persisted in `AppData.ModuleOrder`), every sidebar list (`SAVED LAYOUTS`, `MY LISTS`, `LOCK LISTS`), and every item/zone list (`ZONES ON SCREEN X`, Quick Lists items, Lock Apps targets) supports drag-and-drop reordering (>6px drag threshold) with `#48D4DF` 2px top/bottom cyan drop indicator lines, without interfering with clicks, buttons, text inputs, or external Explorer file drops.

---

## 4. Architecture & File Map (`src/`)
- **`App.xaml/.cs`**: UE5 Slate Dark + `#48D4DF` resource dictionary & custom dark ControlTemplates (`PrimaryButton`, `SecondaryButton`, `SuccessButton`, `DangerButton`, `NavButton`, `DarkTextBox`, `DarkListBoxItem`, `CheckBox`, `ComboBox`), single-instance mutex (`VibeWorkers_SingleInstance_Mutex_v1`), `ShowWindowMessage` restore broadcast, and `--lock-revived` detection.
- **`MainWindow.xaml/.cs`**: Left UE5 module rail (`Workspace Zones`, `Quick Lists`, `Lock Apps` with live red `ON` badge when locked), content host, bottom UE5 status bar (`Grid ColumnDefinitions="*,Auto"`), System Tray (`NotifyIcon`) with lock-aware exit blocking & live lock summary.
- **`Models/AppData.cs`, `ZoneModels.cs`, `QuickListModels.cs`, `LocknAppModels.cs`**: JSON-serializable state for all 3 tools.
- **`Services/Win32Native.cs`**: P/Invoke declarations (`SetWindowPos`, `GetWindowRect`, `DwmGetWindowAttribute`, `DwmSetWindowAttribute`, `EnumWindows`, `SHGetFileInfo`, `MakeClickThrough`, `ApplyUnrealDarkTitleBar`).
- **`Services/MonitorService.cs`, `MultiMonitorOverlayManager.cs`, `WindowSnapService.cs`**: Multi-monitor discovery, per-monitor click-through overlays, drag-to-snap, Alt+Tab Group Raise, Always-on-Top pinning.
- **`Services/DiscoveryService.cs` + `ShellIconService.cs`**: Scans installed Steam games across all libraries (`libraryfolders.vdf` + `appmanifest_*.acf`), resolves Steam game install folders (`ResolveSteamGameFolder`), discovers installed Windows apps, and extracts cached real icons.
- **`Services/LockSecurityService.cs`, `LockEmailService.cs`, `LockEngineService.cs` + `Guard/VibeWorkersGuard.cs`**: Tool 3 backend — Win32 DPAPI (`crypt32.dll`), 15-char cryptographic random unlock password generator + SHA-256 verification, Gmail SMTP (`smtp.gmail.com:587`), NTFS Deny ACL folder lock (preserving `ReadPermissions`/`ChangePermissions`), VAC-safe process monitor (`PROCESS_QUERY_LIMITED_INFORMATION = 0x1000`), Windows 11 Explorer Access-Denied dialog catcher, and detached `data\VibeWorkersGuard.exe` + temporary Scheduled Task `VibeWorkers_LockSessionWatch`.
- **`Views/WorkspaceToolView.xaml/.cs` + `ZoneEditorWindow` + `ZoneOverlayWindow` + `SwapScreensDialog`**: Tool 1 UI (with drag-to-reorder on both Saved Layouts & Zones).
- **`Views/QuickListsToolView.xaml/.cs` + `QuickItemDialog` + `SuggestionPickerDialog`**: Tool 2 UI (with drag-to-reorder on both Lists & Items).
- **`Views/LocknAppToolView.xaml/.cs` + `LockGmailDialog` + `LockMultiListDialog` + `LockBlockedPopupWindow` + `LockMessageDialog`**: Tool 3 UI (with drag-to-reorder on both Lock Lists & Targets).

### How to Add Future Tools (Tool 4, ...)
1. Create a new `UserControl` in `src/Views/` following the UE5 Slate Dark + `#48D4DF` layout pattern.
2. Add its data model property to `src/Models/AppData.cs`.
3. Dock a new `RadioButton` (`Style="{StaticResource NavButton}"`) in `src/MainWindow.xaml` sidebar and wire its visibility in `MainWindow.Nav_Checked`.

---

## 5. Critical Behavioral Rules & Win32 Invariants

### Tool 1 — Workspace Zones
1. **Cross-App Drag Detection (Explorer, Maya Qt, Unreal Slate, Chrome):**
   - Uses 25ms Win32 polling (`VK_LBUTTON` + `WindowFromPoint` -> `GA_ROOT` + rect position delta with unchanged size or un-maximize), NOT `EVENT_SYSTEM_MOVESIZE`.
   - Snapping compensates invisible DWM borders (`DWMWA_EXTENDED_FRAME_BOUNDS`, clamped `0..24px`) and performs a 45ms second pass for cross-monitor DPI changes.
2. **Multi-Monitor (3 Screens):**
   - Zones store physical virtual-screen pixels (`X, Y, Width, Height`) plus `MonitorDeviceName`.
   - Templates, `+ Add Zone`, and `Clear Screen` only modify the currently targeted monitor without wiping other monitors.
   - `⇄ Swap Screens` remaps zones proportionally between WorkingAreas and can also re-snap linked open windows onto the swapped monitor.
   - Both **`SAVED LAYOUTS`** (`PresetsListBox`) and **`ZONES ON SCREEN X`** (`ZonesListBox`) support drag-and-drop reordering with `#48D4DF` drop indicators.
3. **Alt+Tab Group Raise (Heterogeneous Apps: Explorer + Unreal Engine + Maya):**
   - Tracks `zoneId -> hwnd` in `_zoneWindows` (auto-linked on snap, `Detect Open Windows` using bounding tolerance OR `IoU >= 0.72`, auto-unlinked if dragged > 64px outside zone).
   - Raising mixed processes MUST use **`PromoteWindowsAtomic`**: lift `[siblings..., leader]` via `HWND_TOPMOST` then release non-pinned ones via `HWND_NOTOPMOST` with **`SWP_NOOWNERZORDER`**, plus a **120ms settle pass**.
   - Detect `ERROR_ACCESS_DENIED (5)` and warn in status bar if a target app is running elevated (Admin).
4. **Always-on-Top Pinning Rules (Strict Invariants):**
   - **Default state:** Every zone MUST default to **`IsPinned = false`**. Cloned presets reset all zones to `IsPinned = false`.
   - **Exclusive single shared pin across all layouts (`WorkspaceSettings.PinnedPresetId`):** Only **ONE** layout can hold pinned zone(s) at any time.
   - **Per-zone control:** Within the pinned layout, individual zones can be toggled (`📌 Pinned` vs `Pin Off`).
   - **UI placement:** Circular cyan `📌` icon on the right edge of the pinned layout row in `SAVED LAYOUTS`; `📌 Pin All Zones` / `📌 Unpin Layout` button inside the `ZONES ON SCREEN X` header bar.
   - **No burying on Unpin:** Always pass `SWP_NOOWNERZORDER` and call `SetWindowPos(hwnd, HWND_TOP, ..., SWP_NOOWNERZORDER | SWP_SHOWWINDOW)`.
   - Temporarily lower pinned windows while `ZoneEditorWindow` is open (`SetEditorPaused(true/false)`), and always call `UnpinAllWindows()` on app exit.

### Tool 2 — Quick Lists
1. Keep manual **`+ App / Game (Browse)`** alongside **`🎮 Suggest Steam Games`** and **`📦 Suggest Installed Apps`**.
2. Steam games launch via `steam://rungameid/<appid>` and store their real `.exe` or `librarycache` icon path in `QuickItem.IconPath`.
3. Support **drag-and-drop reordering** for both items (`⠿` grip or dragging card > 6px with `#48D4DF` top/bottom drop indicator lines) and lists in `MY LISTS`, without interfering with single-click launch or external Windows Explorer file drops.
4. Each item has a **`📋` Copy Folder Path** button (`CopyFolderPath_Click`) that copies the folder path for folders, the real containing install folder for `.exe`/files/`.lnk` shortcuts (resolving `.lnk` target via `WScript.Shell`) and Steam games (resolving `steamapps\common\<installdir>` from `appmanifest_*.acf`).
5. **`+ URL`** opens `QuickItemDialog` in dedicated URL-only mode with a browser picker (`DiscoveryService.DiscoverInstalledBrowsers()` + custom `Browse...` `.exe`), storing `QuickItem.BrowserPath`/`BrowserName`, displaying the browser badge & icon, and launching the URL directly with the chosen browser.

### Tool 3 — Lock Apps (Self-Control Blocker)
1. **Multi-List Management & Drag-to-Reorder:** Users manage multiple named `LockListProfile`s with per-target durations capped at **4 hours (240 min)**, can drag-and-drop reorder BOTH **`LOCK LISTS`** and **`TARGETS`** (`⠿` grip, ignoring drags inside `TextBox`/`Button`, preserving external Explorer `FileDrop`), and can lock a single list or combine multiple lists via `LockMultiListDialog`.
2. **Random 15-Char Unlock Password:** Generated cryptographically ONLY when clicking **Unlock** during an active lock session (never displayed locally), stored ONLY as a SHA-256 hash in memory, and emailed via Gmail SMTP (`stormspirit0530@gmail.com` default) to Recovery Email.
3. **Anti-Close & Anti-End-Task Invariants:**
   - While `LocknAppView.IsLockActive == true`, closing (`X`) or minimizing hides VibeWorkers cleanly to System Tray; `Exit`, Tray `Exit`, and `Alt+F4` are blocked with `LockBlockedPopupWindow`.
   - Detached `data\VibeWorkersGuard.exe` (distinct executable name, launched via short-lived `cmd /c start /B`) watches `MainMutexName` every 300ms and revives `VibeWorkers.exe --lock-revived` if End-Tasked; it **ONLY** enforces process kills while `VibeWorkers.exe` is dead so `VibeWorkers.exe` itself always displays `LockBlockedPopupWindow`.
   - On unlock (password verified or all timers reach `00:00:00`), all folder ACLs are released, `data\lock_session.dat` is deleted, HKCU Run key and `VibeWorkers_LockSessionWatch` scheduled task are removed, and `VibeWorkersGuard.exe` exits cleanly within 300ms.
4. **VAC Safety:** Process checks use `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION = 0x1000)` (pre-filtered by `ProcessName` when only `.exe` targets are active) — zero memory read/write, zero DLL injection, zero game file modification.
