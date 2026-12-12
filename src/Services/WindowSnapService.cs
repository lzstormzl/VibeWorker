using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using VibeWorkers.Models;

namespace VibeWorkers.Services;

public class WindowSnapService : IDisposable
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow",
        "Xaml_WindowedPopupClass",
        "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "TaskListThumbnailWnd"
    };

    private readonly DispatcherTimer _pollTimer;
    private readonly uint _ownProcessId;

    // ZoneId -> docked window HWND
    private readonly Dictionary<string, IntPtr> _zoneWindows = new(StringComparer.OrdinalIgnoreCase);
    // HWNDs currently pinned HWND_TOPMOST by VibeWorkers
    private readonly HashSet<IntPtr> _pinnedHwnds = new();
    // Monitors whose workzone is currently raised/active: MonitorDeviceName -> PresetId
    private readonly Dictionary<string, string> _raisedPresetByMonitor = new(StringComparer.OrdinalIgnoreCase);
    // HWNDs explicitly pushed down by the overlay button toggle (temporarily suppresses pinned re-topmost)
    private readonly HashSet<IntPtr> _pushedDownHwnds = new();

    private bool _wasLButtonDown;
    private bool _isDraggingWindow;
    private bool _dragCancelled;
    private bool _startedZoomed;
    private IntPtr _trackedHwnd;
    private Win32Native.RECT _initialRect;
    private ZoneRect? _hoveredZone;

    // Foreground group-raise tracking
    private IntPtr _lastForegroundHwnd;
    private bool _isRaisingGroup;
    private DateTime _lastRaiseUtc = DateTime.MinValue;
    private int _tickCounter;

    private bool _isWorkspaceActive = true;

    public bool IsWorkspaceActive => _isWorkspaceActive;
    public bool IsEnabled { get; set; } = true;
    public bool IsPausedForEditor { get; set; }
    public bool GroupRaiseOnFocus { get; set; } = true;
    public GroupRaiseScope GroupScope { get; set; } = GroupRaiseScope.AllZonesInLayout;
    public SnapTriggerMode TriggerMode { get; set; } = SnapTriggerMode.AutoOnDrag;
    public IReadOnlyList<ZoneRect> ActiveZones { get; set; } = Array.Empty<ZoneRect>();
    public IReadOnlyList<ZoneLayoutPreset> AllPresets { get; set; } = Array.Empty<ZoneLayoutPreset>();
    public string? ActivePresetId { get; set; }
    public string? PinnedPresetId { get; set; }
    public Func<IntPtr, bool>? IsInternalOverlayHwnd { get; set; }

    public event Action<bool, ZoneRect?>? OverlayStateChanged;
    public event Action<string>? StatusMessage;
    public event Action? LinkedWindowsChanged;
    public event Action? ZOrderEnforced;
    public event Action? OverlayTopMostCheckRequested;
    public event Action? RaiseStateChanged;

    public WindowSnapService()
    {
        _ownProcessId = (uint)Process.GetCurrentProcess().Id;
        _pollTimer = new DispatcherTimer(DispatcherPriority.Send)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _pollTimer.Tick += PollTick;
    }

    public void Start() => _pollTimer.Start();

    public void Stop()
    {
        _pollTimer.Stop();
        ResetDragState();
        UnpinAllWindows();
        OverlayStateChanged?.Invoke(false, null);
    }

    public void SetWorkspaceActive(bool active, bool announceStatus = false)
    {
        if (_isWorkspaceActive == active)
        {
            if (!active)
                OverlayStateChanged?.Invoke(false, null);
            return;
        }

        _isWorkspaceActive = active;
        if (!active)
        {
            ResetDragState();
            OverlayStateChanged?.Invoke(false, null);
            ReconcilePinnedWindows();
            if (announceStatus)
                StatusMessage?.Invoke("Workspace Zones OFF — snapping, Alt+Tab group, pins & overlay buttons paused");
        }
        else
        {
            SyncLinkedTitles();
            ReconcilePinnedWindows();
            RefreshOverlayVisibility();
            if (announceStatus)
                StatusMessage?.Invoke("Workspace Zones ON — all enabled workspace features active");
        }
    }

    public void SetEditorPaused(bool paused)
    {
        IsPausedForEditor = paused;
        if (paused)
        {
            // Temporarily drop pinned windows below the full-screen zone editor
            foreach (var hwnd in _pinnedHwnds.ToList())
            {
                if (Win32Native.IsWindow(hwnd))
                {
                    Win32Native.SetWindowPos(
                        hwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                        Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
                }
            }
        }
        else
        {
            ReconcilePinnedWindows();
        }
    }

    public void UnpinAllWindows()
    {
        IntPtr activeFg = Win32Native.GetForegroundWindow();
        const uint unpinFlags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;

        foreach (var hwnd in _pinnedHwnds.ToList())
        {
            if (Win32Native.IsWindow(hwnd))
            {
                Win32Native.SetWindowPos(hwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, unpinFlags);
                Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOP, 0, 0, 0, 0, unpinFlags | Win32Native.SWP_SHOWWINDOW);
            }
        }
        _pinnedHwnds.Clear();
        _pushedDownHwnds.Clear();
        _raisedPresetByMonitor.Clear();

        if (activeFg != IntPtr.Zero && Win32Native.IsWindow(activeFg))
        {
            Win32Native.SetWindowPos(activeFg, Win32Native.HWND_TOP, 0, 0, 0, 0, unpinFlags);
        }
    }

    /// <summary>
    /// Enforces the single global pinned layout rule: ONLY zones with IsPinned == true
    /// inside the single PinnedPresetId stay HWND_TOPMOST. All other previously pinned
    /// windows are cleanly returned to HWND_NOTOPMOST.
    /// </summary>
    public void ReconcilePinnedWindows(bool announceStatus = false)
    {
        PruneDeadWindows();

        var desired = new HashSet<IntPtr>();
        ZoneLayoutPreset? pinnedPreset = null;

        if (!IsPausedForEditor && _isWorkspaceActive && !string.IsNullOrEmpty(PinnedPresetId))
        {
            pinnedPreset = AllPresets.FirstOrDefault(p =>
                string.Equals(p.Id, PinnedPresetId, StringComparison.OrdinalIgnoreCase));

            if (pinnedPreset != null)
            {
                foreach (var zone in pinnedPreset.Zones)
                {
                    if (!zone.IsPinned) continue;
                    if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd))
                    {
                        if (announceStatus)
                            _pushedDownHwnds.Remove(hwnd);
                        if (!_pushedDownHwnds.Contains(hwnd))
                            desired.Add(hwnd);
                    }
                }
            }
        }

        const uint unpinFlags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;
        const uint pinFlags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW;
        bool hadAccessDenied = false;

        // 1. Unpin any window no longer in the single pinned layout's pinned zones —
        //    keep non-pushed-down windows at the top of the normal Z-band instead of sinking behind other windows!
        IntPtr activeFg = Win32Native.GetForegroundWindow();
        var unpinnedList = new List<IntPtr>();
        foreach (var oldHwnd in _pinnedHwnds.ToList())
        {
            if (desired.Contains(oldHwnd)) continue;
            if (Win32Native.IsWindow(oldHwnd))
            {
                Win32Native.SetWindowPos(oldHwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, unpinFlags);
                if (!_pushedDownHwnds.Contains(oldHwnd))
                {
                    Win32Native.SetWindowPos(oldHwnd, Win32Native.HWND_TOP, 0, 0, 0, 0, unpinFlags | Win32Native.SWP_SHOWWINDOW);
                    unpinnedList.Add(oldHwnd);
                }
            }
            _pinnedHwnds.Remove(oldHwnd);
        }

        // Keep the active window (e.g. VibeWorkers) accessible on top if it isn't one of the unpinned windows
        if (unpinnedList.Count > 0 && activeFg != IntPtr.Zero && Win32Native.IsWindow(activeFg) && !unpinnedList.Contains(activeFg))
        {
            Win32Native.SetWindowPos(activeFg, Win32Native.HWND_TOP, 0, 0, 0, 0, unpinFlags);
        }

        // 2. Pin all desired windows Always-on-Top (real WS_EX_TOPMOST)
        foreach (var hwnd in desired)
        {
            if (Win32Native.IsIconic(hwnd))
            {
                Win32Native.ShowWindow(hwnd, Win32Native.SW_SHOWNOACTIVATE);
                if (Win32Native.IsIconic(hwnd))
                    Win32Native.ShowWindow(hwnd, Win32Native.SW_RESTORE);
            }

            if (!Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, pinFlags))
            {
                if (Marshal.GetLastWin32Error() == 5)
                    hadAccessDenied = true;
            }
            else if (!Win32Native.IsWindowTopMost(hwnd))
            {
                // Retry once without SWP_SHOWWINDOW for stubborn custom-chrome apps
                Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, unpinFlags);
            }
            _pinnedHwnds.Add(hwnd);
        }

        if (desired.Count > 0)
        {
            ZOrderEnforced?.Invoke();
        }

        if (announceStatus)
        {
            if (pinnedPreset == null)
            {
                StatusMessage?.Invoke("Unpinned — all zone windows returned to normal");
            }
            else if (hadAccessDenied)
            {
                StatusMessage?.Invoke($"📌 Pinned \"{pinnedPreset.Name}\" (⚠ some elevated apps require VibeWorkers as Admin)");
            }
            else if (desired.Count == 0)
            {
                int pinZoneCount = pinnedPreset.Zones.Count(z => z.IsPinned);
                StatusMessage?.Invoke($"📌 {pinZoneCount} zone(s) armed Always-on-Top in \"{pinnedPreset.Name}\" — drag a window in or click Detect Open Windows");
            }
            else
            {
                StatusMessage?.Invoke($"📌 Pinned {desired.Count} window(s) Always-on-Top in \"{pinnedPreset.Name}\"");
            }
        }
    }

    private void EnforcePinnedTopMost()
    {
        if (IsPausedForEditor || !_isWorkspaceActive || _pinnedHwnds.Count == 0)
            return;

        const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE;
        bool enforced = false;
        foreach (var hwnd in _pinnedHwnds.ToList())
        {
            if (!Win32Native.IsWindow(hwnd))
            {
                _pinnedHwnds.Remove(hwnd);
                continue;
            }

            if (Win32Native.IsIconic(hwnd) || _pushedDownHwnds.Contains(hwnd))
                continue;

            Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
            enforced = true;
        }

        if (enforced)
        {
            ZOrderEnforced?.Invoke();
        }
    }

    public void RefreshOverlayVisibility()
    {
        if (!IsEnabled || !_isWorkspaceActive || IsPausedForEditor || ActiveZones.Count == 0)
        {
            OverlayStateChanged?.Invoke(false, null);
            return;
        }

        if (TriggerMode == SnapTriggerMode.AlwaysShowOverlay)
        {
            OverlayStateChanged?.Invoke(true, _hoveredZone);
        }
        else if (!_isDraggingWindow)
        {
            OverlayStateChanged?.Invoke(false, null);
        }
    }

    public void UnlinkZone(string zoneId)
    {
        if (_zoneWindows.Remove(zoneId))
        {
            SyncLinkedTitles();
            ReconcilePinnedWindows();
            LinkedWindowsChanged?.Invoke();
        }
    }

    public int ResnapLinkedWindows(IEnumerable<ZoneRect> zones)
    {
        PruneDeadWindows();
        int moved = 0;
        foreach (var zone in zones)
        {
            if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd))
            {
                SnapWindowToZone(hwnd, zone);
                moved++;
            }
        }
        return moved;
    }

    public void ClearAllLinks()
    {
        if (_zoneWindows.Count == 0) return;
        _zoneWindows.Clear();
        SyncLinkedTitles();
        ReconcilePinnedWindows();
        LinkedWindowsChanged?.Invoke();
        StatusMessage?.Invoke("Cleared all linked zone windows");
    }

    /// <summary>
    /// Scans currently open visible windows and links any window already positioned inside a zone.
    /// </summary>
    public int DetectWindowsInZones(bool replaceExisting = false, IReadOnlyList<ZoneRect>? targetZones = null)
    {
        var zonesToScan = targetZones ?? ActiveZones;
        if (zonesToScan.Count == 0) return 0;

        if (replaceExisting)
        {
            foreach (var z in zonesToScan)
                _zoneWindows.Remove(z.Id);
        }

        PruneDeadWindows();

        var assignedHwnds = new HashSet<IntPtr>(_zoneWindows.Values);
        var openWindows = new List<(IntPtr Hwnd, Win32Native.RECT VisibleRect)>();

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (!IsSnappableWindow(hwnd) || Win32Native.IsZoomed(hwnd))
                return true;

            if (TryGetVisibleBounds(hwnd, out var visRect))
            {
                openWindows.Add((hwnd, visRect));
            }
            return true;
        }, IntPtr.Zero);

        int newlyLinked = 0;
        foreach (var zone in zonesToScan)
        {
            if (_zoneWindows.ContainsKey(zone.Id))
                continue;

            foreach (var (hwnd, rect) in openWindows)
            {
                if (assignedHwnds.Contains(hwnd))
                    continue;

                if (IsRectMatchingZone(rect, zone))
                {
                    _zoneWindows[zone.Id] = hwnd;
                    assignedHwnds.Add(hwnd);
                    newlyLinked++;
                    break;
                }
            }
        }

        SyncLinkedTitles();
        ReconcilePinnedWindows();
        LinkedWindowsChanged?.Invoke();

        if (newlyLinked > 0)
            StatusMessage?.Invoke($"Linked {newlyLinked} open window(s) into workspace zones");

        return newlyLinked;
    }

    public bool IsPresetRaisedOnMonitor(string presetId, string monitorDeviceName)
    {
        if (string.IsNullOrEmpty(presetId) || string.IsNullOrEmpty(monitorDeviceName))
            return false;

        return _raisedPresetByMonitor.TryGetValue(monitorDeviceName, out var currentPresetId) &&
               string.Equals(currentPresetId, presetId, StringComparison.OrdinalIgnoreCase);
    }

    public int GetLinkedWindowCountForPresetOnMonitor(ZoneLayoutPreset preset, string monitorDeviceName)
    {
        if (preset == null || string.IsNullOrEmpty(monitorDeviceName) || preset.Zones.Count == 0)
            return 0;

        var monitors = MonitorService.GetMonitors();
        var seen = new HashSet<IntPtr>();
        foreach (var zone in preset.Zones)
        {
            var zMon = MonitorService.FindMonitorForZone(zone, monitors);
            if (zMon == null || !string.Equals(zMon.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd))
                seen.Add(hwnd);
        }
        return seen.Count;
    }

    /// <summary>
    /// Brings all linked windows in the active layout (or a specific monitor) to the front together.
    /// </summary>
    public int BringAllZonedWindowsToFront(string? onlyMonitorDeviceName = null)
    {
        var activePreset = !string.IsNullOrEmpty(ActivePresetId)
            ? AllPresets.FirstOrDefault(p => string.Equals(p.Id, ActivePresetId, StringComparison.OrdinalIgnoreCase))
            : AllPresets.FirstOrDefault();

        if (activePreset != null)
        {
            return BringPresetWindowsToFront(activePreset, onlyMonitorDeviceName);
        }

        StatusMessage?.Invoke("No active layout preset selected");
        return 0;
    }

    /// <summary>
    /// Brings all linked windows of a specific layout preset (optionally filtered to one monitor)
    /// to the front, smoothly pushing any previously raised layout on the same screen behind.
    /// </summary>
    public int BringPresetWindowsToFront(ZoneLayoutPreset preset, string? onlyMonitorDeviceName = null)
    {
        PruneDeadWindows();

        var monitors = MonitorService.GetMonitors();
        DisplayScreenInfo? targetMon = !string.IsNullOrEmpty(onlyMonitorDeviceName)
            ? monitors.FirstOrDefault(m => string.Equals(m.DeviceName, onlyMonitorDeviceName, StringComparison.OrdinalIgnoreCase))
            : null;

        List<ZoneRect> targetZones;
        if (!string.IsNullOrEmpty(onlyMonitorDeviceName))
        {
            targetZones = preset.Zones.Where(z =>
            {
                var zMon = MonitorService.FindMonitorForZone(z, monitors);
                return zMon != null && string.Equals(zMon.DeviceName, onlyMonitorDeviceName, StringComparison.OrdinalIgnoreCase);
            }).ToList();
        }
        else
        {
            targetZones = preset.Zones.ToList();
        }

        if (targetZones.Count == 0)
        {
            StatusMessage?.Invoke(targetMon != null
                ? $"No zones in \"{preset.Name}\" on Screen {targetMon.DisplayNumber}"
                : $"No zones configured in \"{preset.Name}\"");
            return 0;
        }

        // Auto-detect any unlinked open windows already sitting in target zones without stealing windows linked to other layouts
        bool hasUnlinkedZone = targetZones.Any(z => !_zoneWindows.TryGetValue(z.Id, out var h) || !Win32Native.IsWindow(h));
        if (hasUnlinkedZone)
        {
            DetectWindowsInZones(false, targetZones);
        }

        var targets = new List<IntPtr>();
        foreach (var zone in targetZones)
        {
            if (!_zoneWindows.TryGetValue(zone.Id, out var hwnd)) continue;
            if (!Win32Native.IsWindow(hwnd)) continue;

            if (!targets.Contains(hwnd))
                targets.Add(hwnd);
        }

        if (targets.Count == 0)
        {
            if (targetMon != null && IsPresetRaisedOnMonitor(preset.Id, targetMon.DeviceName))
            {
                _raisedPresetByMonitor.Remove(targetMon.DeviceName);
                RaiseStateChanged?.Invoke();
            }

            StatusMessage?.Invoke(targetMon != null
                ? $"No windows linked to \"{preset.Name}\" on Screen {targetMon.DisplayNumber} yet — drag windows into zones first"
                : $"No windows linked to \"{preset.Name}\" yet — drag windows into zones first");
            return 0;
        }

        var affectedMonitors = targetZones
            .Select(z => MonitorService.FindMonitorForZone(z, monitors))
            .Where(m => m != null)
            .DistinctBy(m => m!.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var targetSet = new HashSet<IntPtr>(targets);

        // Preserve natural Z-order stack: if the previous layout on this screen was Pinned (TopMost),
        // demote it only to top of the normal band (HWND_NOTOPMOST, NOT HWND_BOTTOM!) so it stays directly underneath
        // the newly raised layout instead of sinking behind old unlinked windows.
        const uint backFlags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;
        foreach (var mon in affectedMonitors)
        {
            if (mon == null) continue;
            if (_raisedPresetByMonitor.TryGetValue(mon.DeviceName, out var prevPresetId) &&
                !string.Equals(prevPresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
            {
                var prevPreset = AllPresets.FirstOrDefault(p =>
                    string.Equals(p.Id, prevPresetId, StringComparison.OrdinalIgnoreCase));
                if (prevPreset != null)
                {
                    foreach (var pz in prevPreset.Zones)
                    {
                        var pMon = MonitorService.FindMonitorForZone(pz, monitors);
                        if (pMon == null || !string.Equals(pMon.DeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (_zoneWindows.TryGetValue(pz.Id, out var prevHwnd) &&
                            Win32Native.IsWindow(prevHwnd) &&
                            !targetSet.Contains(prevHwnd) &&
                            Win32Native.IsWindowTopMost(prevHwnd))
                        {
                            _pushedDownHwnds.Add(prevHwnd);
                            Win32Native.SetWindowPos(prevHwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, backFlags);
                        }
                    }
                }
            }
        }

        // Clear any push-down suppression on the newly raised layout's windows
        foreach (var h in targets)
            _pushedDownHwnds.Remove(h);
        if (!string.IsNullOrEmpty(PinnedPresetId))
            ReconcilePinnedWindows();

        _isRaisingGroup = true;
        _lastRaiseUtc = DateTime.UtcNow;
        try
        {
            IntPtr leader = targets[0];
            var siblings = targets.Skip(1).ToList();

            Win32Native.AllowSetForegroundWindow(-1);
            if (Win32Native.IsIconic(leader))
                Win32Native.ShowWindow(leader, Win32Native.SW_RESTORE);
            Win32Native.SetForegroundWindow(leader);
            _lastForegroundHwnd = leader;

            bool accessDenied = PromoteWindowsAtomic(siblings, leader);

            foreach (var mon in affectedMonitors)
            {
                if (mon != null)
                    _raisedPresetByMonitor[mon.DeviceName] = preset.Id;
            }
            RaiseStateChanged?.Invoke();

            // Second settle pass at 120ms handles async WM_ACTIVATEAPP / Slate reordering (e.g. Unreal Engine + Explorer)
            var capturedSiblings = siblings.ToList();
            var settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
                if (!Win32Native.IsWindow(leader) || _pushedDownHwnds.Contains(leader)) return;
                PromoteWindowsAtomic(capturedSiblings, leader);
            };
            settleTimer.Start();

            // Extra 280ms overlay-topmost reinforcement catches late async cross-process activation (e.g. Unreal/Maya/Chrome)
            var overlayReinforceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
            overlayReinforceTimer.Tick += (_, _) =>
            {
                overlayReinforceTimer.Stop();
                ZOrderEnforced?.Invoke();
            };
            overlayReinforceTimer.Start();

            string screenSuffix = targetMon != null ? $" on Screen {targetMon.DisplayNumber}" : string.Empty;
            StatusMessage?.Invoke(accessDenied
                ? $"Raised \"{preset.Name}\" ({targets.Count} window(s){screenSuffix}) (⚠ some need VibeWorkers Run as Administrator)"
                : $"Switched to \"{preset.Name}\" ({targets.Count} window(s){screenSuffix})");
            return targets.Count;
        }
        finally
        {
            _isRaisingGroup = false;
        }
    }

    /// <summary>
    /// Pushes all linked windows of a specific layout preset on the given monitor down to the bottom layer,
    /// leaving all other layouts' buttons cyan (not auto-activating another layout).
    /// </summary>
    public int SendPresetWindowsToBack(ZoneLayoutPreset preset, string monitorDeviceName)
    {
        PruneDeadWindows();

        var monitors = MonitorService.GetMonitors();
        var targetMon = monitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase));

        if (IsPresetRaisedOnMonitor(preset.Id, monitorDeviceName))
        {
            _raisedPresetByMonitor.Remove(monitorDeviceName);
        }

        var targets = new List<IntPtr>();
        foreach (var zone in preset.Zones)
        {
            var zMon = MonitorService.FindMonitorForZone(zone, monitors);
            if (zMon == null || !string.Equals(zMon.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd) && !targets.Contains(hwnd))
                targets.Add(hwnd);
        }

        if (targets.Count == 0)
        {
            RaiseStateChanged?.Invoke();
            return 0;
        }

        _isRaisingGroup = true;
        _lastRaiseUtc = DateTime.UtcNow;
        bool hadAccessDenied = false;

        try
        {
            const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;

            foreach (var h in targets)
            {
                _pushedDownHwnds.Add(h);
                if (Win32Native.IsWindowTopMost(h))
                {
                    Win32Native.SetWindowPos(h, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
                }

                if (!Win32Native.SetWindowPos(h, Win32Native.HWND_BOTTOM, 0, 0, 0, 0, flags))
                {
                    if (Marshal.GetLastWin32Error() == 5)
                        hadAccessDenied = true;
                }
            }

            // Focus whatever window naturally sits directly underneath on this screen (excluding ONLY the layout just pushed down)
            var targetSet = new HashSet<IntPtr>(targets);
            IntPtr underHwnd = targetMon != null
                ? FindTopVisibleWindowOnMonitor(targetMon, targetSet)
                : IntPtr.Zero;

            if (underHwnd != IntPtr.Zero && Win32Native.IsWindow(underHwnd))
            {
                Win32Native.AllowSetForegroundWindow(-1);
                Win32Native.SetForegroundWindow(underHwnd);
                _lastForegroundHwnd = underHwnd;
            }

            ZOrderEnforced?.Invoke();
            RaiseStateChanged?.Invoke();

            string screenSuffix = targetMon != null ? $" on Screen {targetMon.DisplayNumber}" : string.Empty;
            StatusMessage?.Invoke(hadAccessDenied
                ? $"Sent \"{preset.Name}\" to bottom{screenSuffix} (⚠ some need VibeWorkers Run as Administrator)"
                : $"Sent \"{preset.Name}\" ({targets.Count} window(s){screenSuffix}) to bottom layer");
            return targets.Count;
        }
        finally
        {
            _isRaisingGroup = false;
        }
    }

    private void PollTick(object? sender, EventArgs e)
    {
        if (!_isWorkspaceActive)
        {
            if (_isDraggingWindow)
            {
                ResetDragState();
                OverlayStateChanged?.Invoke(false, null);
            }
            return;
        }

        _tickCounter++;
        if (_tickCounter % 8 == 0 && !IsPausedForEditor)
        {
            OverlayTopMostCheckRequested?.Invoke();
        }
        if (_tickCounter % 12 == 0 && !IsPausedForEditor && _pinnedHwnds.Count > 0)
        {
            // Keep pinned zones locked above everything if another app drops their topmost flag
            bool reasserted = false;
            foreach (var hwnd in _pinnedHwnds.ToList())
            {
                if (Win32Native.IsWindow(hwnd) && !Win32Native.IsIconic(hwnd) && !_pushedDownHwnds.Contains(hwnd) && !Win32Native.IsWindowTopMost(hwnd))
                {
                    Win32Native.SetWindowPos(
                        hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
                    reasserted = true;
                }
            }

            if (reasserted)
            {
                ZOrderEnforced?.Invoke();
            }
        }
        if (_tickCounter >= 40) // ~1 second periodic title sync & cleanup
        {
            _tickCounter = 0;
            if (PruneDeadWindows() || SyncLinkedTitles())
            {
                ReconcilePinnedWindows();
                LinkedWindowsChanged?.Invoke();
            }

            if (_raisedPresetByMonitor.Count > 0 && (DateTime.UtcNow - _lastRaiseUtc).TotalMilliseconds >= 300)
            {
                SyncRaisedMonitorStates();
            }
        }

        // Foreground Alt+Tab / Taskbar Group-Raise check
        CheckForegroundGroupRaise();

        if (!IsEnabled || IsPausedForEditor || ActiveZones.Count == 0)
        {
            if (_isDraggingWindow)
            {
                ResetDragState();
                OverlayStateChanged?.Invoke(false, null);
            }
            return;
        }

        bool isLDown = Win32Native.IsKeyDown(Win32Native.VK_LBUTTON);

        if (isLDown && !_wasLButtonDown)
        {
            BeginTrackingCandidate();
        }
        else if (isLDown && _wasLButtonDown)
        {
            UpdateTracking();
        }
        else if (!isLDown && _wasLButtonDown)
        {
            FinishTracking();
        }

        _wasLButtonDown = isLDown;
    }

    private void CheckForegroundGroupRaise()
    {
        if (!_isWorkspaceActive || IsPausedForEditor || _isDraggingWindow || _isRaisingGroup)
            return;

        // Wait until Alt key is released so we don't fire mid Alt+Tab cycling
        if (Win32Native.IsKeyDown(Win32Native.VK_MENU))
            return;

        IntPtr fg = Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _lastForegroundHwnd)
            return;

        if (IsTransientShellWindow(fg) || IsInternalOverlayHwnd?.Invoke(fg) == true)
            return;

        IntPtr prevFg = _lastForegroundHwnd;
        _lastForegroundHwnd = fg;

        // Whenever user switches into another app, ensure pinned zone windows stay locked on top (even if only 1 window is pinned)
        if (_pinnedHwnds.Count > 0 && !_pinnedHwnds.Contains(fg))
        {
            EnforcePinnedTopMost();
        }

        // Always keep floating overlay buttons above whatever window just became foreground (especially pinned/topmost windows!)
        ZOrderEnforced?.Invoke();

        var leaderZone = FindZoneForHwnd(fg);
        if (leaderZone == null)
        {
            if (_raisedPresetByMonitor.Count > 0 && (DateTime.UtcNow - _lastRaiseUtc).TotalMilliseconds >= 300)
            {
                SyncRaisedMonitorStates();
            }
            return;
        }

        // User manually switched back into a zoned window: clear any push-down suppression for it
        if (_pushedDownHwnds.Remove(fg))
        {
            ReconcilePinnedWindows();
        }

        if (!GroupRaiseOnFocus || _zoneWindows.Count < 2)
            return;

        // Avoid rapid re-triggers
        if ((DateTime.UtcNow - _lastRaiseUtc).TotalMilliseconds < 220)
            return;

        // Only raise the group when switching FROM an outside window INTO the workspace group
        var prevZone = FindZoneForHwnd(prevFg);
        if (prevZone != null && AreZonesInSameRaiseGroup(leaderZone, prevZone))
            return;

        RaiseGroupWithLeader(fg, leaderZone);
    }

    private void RaiseGroupWithLeader(IntPtr leaderHwnd, ZoneRect leaderZone)
    {
        PruneDeadWindows();

        var monitors = GroupScope == GroupRaiseScope.SameScreenOnly
            ? MonitorService.GetMonitors()
            : null;
        var leaderMon = monitors != null
            ? MonitorService.FindMonitorForZone(leaderZone, monitors)
            : null;

        var siblings = new List<IntPtr>();
        foreach (var zone in ActiveZones)
        {
            if (!_zoneWindows.TryGetValue(zone.Id, out var hwnd))
                continue;
            if (hwnd == leaderHwnd || !Win32Native.IsWindow(hwnd))
                continue;

            if (monitors != null && leaderMon != null)
            {
                var zMon = MonitorService.FindMonitorForZone(zone, monitors);
                if (zMon == null || !string.Equals(zMon.DeviceName, leaderMon.DeviceName, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!siblings.Contains(hwnd))
                siblings.Add(hwnd);
        }

        if (siblings.Count == 0)
            return;

        _pushedDownHwnds.Remove(leaderHwnd);
        foreach (var sib in siblings)
            _pushedDownHwnds.Remove(sib);

        var allMonitors = monitors ?? MonitorService.GetMonitors();
        var raisedMons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lm = MonitorService.FindMonitorForZone(leaderZone, allMonitors);
        if (lm != null) raisedMons.Add(lm.DeviceName);
        if (GroupScope == GroupRaiseScope.AllZonesInLayout)
        {
            foreach (var z in ActiveZones)
            {
                if (_zoneWindows.TryGetValue(z.Id, out var h) && (h == leaderHwnd || siblings.Contains(h)))
                {
                    var zm = MonitorService.FindMonitorForZone(z, allMonitors);
                    if (zm != null) raisedMons.Add(zm.DeviceName);
                }
            }
        }

        _isRaisingGroup = true;
        _lastRaiseUtc = DateTime.UtcNow;

        try
        {
            bool accessDenied = PromoteWindowsAtomic(siblings, leaderHwnd);

            if (!string.IsNullOrEmpty(ActivePresetId))
            {
                foreach (var monDev in raisedMons)
                    _raisedPresetByMonitor[monDev] = ActivePresetId;
            }
            if (raisedMons.Count > 0)
                RaiseStateChanged?.Invoke();

            // Second settle pass after 120ms catches Unreal Engine / Maya async WM_ACTIVATEAPP Z-order shuffling
            var capturedSiblings = siblings.ToList();
            var settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
                if (_pushedDownHwnds.Contains(leaderHwnd)) return;
                IntPtr currentFg = Win32Native.GetForegroundWindow();
                // Keep lifting only if user is still focused on the leader or another window in the same group
                if (currentFg != leaderHwnd && FindZoneForHwnd(currentFg) == null)
                    return;

                PromoteWindowsAtomic(capturedSiblings, leaderHwnd);
            };
            settleTimer.Start();

            StatusMessage?.Invoke(accessDenied
                ? $"Alt+Tab Group Raise (⚠ some elevated apps require VibeWorkers as Admin)"
                : $"Alt+Tab Group Raise → {siblings.Count + 1} workspace windows brought to front");
        }
        finally
        {
            _isRaisingGroup = false;
        }
    }

    /// <summary>
    /// Unconditionally lifts heterogeneous windows (e.g., Explorer + Unreal Engine + Maya) above all
    /// background windows using atomic HWND_TOPMOST -> HWND_NOTOPMOST promotion, preserving focus on leader.
    /// </summary>
    private bool PromoteWindowsAtomic(IReadOnlyList<IntPtr> siblings, IntPtr leaderHwnd)
    {
        bool hadAccessDenied = false;

        // Order: siblings first, leader last -> so after releasing to NOTOPMOST,
        // Z-order becomes [leader (top)] -> [siblings...] -> [all other windows]
        var ordered = new List<IntPtr>(siblings.Count + 1);
        foreach (var sib in siblings)
        {
            if (sib != IntPtr.Zero && sib != leaderHwnd && Win32Native.IsWindow(sib) && !ordered.Contains(sib))
                ordered.Add(sib);
        }
        if (leaderHwnd != IntPtr.Zero && Win32Native.IsWindow(leaderHwnd))
            ordered.Add(leaderHwnd);

        if (ordered.Count == 0)
            return false;

        // 1. Restore any minimized windows cleanly (with SW_RESTORE fallback for stubborn Slate/Qt windows)
        bool restoredWithActivation = false;
        foreach (var h in ordered)
        {
            if (Win32Native.IsIconic(h))
            {
                Win32Native.ShowWindow(h, Win32Native.SW_SHOWNOACTIVATE);
                if (Win32Native.IsIconic(h))
                {
                    Win32Native.ShowWindow(h, Win32Native.SW_RESTORE);
                    restoredWithActivation = true;
                }
            }
        }

        // Remember which windows were intentionally pinned Always-on-Top (either by VibeWorkers or the user)
        var alreadyTopMost = new HashSet<IntPtr>();
        foreach (var h in ordered)
        {
            if (_pinnedHwnds.Contains(h) || Win32Native.IsWindowTopMost(h))
                alreadyTopMost.Add(h);
        }

        const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_NOOWNERZORDER;

        // 2. Pass 1: Promote EVERY window in the group into the Topmost Z-band (bypasses cross-process Z-order blocks)
        foreach (var h in ordered)
        {
            if (!Win32Native.SetWindowPos(h, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, flags))
            {
                if (Marshal.GetLastWin32Error() == 5)
                    hadAccessDenied = true;
            }
        }

        // 3. Pass 2: Release non-pinned windows back to HWND_NOTOPMOST in the same order
        // Each HWND_NOTOPMOST places the window at the very TOP of the normal Z-band!
        foreach (var h in ordered)
        {
            if (alreadyTopMost.Contains(h))
                continue;

            if (!Win32Native.SetWindowPos(h, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags))
            {
                if (Marshal.GetLastWin32Error() == 5)
                    hadAccessDenied = true;
            }
        }

        // If a minimized Unreal/Qt sibling required SW_RESTORE (which stole activation), return focus to leader
        if (restoredWithActivation && leaderHwnd != IntPtr.Zero && Win32Native.IsWindow(leaderHwnd))
        {
            Win32Native.SetForegroundWindow(leaderHwnd);
        }

        ZOrderEnforced?.Invoke();
        return hadAccessDenied;
    }

    private static bool IsRectMatchingZone(Win32Native.RECT rect, ZoneRect zone)
    {
        if (Math.Abs(rect.Left - zone.X) <= 44 &&
            Math.Abs(rect.Top - zone.Y) <= 44 &&
            Math.Abs(rect.Width - zone.Width) <= 64 &&
            Math.Abs(rect.Height - zone.Height) <= 64)
        {
            return true;
        }

        // Also match by >= 72% IoU (handles Unreal Engine / Maya windows with custom Slate borders or min-size clamping)
        int interLeft = Math.Max(rect.Left, zone.X);
        int interTop = Math.Max(rect.Top, zone.Y);
        int interRight = Math.Min(rect.Right, zone.X + zone.Width);
        int interBottom = Math.Min(rect.Bottom, zone.Y + zone.Height);

        if (interRight <= interLeft || interBottom <= interTop)
            return false;

        double interArea = (double)(interRight - interLeft) * (interBottom - interTop);
        double rectArea = (double)rect.Width * rect.Height;
        double zoneArea = (double)zone.Width * zone.Height;
        double unionArea = rectArea + zoneArea - interArea;

        return unionArea > 0 && (interArea / unionArea) >= 0.72;
    }

    private ZoneRect? FindZoneForHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        foreach (var zone in ActiveZones)
        {
            if (_zoneWindows.TryGetValue(zone.Id, out var linked) && linked == hwnd)
                return zone;
        }
        return null;
    }

    private bool AreZonesInSameRaiseGroup(ZoneRect a, ZoneRect b)
    {
        if (GroupScope == GroupRaiseScope.AllZonesInLayout)
            return true;

        var monitors = MonitorService.GetMonitors();
        var ma = MonitorService.FindMonitorForZone(a, monitors);
        var mb = MonitorService.FindMonitorForZone(b, monitors);
        return ma != null && mb != null &&
               string.Equals(ma.DeviceName, mb.DeviceName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTransientShellWindow(IntPtr hwnd)
    {
        string cls = Win32Native.GetWindowClassName(hwnd);
        return IgnoredClasses.Contains(cls);
    }

    private void BeginTrackingCandidate()
    {
        ResetDragState();

        if (!Win32Native.GetCursorPos(out var pt))
            return;

        IntPtr underCursor = Win32Native.WindowFromPoint(pt);
        IntPtr root = underCursor != IntPtr.Zero
            ? Win32Native.GetAncestor(underCursor, Win32Native.GA_ROOT)
            : IntPtr.Zero;

        if (!IsSnappableWindow(root))
        {
            root = Win32Native.GetForegroundWindow();
            if (!IsSnappableWindow(root))
                return;
        }

        if (!Win32Native.GetWindowRect(root, out var rect))
            return;

        _trackedHwnd = root;
        _initialRect = rect;
        _startedZoomed = Win32Native.IsZoomed(root);
    }

    private void UpdateTracking()
    {
        if (_trackedHwnd == IntPtr.Zero || _dragCancelled)
            return;

        if (_isDraggingWindow && (Win32Native.IsKeyDown(Win32Native.VK_RBUTTON) || Win32Native.IsKeyDown(Win32Native.VK_ESCAPE)))
        {
            _dragCancelled = true;
            _hoveredZone = null;
            bool keepVisible = TriggerMode == SnapTriggerMode.AlwaysShowOverlay;
            OverlayStateChanged?.Invoke(keepVisible, null);
            return;
        }

        if (!Win32Native.GetWindowRect(_trackedHwnd, out var currentRect))
        {
            ResetDragState();
            return;
        }

        if (!_isDraggingWindow)
        {
            int dx = Math.Abs(currentRect.Left - _initialRect.Left);
            int dy = Math.Abs(currentRect.Top - _initialRect.Top);
            bool sameSize = Math.Abs(currentRect.Width - _initialRect.Width) <= 2 &&
                            Math.Abs(currentRect.Height - _initialRect.Height) <= 2;
            bool unmaximizedByDrag = _startedZoomed && !Win32Native.IsZoomed(_trackedHwnd);

            if ((dx > 6 || dy > 6) && (sameSize || unmaximizedByDrag))
            {
                _isDraggingWindow = true;
            }
            else
            {
                return;
            }
        }

        bool shiftHeld = Win32Native.IsKeyDown(Win32Native.VK_SHIFT);
        bool snapActive = TriggerMode switch
        {
            SnapTriggerMode.HoldShiftOnDrag => shiftHeld,
            SnapTriggerMode.AutoOnDrag => true,
            SnapTriggerMode.AlwaysShowOverlay => true,
            _ => true
        };

        if (!snapActive)
        {
            _hoveredZone = null;
            OverlayStateChanged?.Invoke(false, null);
            return;
        }

        if (!Win32Native.GetCursorPos(out var pt))
            return;

        var hit = FindZoneAt(pt.X, pt.Y);
        _hoveredZone = hit;
        OverlayStateChanged?.Invoke(true, hit);
    }

    private void FinishTracking()
    {
        if (_isDraggingWindow && _trackedHwnd != IntPtr.Zero)
        {
            bool shiftHeld = Win32Native.IsKeyDown(Win32Native.VK_SHIFT);
            bool shouldSnap = !_dragCancelled && _hoveredZone != null &&
                              (TriggerMode != SnapTriggerMode.HoldShiftOnDrag || shiftHeld);

            if (shouldSnap && _hoveredZone != null)
            {
                SnapWindowToZone(_trackedHwnd, _hoveredZone);
            }
            else
            {
                // If a linked window was intentionally dragged far away out of its zone, unlink it
                var existingZone = FindZoneForHwnd(_trackedHwnd);
                if (existingZone != null && Win32Native.GetWindowRect(_trackedHwnd, out var endRect))
                {
                    int movedX = Math.Abs(endRect.Left - _initialRect.Left);
                    int movedY = Math.Abs(endRect.Top - _initialRect.Top);
                    if (movedX > 64 || movedY > 64)
                    {
                        _zoneWindows.Remove(existingZone.Id);
                        SyncLinkedTitles();
                        ReconcilePinnedWindows();
                        LinkedWindowsChanged?.Invoke();
                    }
                }
            }
        }

        bool wasDragging = _isDraggingWindow;
        ResetDragState();
        if (wasDragging)
        {
            bool keepVisible = IsEnabled && !IsPausedForEditor && TriggerMode == SnapTriggerMode.AlwaysShowOverlay && ActiveZones.Count > 0;
            OverlayStateChanged?.Invoke(keepVisible, null);
        }
    }

    private void ResetDragState()
    {
        _isDraggingWindow = false;
        _dragCancelled = false;
        _startedZoomed = false;
        _trackedHwnd = IntPtr.Zero;
        _hoveredZone = null;
    }

    private ZoneRect? FindZoneAt(int px, int py)
    {
        for (int i = ActiveZones.Count - 1; i >= 0; i--)
        {
            if (ActiveZones[i].Contains(px, py))
                return ActiveZones[i];
        }
        return null;
    }

    private bool IsSnappableWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd)) return false;

        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownProcessId) return false;

        string cls = Win32Native.GetWindowClassName(hwnd);
        if (IgnoredClasses.Contains(cls)) return false;

        if (!Win32Native.GetWindowRect(hwnd, out var rect)) return false;
        if (rect.Width < 120 || rect.Height < 80) return false;

        return true;
    }

    public void SnapWindowToZone(IntPtr hwnd, ZoneRect zone)
    {
        try
        {
            if (Win32Native.IsZoomed(hwnd))
            {
                Win32Native.ShowWindow(hwnd, Win32Native.SW_RESTORE);
            }

            ApplyWindowBounds(hwnd, zone);

            // Track this window inside this zone for Alt+Tab Group Raise
            var oldZoneIds = _zoneWindows.Where(kv => kv.Value == hwnd).Select(kv => kv.Key).ToList();
            foreach (var oldId in oldZoneIds)
                _zoneWindows.Remove(oldId);

            _zoneWindows[zone.Id] = hwnd;
            _pushedDownHwnds.Remove(hwnd);
            _lastForegroundHwnd = hwnd;
            SyncLinkedTitles();
            ReconcilePinnedWindows();
            LinkedWindowsChanged?.Invoke();

            // Second pass after 45ms handles cross-monitor DPI changes
            var secondPass = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
            secondPass.Tick += (_, _) =>
            {
                secondPass.Stop();
                if (Win32Native.IsWindowVisible(hwnd))
                {
                    ApplyWindowBounds(hwnd, zone);
                    ReconcilePinnedWindows();
                }
            };
            secondPass.Start();

            string title = Win32Native.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) title = "Window";
            StatusMessage?.Invoke($"Snapped \"{title}\" → {zone.Name} (linked to Alt+Tab group)");
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"Snap failed: {ex.Message}");
        }
    }

    private bool PruneDeadWindows()
    {
        bool changed = false;
        var deadKeys = _zoneWindows
            .Where(kv => !Win32Native.IsWindow(kv.Value))
            .Select(kv => kv.Key)
            .ToList();

        foreach (var k in deadKeys)
        {
            _zoneWindows.Remove(k);
            changed = true;
        }
        _pushedDownHwnds.RemoveWhere(h => !Win32Native.IsWindow(h));
        return changed;
    }

    private void SyncRaisedMonitorStates()
    {
        if (_raisedPresetByMonitor.Count == 0)
            return;

        bool changed = false;
        foreach (var kv in _raisedPresetByMonitor.ToList())
        {
            var preset = AllPresets.FirstOrDefault(p =>
                string.Equals(p.Id, kv.Value, StringComparison.OrdinalIgnoreCase));

            if (preset == null || !IsPresetWorkzoneOnTop(preset, kv.Key))
            {
                _raisedPresetByMonitor.Remove(kv.Key);
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStateChanged?.Invoke();
        }
    }

    private bool IsPresetWorkzoneOnTop(ZoneLayoutPreset preset, string monitorDeviceName)
    {
        var monitors = MonitorService.GetMonitors();
        var visibleWorkzone = new Dictionary<IntPtr, Win32Native.RECT>();

        foreach (var zone in preset.Zones)
        {
            var zMon = MonitorService.FindMonitorForZone(zone, monitors);
            if (zMon == null || !string.Equals(zMon.DeviceName, monitorDeviceName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!_zoneWindows.TryGetValue(zone.Id, out var hwnd)) continue;
            if (!Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd)) continue;
            if (_pushedDownHwnds.Contains(hwnd)) continue;

            if (TryGetVisibleBounds(hwnd, out var rect))
            {
                visibleWorkzone[hwnd] = rect;
            }
        }

        if (visibleWorkzone.Count == 0)
            return false;

        var remaining = new HashSet<IntPtr>(visibleWorkzone.Keys);
        bool covered = false;

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (remaining.Contains(hwnd))
            {
                remaining.Remove(hwnd);
                return remaining.Count > 0;
            }

            if (!IsRelevantAppWindowForZOrder(hwnd))
                return true;

            // Ignore floating child dialogs/toolbars owned by one of the workzone windows themselves (e.g. Unreal/Maya)
            IntPtr ownerHwnd = Win32Native.GetWindow(hwnd, Win32Native.GW_OWNER);
            if (ownerHwnd != IntPtr.Zero && visibleWorkzone.ContainsKey(ownerHwnd))
                return true;

            if (!TryGetVisibleBounds(hwnd, out var otherRect))
                return true;

            bool otherTopMost = Win32Native.IsWindowTopMost(hwnd);

            foreach (var remHwnd in remaining)
            {
                var wzRect = visibleWorkzone[remHwnd];
                int interW = Math.Min(otherRect.Right, wzRect.Right) - Math.Max(otherRect.Left, wzRect.Left);
                int interH = Math.Min(otherRect.Bottom, wzRect.Bottom) - Math.Max(otherRect.Top, wzRect.Top);
                if (interW <= 40 || interH <= 40)
                    continue;

                // Ignore small 3rd-party topmost widgets/PiP windows above non-pinned workzones
                if (otherTopMost && !Win32Native.IsWindowTopMost(remHwnd))
                {
                    double wzArea = Math.Max(1.0, (double)wzRect.Width * wzRect.Height);
                    double coverRatio = ((double)interW * interH) / wzArea;
                    if (coverRatio < 0.70)
                        continue;
                }

                covered = true;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return !covered && remaining.Count == 0;
    }

    private IntPtr FindTopVisibleWindowOnMonitor(DisplayScreenInfo monitor, HashSet<IntPtr> excludedHwnds)
    {
        IntPtr found = IntPtr.Zero;
        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (excludedHwnds.Contains(hwnd))
                return true;

            if (!IsRelevantAppWindowForZOrder(hwnd))
                return true;

            if (!WindowOverlapsMonitor(hwnd, monitor))
                return true;

            found = hwnd;
            return false;
        }, IntPtr.Zero);

        return found;
    }

    private bool WindowOverlapsMonitor(IntPtr hwnd, DisplayScreenInfo monitor)
    {
        if (!TryGetVisibleBounds(hwnd, out var rect))
            return false;

        var b = monitor.Bounds;
        int interW = Math.Min(rect.Right, b.Right) - Math.Max(rect.Left, b.Left);
        int interH = Math.Min(rect.Bottom, b.Bottom) - Math.Max(rect.Top, b.Top);
        return interW > 40 && interH > 40;
    }

    private bool IsRelevantAppWindowForZOrder(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd)) return false;
        if (Win32Native.IsWindowCloaked(hwnd)) return false;

        Win32Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _ownProcessId) return false;

        int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        if ((exStyle & (Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_TRANSPARENT)) != 0)
            return false;

        string cls = Win32Native.GetWindowClassName(hwnd);
        if (IgnoredClasses.Contains(cls)) return false;

        if (!TryGetVisibleBounds(hwnd, out var rect)) return false;
        if (rect.Width < 80 || rect.Height < 60) return false;

        return true;
    }

    public bool SyncLinkedTitles()
    {
        bool changed = false;
        if (AllPresets.Count > 0)
        {
            foreach (var preset in AllPresets)
            {
                var linkedSet = new HashSet<IntPtr>();
                foreach (var zone in preset.Zones)
                {
                    string title = string.Empty;
                    if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd))
                    {
                        linkedSet.Add(hwnd);
                        title = Win32Native.GetWindowTitle(hwnd);
                        if (string.IsNullOrWhiteSpace(title)) title = "Linked Window";
                    }

                    if (zone.LinkedWindowTitle != title)
                    {
                        zone.LinkedWindowTitle = title;
                        changed = true;
                    }
                }

                if (preset.LinkedWindowCount != linkedSet.Count)
                {
                    preset.LinkedWindowCount = linkedSet.Count;
                    changed = true;
                }
            }
        }
        else
        {
            foreach (var zone in ActiveZones)
            {
                string title = string.Empty;
                if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd))
                {
                    title = Win32Native.GetWindowTitle(hwnd);
                    if (string.IsNullOrWhiteSpace(title)) title = "Linked Window";
                }

                if (zone.LinkedWindowTitle != title)
                {
                    zone.LinkedWindowTitle = title;
                    changed = true;
                }
            }
        }
        return changed;
    }

    private static bool TryGetVisibleBounds(IntPtr hwnd, out Win32Native.RECT visibleRect)
    {
        int hr = Win32Native.DwmGetWindowAttribute(
            hwnd,
            Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS,
            out visibleRect,
            Marshal.SizeOf<Win32Native.RECT>());

        if (hr == 0 && visibleRect.Width > 0 && visibleRect.Height > 0)
            return true;

        return Win32Native.GetWindowRect(hwnd, out visibleRect);
    }

    private static void ApplyWindowBounds(IntPtr hwnd, ZoneRect zone)
    {
        int marginLeft = 0, marginTop = 0, marginRight = 0, marginBottom = 0;

        if (Win32Native.GetWindowRect(hwnd, out var actualRect))
        {
            int hr = Win32Native.DwmGetWindowAttribute(
                hwnd,
                Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var visibleRect,
                Marshal.SizeOf<Win32Native.RECT>());

            if (hr == 0 && visibleRect.Width > 0 && visibleRect.Height > 0)
            {
                marginLeft = Math.Clamp(visibleRect.Left - actualRect.Left, 0, 24);
                marginTop = Math.Clamp(visibleRect.Top - actualRect.Top, 0, 24);
                marginRight = Math.Clamp(actualRect.Right - visibleRect.Right, 0, 24);
                marginBottom = Math.Clamp(actualRect.Bottom - visibleRect.Bottom, 0, 24);
            }
        }

        int targetX = zone.X - marginLeft;
        int targetY = zone.Y - marginTop;
        int targetW = zone.Width + marginLeft + marginRight;
        int targetH = zone.Height + marginTop + marginBottom;

        Win32Native.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            targetX,
            targetY,
            targetW,
            targetH,
            Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW);
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        UnpinAllWindows();
    }
}
