# VibeWorkers — Project Guide & AI Engineering Rules

> **Note for AI Agents:** This file is automatically loaded when opening `d:\_Tool\VibeWorker`. Read and follow all design rules, Win32 invariants, and directory conventions below before making any changes.

---

## 1. Project Overview & Tech Stack
- **App Name:** VibeWorkers (extensible Windows multi-tool productivity suite)
- **Framework:** C# WPF + WinForms interop (`net9.0-windows`, `ApplicationHighDpiMode=PerMonitorV2`)
- **Output:** Single-file framework-dependent executable (`VibeWorkers.exe`) published directly to the project root, plus lightweight detached companion watchdog (`data\VibeWorkersGuard.exe`).
- **Local .NET 9 SDK Path:** `C:\Program Files\dotnet\dotnet.exe` (or `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`).
- **User Environment:** Windows 11, **3-monitor setup**, actively uses **Unreal Engine**, **Maya**, **Steam**, and **Windows Explorer**.
- **Language Preference:** Chat responses in concise **Vietnamese**; app UI labels in crisp **English** (Unreal Engine 5 Editor style).

---

## 2. Strict Directory & Build Conventions
Keep the root folder `d:\_Tool\VibeWorker\` completely clean — **ONLY** these top-level entries belong in root:
```text
d:\_Tool\VibeWorker\
├── .gitignore          # Excludes /data/ so private user presets, lock state, and settings are never pushed to Git
├── AGENTS.md           # This AI project guide (auto-loaded by Antigravity & modern coding agents)
├── VibeWorkers.exe     # Published single-file executable (run directly from here)
├── data\               # Runtime user data (vibeworkers_data.json, lock_session.dat, VibeWorkersGuard.exe) — NEVER delete or push to Git
└── src\                # Entire C# WPF project (VibeWorkers.csproj, Assets/, Models/, Services/, Views/, Guard/, bin/, obj/)
```
- **Never** leave `.cs`, `.xaml`, `.csproj`, `bin/`, `obj/`, or `dist/` in the root folder.
- **Safety Before Stopping/Testing:**
  1. Always verify `Test-Path 'd:\_Tool\VibeWorker\data\lock_session.dat'` is `False` before stopping `VibeWorkers` / `VibeWorkersGuard` (never kill an active Lock Apps session).
  2. **Never run a headless/isolated smoke-launch of `VibeWorkers.exe`** without user awareness: if the launched process cannot see the user's open desktop windows (e.g. Unreal Engine), startup `RefreshOverlayButtons()` will see `LinkedWindowCount == 0` and automatically persist `ShowOverlayButton = false` into `data\vibeworkers_data.json`.
- **Exact Publish Command** (always stop running `VibeWorkers` first so the `.exe` isn't file-locked):
  ```powershell
  Get-Process -Name VibeWorkers, VibeWorkersGuard -ErrorAction SilentlyContinue | Stop-Process -Force
  dotnet publish "d:\_Tool\VibeWorker\src\VibeWorkers.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o "d:\_Tool\VibeWorker"
  ```
- **Rebuild Companion Guard (`data\VibeWorkersGuard.exe`)** whenever `src\Guard\VibeWorkersGuard.cs` changes:
  ```powershell
  & 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:winexe /optimize+ /platform:anycpu /out:'d:\_Tool\VibeWorker\data\VibeWorkersGuard.exe' /win32icon:'d:\_Tool\VibeWorker\src\Assets\app_icon.ico' /reference:System.dll /reference:System.Core.dll /reference:System.Runtime.Serialization.dll /reference:System.Security.dll 'd:\_Tool\VibeWorker\src\Guard\VibeWorkersGuard.cs'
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
| Subtle Cyan Tint | `#122D31` / `#132D31` | Selected ListBox rows, `SCREEN X` badges, pinned badges, Steam account badges (with `#48D4DF` border & `#7CEAF2` text) |
| Overlay Active Orange (Dark Pill) | `#1E1813` / `#E88A2E` | Raised/active floating overlay pill state (`#1E1813` fill, `#B86D24` border, `#E88A2E` left strip, `#F29F4B` `▼` icon, `#2E1F12` badge) — matches dark cyan idle pill weight without garish solid orange |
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
- **`MainWindow.xaml/.cs`**: Left UE5 module rail (`Workspace Zones` with live `OFF` badge when paused, `Quick Lists`, `Lock Apps` with live red `ON` badge when locked), **`APP OVERLAY BUTTON`** sidebar card (toggle + opacity slider + reset position), content host, bottom UE5 status bar (`Grid ColumnDefinitions="*,Auto"`), System Tray (`NotifyIcon`) with lock-aware exit blocking, live lock summary, `Workspace Zones Active (Master)`, and `App Floating Toggle Button` toggles.
- **`Models/AppData.cs`, `ZoneModels.cs`, `QuickListModels.cs`, `LocknAppModels.cs`**: JSON-serializable state for global settings (`AppOverlayButtonSettings`, `ModuleOrder`) and all 3 tools (including `WorkspaceEnabled`, per-layout `ShowOverlayButton`, composite `ScreenOverlayButtonPositions`, and per-game `SteamAccountName`/`SteamPersonaName`/`SteamId64`).
- **`Services/Win32Native.cs`**: P/Invoke declarations (`SetWindowPos`, `GetWindow` / `GW_HWNDPREV`, `GetWindowRect`, `DwmGetWindowAttribute`, `DwmGetWindowAttributeInt`, `DwmSetWindowAttribute`, `EnumWindows`, `SHGetFileInfo`, `MakeClickThrough`, `MakeToolWindow`, `ApplyUnrealDarkTitleBar`). Note: the `int` overload of `DwmGetWindowAttribute` MUST stay named `DwmGetWindowAttributeInt` (`EntryPoint = "DwmGetWindowAttribute"`) to avoid `CS0121` overload ambiguity with the `RECT` overload.
- **`Services/MonitorService.cs`, `MultiMonitorOverlayManager.cs`, `WindowSnapService.cs`, `WorkzoneOverlayButtonManager.cs`**: Multi-monitor discovery, built-in flush screen templates, per-monitor click-through snap overlays, drag-to-snap, Alt+Tab Group Raise, Always-on-Top pinning, master ON/OFF switch, and multi-layout floating overlay toggle pills.
- **`Services/DiscoveryService.cs` + `SteamAccountService.cs` + `ShellIconService.cs`**: Scans installed Steam games across all libraries (`libraryfolders.vdf` + `appmanifest_*.acf`), resolves Steam root & game install folders (`FindSteamRoot`, `ResolveSteamGameFolder`), discovers remembered Steam accounts (`config\loginusers.vdf` + `ActiveProcess\ActiveUser`) and switches Steam accounts cleanly before launch, discovers installed Windows apps/browsers, and extracts cached real icons.
- **`Services/LockSecurityService.cs`, `LockEmailService.cs`, `LockEngineService.cs` + `Guard/VibeWorkersGuard.cs`**: Tool 3 backend — Win32 DPAPI (`crypt32.dll`), 15-char cryptographic random unlock password generator + SHA-256 verification, Gmail SMTP (`smtp.gmail.com:587`), NTFS Deny ACL folder lock (preserving `ReadPermissions`/`ChangePermissions`), VAC-safe process monitor (`PROCESS_QUERY_LIMITED_INFORMATION = 0x1000`), Windows 11 Explorer Access-Denied dialog catcher, and detached `data\VibeWorkersGuard.exe` + temporary Scheduled Task `VibeWorkers_LockSessionWatch`.
- **`Views/AppOverlayButtonWindow.xaml/.cs`**: Global floating translucent toggle pill to minimize/restore VibeWorkers itself across all monitors.
- **`Views/WorkspaceToolView.xaml/.cs` + `ZoneEditorWindow` + `ZoneOverlayWindow` + `WorkzoneOverlayButtonWindow` + `SwapScreensDialog`**: Tool 1 UI (with master toggle, per-layout overlay switches, and drag-to-reorder on both Saved Layouts & Zones).
- **`Views/QuickListsToolView.xaml/.cs` + `QuickItemDialog` + `SuggestionPickerDialog`**: Tool 2 UI (with drag-to-reorder on both Lists & Items).
- **`Views/LocknAppToolView.xaml/.cs` + `LockGmailDialog` + `LockMultiListDialog` + `LockBlockedPopupWindow` + `LockMessageDialog`**: Tool 3 UI (with drag-to-reorder on both Lock Lists & Targets).

### How to Add Future Tools (Tool 4, ...)
1. Create a new `UserControl` in `src/Views/` following the UE5 Slate Dark + `#48D4DF` layout pattern.
2. Add its data model property to `src/Models/AppData.cs`.
3. Dock a new `RadioButton` (`Style="{StaticResource NavButton}"`) in `src/MainWindow.xaml` sidebar and wire its visibility in `MainWindow.Nav_Checked`.

---

## 5. Critical Behavioral Rules & Win32 Invariants

### Global — Floating App Overlay Button (`AppOverlayButtonWindow`)
1. **Purpose & Controls:** Translucent UE5 dark pill (`app_icon.png` + `VibeWorkers` + `▲`/`▼`) configured from the left sidebar **`APP OVERLAY BUTTON`** card (ON/OFF toggle, `Opacity` slider `10%..100%`, `Reset`) and System Tray (`App Floating Toggle Button`). Persisted in `AppData.AppOverlayButton` (`Enabled`, `Opacity`, `MonitorDeviceName`, `Position`).
2. **Smart Toggle Behavior:**
   - **Dark Cyan (`▲`)** when VibeWorkers is minimized/hidden → clicking restores & activates VibeWorkers.
   - **Dark Orange (`▼`)** when VibeWorkers is open → if ≥25% of `MainWindow` is covered by another visible app (`IsMainWindowCoveredByAnotherApp`), clicking brings VibeWorkers to the front instead of minimizing it; otherwise minimizes cleanly (respecting `MinimizeToTray` and active Lock Apps hide-to-tray behavior).
3. **Default Position & Shared Column (`OverlayButtonLayoutDefaults`):** Default monitor prefers the monitor hosting active Workspace overlay layouts (fallback: active preset's monitor → Primary), anchored at the **bottom-most slot** of the bottom-right column (`Left = wa.Right - 218`, `Bottom = wa.Bottom - 34` scaled by DPI, clearing UE5/app bottom status bars) directly beneath active Workspace layout pills.
4. **Cross-Monitor Drag & Topmost Watchdog:** Freely draggable across all monitors (>4px threshold), saves clamped position per target monitor, supports dark UE5 right-click context menu, hides cleanly while `ZoneEditorWindow` is open (`WorkzoneOverlayButtonManager.EditorPausedChanged`), and runs its own 250ms `MaintainTopMost()` watchdog (ignoring sibling `WorkzoneOverlayButtonWindow` pills so overlays never fight).

### Tool 1 — Workspace Zones
1. **Master ON/OFF Switch (`WorkspaceSettings.WorkspaceEnabled`):**
   - Controlled via the prominent `● Workspace: ON` / `○ Workspace: OFF` header toggle in `WorkspaceToolView` and `Workspace Zones Active (Master)` in System Tray; displays an `OFF` badge on the `Workspace Zones` sidebar tab when paused.
   - Turning OFF (`WindowSnapService.SetWorkspaceActive(false)`) pauses drag-to-snap polling, Alt+Tab Group Raise, releases pinned topmost cleanly, hides all layout overlay buttons, and dims sub-controls **without** overwriting saved sub-settings (`SnapEnabled`, `ShowOverlayButton`, etc.).
2. **Built-in Flush Screen Templates (`MonitorService.CreateTemplateForMonitor` & `DataService.CreateDefaultPresets`):**
   - Exactly **5** flush WorkingArea templates (zero gaps):
     1. **`2 Top 1 Bot`** (3 zones: `Top Left`, `Bottom Left`, `Right Main`, top row ratio `512/1080`)
     2. **`Fullscreen Window`** (1 full WorkingArea zone)
     3. **`Folder`** (4 flush 2×2 quadrant zones)
     4. **`Vertical 2x2`** (2 flush left/right 50/50 zones)
     5. **`Horizontal 2x2`** (2 flush top/bottom 50/50 zones)
   - Keep template lists synchronized across `MonitorService.cs`, `DataService.cs`, `WorkspaceToolView.xaml` (`QuickTemplateCombo`), and `ZoneEditorWindow.xaml` (`TemplateCombo`).
3. **Cross-App Drag Detection (Explorer, Maya Qt, Unreal Slate, Chrome):**
   - Uses 25ms Win32 polling (`VK_LBUTTON` + `WindowFromPoint` -> `GA_ROOT` + rect position delta with unchanged size or un-maximize), NOT `EVENT_SYSTEM_MOVESIZE`.
   - Snapping compensates invisible DWM borders (`DWMWA_EXTENDED_FRAME_BOUNDS`, clamped `0..24px`) and performs a 45ms second pass for cross-monitor DPI changes.
4. **Multi-Monitor (3 Screens):**
   - Zones store physical virtual-screen pixels (`X, Y, Width, Height`) plus `MonitorDeviceName`.
   - Templates, `+ Add Zone`, and `Clear Screen` only modify the currently targeted monitor without wiping other monitors.
   - `⇄ Swap Screens` remaps zones proportionally between WorkingAreas and can also re-snap linked open windows onto the swapped monitor.
   - Both **`SAVED LAYOUTS`** (`PresetsListBox`) and **`ZONES ON SCREEN X`** (`ZonesListBox`) support drag-and-drop reordering with `#48D4DF` drop indicators.
5. **Alt+Tab Group Raise (Heterogeneous Apps: Explorer + Unreal Engine + Maya):**
   - Tracks `zoneId -> hwnd` in `_zoneWindows` (auto-linked on snap, `Detect Open Windows` using bounding tolerance OR `IoU >= 0.72`, auto-unlinked if dragged > 64px outside zone).
   - Raising mixed processes MUST use **`PromoteWindowsAtomic`**: lift `[siblings..., leader]` via `HWND_TOPMOST` then release non-pinned ones via `HWND_NOTOPMOST` with **`SWP_NOOWNERZORDER`**, plus a **120ms settle pass**.
   - Detect `ERROR_ACCESS_DENIED (5)` and warn in status bar if a target app is running elevated (Admin).
6. **Per-Layout Floating Screen Overlay Buttons (`WorkzoneOverlayButtonManager` + `WorkzoneOverlayButtonWindow`):**
   - **Purpose:** Lets the user keep multiple active layouts on the same screen (e.g. `CinematicUnreal`, `Niagara`, `Folder`) with one draggable translucent pill per active layout showing its actual name (`MaxWidth="160"`, ellipsis) + `{linked}/{total}` badge, global `Screen Overlay Buttons` toggle, `Button Opacity` (`10%..100%`), `Reset Positions`, and per-layout `● ON` / `Off` toggle in `SAVED LAYOUTS`.
   - **Linked-Only Activation Rule:** A layout with `0` linked windows (`HasLinkedWindows == false`) **cannot** activate its overlay button (`Off` toggle disabled in UI, rejected in code, and auto-deactivated if its linked count drops to `0` while Workspace is ON).
   - **Default Position & Bottom-Up Stack (`OverlayButtonLayoutDefaults`):**
     - Anchored in a **left-aligned vertical column at bottom-right** (`Left = min(wa.Right - 218, wa.Right - width - 12)`, `BottomMargin = 34`, `VerticalGap = 6`, DPI-scaled).
     - Active layouts stack **bottom-up** in **`SAVED LAYOUTS` order** (1st active layout at the bottom directly above `VibeWorkers` when `AppOverlayButton` occupies that monitor's bottom-right slot, 2nd active layout above it, 3rd above that, etc.). Reordering `SAVED LAYOUTS` or toggling `AppOverlayButton` immediately reflows any default-positioned pills.
   - **Strict Composite Position Key Invariant:** Saved positions in `ScreenOverlayButtonPositions` MUST always use the composite key `$"{preset.Id}|{monitorDeviceName}"` (legacy per-monitor keys migrated once via `PerLayoutOverlayMigrated` in `DataService.cs`). NEVER fall back to a shared per-monitor key at runtime or clicking one layout will teleport another layout's button.
   - **Natural Z-Order Stack & Toggle Colors (CRITICAL):**
     - **Idle/Inactive:** Dark slate `#1A1A1A`, cyan `#48D4DF` accent + `▲`. **Active/Raised:** Warm dark orange `#1E1813` fill, `#B86D24` border, `#E88A2E` strip, `#F29F4B` `▼` icon.
     - **Switching Layout A (orange) → Layout B (cyan):** Raises Layout B on top of Layout A **without** pushing Layout A to `HWND_BOTTOM`. If Layout A was Pinned, demote it only to `HWND_NOTOPMOST` and record its HWNDs in `_pushedDownHwnds` (so `ReconcilePinnedWindows()` won't fight back); Layout A stays naturally right beneath Layout B and its pill returns to Cyan.
     - **Clicking an already-orange pill (orange → cyan):** Pushes **ONLY that layout's windows** to `HWND_BOTTOM`, activates whatever visible non-tool window naturally sits directly underneath on that monitor (revealing the previous layout or window directly beneath it — NEVER skipping zoned windows to resurrect an ancient unlinked window), and leaves **ALL** layout pills **Cyan (`▲`)** (do NOT auto-turn another layout orange).
   - **Always-Above-All Topmost Watchdog (CRITICAL Win32 Invariant):**
     - `SetWindowPos(hwnd, HWND_TOPMOST, ...)` alone does **NOT** raise an already-topmost window above another `WS_EX_TOPMOST` window (such as a Pinned zone or competing topmost app). `EnsureTopMost()` MUST call `HWND_TOPMOST` followed by `HWND_TOP`, with a `HWND_NOTOPMOST → HWND_TOPMOST → HWND_TOP` hard fallback if `GetWindow(hwnd, GW_HWNDPREV)` still finds an overlapping window above it.
     - Backed by a 250ms `MaintainTopMost()` watchdog across all overlay buttons (skipping only sibling VibeWorkers overlay windows so pills don't fight each other).
7. **Always-on-Top Pinning Rules (Strict Invariants):**
   - **Default state:** Every zone MUST default to **`IsPinned = false`**. Cloned presets reset all zones to `IsPinned = false`.
   - **Exclusive single shared pin across all layouts (`WorkspaceSettings.PinnedPresetId`):** Only **ONE** layout can hold pinned zone(s) at any time.
   - **Per-zone control:** Within the pinned layout, individual zones can be toggled (`📌 Pinned` vs `Pin Off`).
   - **UI placement:** Circular cyan `📌` icon on the right edge of the pinned layout row in `SAVED LAYOUTS`; `📌 Pin All Zones` / `📌 Unpin Layout` button inside the `ZONES ON SCREEN X` header bar.
   - **No burying on Unpin:** Always pass `SWP_NOOWNERZORDER` and call `SetWindowPos(hwnd, HWND_TOP, ..., SWP_NOOWNERZORDER | SWP_SHOWWINDOW)`.
   - Temporarily lower pinned windows while `ZoneEditorWindow` is open (`SetEditorPaused(true/false)`), and always call `UnpinAllWindows()` on app exit.

### Tool 2 — Quick Lists
1. Keep manual **`+ App / Game (Browse)`** alongside **`🎮 Suggest Steam Games`** and **`📦 Suggest Installed Apps`**.
2. **Per-Game Remembered Steam Account Selection (`SteamAccountService`):**
   - Discovers remembered accounts from `<SteamRoot>\config\loginusers.vdf` (supporting modern Steam `"AutoLogin"` + `"timestamp"` + `"RememberPassword"` keys) and checks live active user via `HKCU\Software\Valve\Steam\ActiveProcess\ActiveUser` (`AccountID32 = SteamId64 - 76561197960265728UL`).
   - Stored per item on `QuickItem` (`SteamAccountName`, `SteamPersonaName`, `SteamId64`; blank = Default / Current Steam) and selectable from 3 places: inline **`👤 Account`** dark popup on Steam game cards in `QuickListsToolView` (searchable via Filter box), `QuickItemDialog`, and `SuggestionPickerDialog` (`SteamAccountBar`, deduplicating by `(Path, SteamAccountName)` so the same Steam game can be added for multiple accounts; preserve the `IEnumerable<string>` constructor overload for `LocknAppToolView` which hides the Steam bar).
   - **Safe Account-Switch Invariant:** If no specific account is assigned or Steam is already logged into that account, launch immediately (`steam://rungameid/<appid>` or `steam.exe -applaunch <appid>`). Otherwise, MUST gracefully run `steam.exe -shutdown`, wait for `steam.exe` exit + 450ms flush, update `HKCU\Software\Valve\Steam\AutoLoginUser` + `RememberPassword = 1` and atomically rewrite `loginusers.vdf` (`AutoLogin="1"` + newest `timestamp` on target, `AutoLogin="0"` on others), then launch `steam.exe -applaunch <appid> [args]`. Never log or commit private Steam account names or IDs.
3. Steam games store their real `.exe` or `librarycache` icon path in `QuickItem.IconPath`.
4. Support **drag-and-drop reordering** for both items (`⠿` grip or dragging card > 6px with `#48D4DF` top/bottom drop indicator lines) and lists in `MY LISTS`, without interfering with single-click launch or external Windows Explorer file drops.
5. Each item has a **`📋` Copy Folder Path** button (`CopyFolderPath_Click`) that copies the folder path for folders, the real containing install folder for `.exe`/files/`.lnk` shortcuts (resolving `.lnk` target via `WScript.Shell`) and Steam games (resolving `steamapps\common\<installdir>` from `appmanifest_*.acf`).
6. **`+ URL`** opens `QuickItemDialog` in dedicated URL-only mode with a browser picker (`DiscoveryService.DiscoverInstalledBrowsers()` + custom `Browse...` `.exe`), storing `QuickItem.BrowserPath`/`BrowserName`, displaying the browser badge & icon, and launching the URL directly with the chosen browser.

### Tool 3 — Lock Apps (Self-Control Blocker)
1. **Multi-List Management & Drag-to-Reorder:** Users manage multiple named `LockListProfile`s with per-target durations capped at **4 hours (240 min)**, can drag-and-drop reorder BOTH **`LOCK LISTS`** and **`TARGETS`** (`⠿` grip, ignoring drags inside `TextBox`/`Button`, preserving external Explorer `FileDrop`), and can lock a single list or combine multiple lists via `LockMultiListDialog`.
2. **Random 15-Char Unlock Password:** Generated cryptographically ONLY when clicking **Unlock** during an active lock session (never displayed locally), stored ONLY as a SHA-256 hash in memory, and emailed via Gmail SMTP (`stormspirit0530@gmail.com` default) to Recovery Email.
3. **Anti-Close & Anti-End-Task Invariants:**
   - While `LocknAppView.IsLockActive == true`, closing (`X`) or minimizing hides VibeWorkers cleanly to System Tray; `Exit`, Tray `Exit`, and `Alt+F4` are blocked with `LockBlockedPopupWindow`.
   - Detached `data\VibeWorkersGuard.exe` (distinct executable name, launched via short-lived `cmd /c start /B`) watches `MainMutexName` every 300ms and revives `VibeWorkers.exe --lock-revived` if End-Tasked; it **ONLY** enforces process kills while `VibeWorkers.exe` is dead so `VibeWorkers.exe` itself always displays `LockBlockedPopupWindow`.
   - On unlock (password verified or all timers reach `00:00:00`), all folder ACLs are released, `data\lock_session.dat` is deleted, HKCU Run key and `VibeWorkers_LockSessionWatch` scheduled task are removed, and `VibeWorkersGuard.exe` exits cleanly within 300ms.
4. **VAC Safety:** Process checks use `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION = 0x1000)` (pre-filtered by `ProcessName` when only `.exe` targets are active) — zero memory read/write, zero DLL injection, zero game file modification.
