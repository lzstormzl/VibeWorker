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

    public bool IsEnabled { get; set; } = true;
    public bool IsPausedForEditor { get; set; }
    public bool GroupRaiseOnFocus { get; set; } = true;
    public GroupRaiseScope GroupScope { get; set; } = GroupRaiseScope.AllZonesInLayout;
    public SnapTriggerMode TriggerMode { get; set; } = SnapTriggerMode.AutoOnDrag;
    public IReadOnlyList<ZoneRect> ActiveZones { get; set; } = Array.Empty<ZoneRect>();
    public IReadOnlyList<ZoneLayoutPreset> AllPresets { get; set; } = Array.Empty<ZoneLayoutPreset>();
    public string? PinnedPresetId { get; set; }

    public event Action<bool, ZoneRect?>? OverlayStateChanged;
    public event Action<string>? StatusMessage;
    public event Action? LinkedWindowsChanged;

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

        if (!IsPausedForEditor && !string.IsNullOrEmpty(PinnedPresetId))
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
                        desired.Add(hwnd);
                    }
                }
            }
        }

        const uint unpinFlags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;
        const uint pinFlags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_SHOWWINDOW;
        bool hadAccessDenied = false;

        // 1. Unpin any window no longer in the single pinned layout's pinned zones —
        //    keep them right in place at the top of the normal Z-band instead of sinking behind other windows!
        IntPtr activeFg = Win32Native.GetForegroundWindow();
        var unpinnedList = new List<IntPtr>();
        foreach (var oldHwnd in _pinnedHwnds.ToList())
        {
            if (desired.Contains(oldHwnd)) continue;
            if (Win32Native.IsWindow(oldHwnd))
            {
                Win32Native.SetWindowPos(oldHwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, unpinFlags);
                Win32Native.SetWindowPos(oldHwnd, Win32Native.HWND_TOP, 0, 0, 0, 0, unpinFlags | Win32Native.SWP_SHOWWINDOW);
                unpinnedList.Add(oldHwnd);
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
        if (IsPausedForEditor || _pinnedHwnds.Count == 0)
            return;

        const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE;
        foreach (var hwnd in _pinnedHwnds.ToList())
        {
            if (!Win32Native.IsWindow(hwnd))
            {
                _pinnedHwnds.Remove(hwnd);
                continue;
            }

            if (Win32Native.IsIconic(hwnd))
                continue;

            Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        }
    }

    public void RefreshOverlayVisibility()
    {
        if (!IsEnabled || IsPausedForEditor || ActiveZones.Count == 0)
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

    /// <summary>
    /// Brings all linked windows in the active layout (or a specific monitor) to the front together.
    /// </summary>
    public int BringAllZonedWindowsToFront(string? onlyMonitorDeviceName = null)
    {
        PruneDeadWindows();

        var monitors = MonitorService.GetMonitors();
        var targets = new List<IntPtr>();

        foreach (var zone in ActiveZones)
        {
            if (!_zoneWindows.TryGetValue(zone.Id, out var hwnd)) continue;
            if (!Win32Native.IsWindow(hwnd)) continue;

            if (!string.IsNullOrEmpty(onlyMonitorDeviceName))
            {
                var zMon = MonitorService.FindMonitorForZone(zone, monitors);
                if (zMon == null || !string.Equals(zMon.DeviceName, onlyMonitorDeviceName, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!targets.Contains(hwnd))
                targets.Add(hwnd);
        }

        if (targets.Count == 0)
        {
            // Try auto-detecting first in case windows are already sitting in zones
            DetectWindowsInZones(false);
            foreach (var zone in ActiveZones)
            {
                if (_zoneWindows.TryGetValue(zone.Id, out var hwnd) && Win32Native.IsWindow(hwnd) && !targets.Contains(hwnd))
                    targets.Add(hwnd);
            }
        }

        if (targets.Count == 0)
        {
            StatusMessage?.Invoke("No windows linked to zones yet — drag windows into zones first");
            return 0;
        }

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

            // Second settle pass at 120ms handles async WM_ACTIVATEAPP / Slate reordering (e.g. Unreal Engine + Explorer)
            var capturedSiblings = siblings.ToList();
            var settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
                if (!Win32Native.IsWindow(leader)) return;
                PromoteWindowsAtomic(capturedSiblings, leader);
            };
            settleTimer.Start();

            StatusMessage?.Invoke(accessDenied
                ? $"Raised {targets.Count} windows (⚠ some need VibeWorkers Run as Administrator)"
                : $"Brought {targets.Count} workspace window(s) to front");
            return targets.Count;
        }
        finally
        {
            _isRaisingGroup = false;
        }
    }

    private void PollTick(object? sender, EventArgs e)
    {
        _tickCounter++;
        if (_tickCounter % 12 == 0 && !IsPausedForEditor && _pinnedHwnds.Count > 0)
        {
            // Keep pinned zones locked above everything if another app drops their topmost flag
            foreach (var hwnd in _pinnedHwnds.ToList())
            {
                if (Win32Native.IsWindow(hwnd) && !Win32Native.IsIconic(hwnd) && !Win32Native.IsWindowTopMost(hwnd))
                {
                    Win32Native.SetWindowPos(
                        hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
                }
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
        if (IsPausedForEditor || _isDraggingWindow || _isRaisingGroup)
            return;

        // Wait until Alt key is released so we don't fire mid Alt+Tab cycling
        if (Win32Native.IsKeyDown(Win32Native.VK_MENU))
            return;

        IntPtr fg = Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _lastForegroundHwnd)
            return;

        if (IsTransientShellWindow(fg))
            return;

        IntPtr prevFg = _lastForegroundHwnd;
        _lastForegroundHwnd = fg;

        // Whenever user switches into another app, ensure pinned zone windows stay locked on top (even if only 1 window is pinned)
        if (_pinnedHwnds.Count > 0 && !_pinnedHwnds.Contains(fg))
        {
            EnforcePinnedTopMost();
        }

        if (!GroupRaiseOnFocus || _zoneWindows.Count < 2)
            return;

        // Avoid rapid re-triggers
        if ((DateTime.UtcNow - _lastRaiseUtc).TotalMilliseconds < 220)
            return;

        var leaderZone = FindZoneForHwnd(fg);
        if (leaderZone == null)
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

        _isRaisingGroup = true;
        _lastRaiseUtc = DateTime.UtcNow;

        try
        {
            bool accessDenied = PromoteWindowsAtomic(siblings, leaderHwnd);

            // Second settle pass after 120ms catches Unreal Engine / Maya async WM_ACTIVATEAPP Z-order shuffling
            var capturedSiblings = siblings.ToList();
            var settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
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

        ResetDragState();
        bool keepVisible = IsEnabled && !IsPausedForEditor && TriggerMode == SnapTriggerMode.AlwaysShowOverlay && ActiveZones.Count > 0;
        OverlayStateChanged?.Invoke(keepVisible, null);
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
        return changed;
    }

    public bool SyncLinkedTitles()
    {
        bool changed = false;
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
