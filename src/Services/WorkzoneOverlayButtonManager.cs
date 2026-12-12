using System.Diagnostics;
using VibeWorkers.Models;
using VibeWorkers.Views;

namespace VibeWorkers.Services;

public static class OverlayButtonLayoutDefaults
{
    // Bottom-right, left-aligned vertical column (reference 1920x1080 @ 100% DPI):
    // - Shared left edge at wa.Right - 218 (shifts left only if an extra-wide pill would clip right margin)
    // - Bottom-most slot (index 0): VibeWorkers App Overlay Button at wa.Bottom - 34 - pillHeight (clears app/UE5 bottom bar)
    // - Active Workspace layouts stack bottom-up directly above it in SAVED LAYOUTS order (1st layout at bottom -> last at top)
    public const int ColumnOffsetFromRightDip = 218;
    public const int RightEdgeSafetyMarginDip = 12;
    public const int BottomMarginDip = 34;
    public const int VerticalGapDip = 6;

    public static (int X, int Y) ComputeDefaultPosition(
        System.Drawing.Rectangle workingArea,
        int pillWidthPx,
        int pillHeightPx,
        int stackIndexFromBottom,
        double dpiScaleX,
        double dpiScaleY)
    {
        double sx = dpiScaleX > 0.1 ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0.1 ? dpiScaleY : 1.0;

        int colOffsetPx = (int)Math.Round(ColumnOffsetFromRightDip * sx);
        int rightMarginPx = (int)Math.Round(RightEdgeSafetyMarginDip * sx);
        int bottomMarginPx = (int)Math.Round(BottomMarginDip * sy);
        int gapPx = (int)Math.Round(VerticalGapDip * sy);

        int preferredLeft = workingArea.Right - colOffsetPx;
        int maxLeft = workingArea.Right - pillWidthPx - rightMarginPx;
        int physX = Math.Min(preferredLeft, maxLeft);

        int step = Math.Max(0, stackIndexFromBottom);
        int physY = workingArea.Bottom - bottomMarginPx - pillHeightPx - step * (pillHeightPx + gapPx);
        return (physX, physY);
    }

    public static string? ResolveDefaultAppOverlayMonitorDeviceName(AppData data, IReadOnlyList<DisplayScreenInfo> monitors)
    {
        if (monitors.Count == 0) return null;

        // 1. Prefer monitor hosting active Workspace overlay buttons so VibeWorkers sits directly beneath them
        if (data.WorkspaceSettings.WorkspaceEnabled && data.WorkspaceSettings.ScreenOverlayButtonEnabled)
        {
            foreach (var preset in data.ZonePresets)
            {
                if (!preset.ShowOverlayButton || preset.Zones.Count == 0) continue;
                var mon = MonitorService.FindMonitorForZone(preset.Zones[0], monitors);
                if (mon != null) return mon.DeviceName;
            }
        }

        // 2. Otherwise prefer monitor of the active layout's zones
        var activePreset = data.ZonePresets.FirstOrDefault(p =>
            string.Equals(p.Id, data.WorkspaceSettings.ActivePresetId, StringComparison.OrdinalIgnoreCase))
            ?? data.ZonePresets.FirstOrDefault();
        if (activePreset != null && activePreset.Zones.Count > 0)
        {
            var mon = MonitorService.FindMonitorForZone(activePreset.Zones[0], monitors);
            if (mon != null) return mon.DeviceName;
        }

        // 3. Fallback to primary monitor
        return (monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0]).DeviceName;
    }

    public static bool IsAppOverlayReservingBottomSlotOnMonitor(AppData data, string monitorDeviceName, IReadOnlyList<DisplayScreenInfo> monitors)
    {
        var appBtn = data.AppOverlayButton;
        if (!appBtn.Enabled) return false;

        string? effectiveMon = !string.IsNullOrWhiteSpace(appBtn.MonitorDeviceName) &&
                               monitors.Any(m => string.Equals(m.DeviceName, appBtn.MonitorDeviceName, StringComparison.OrdinalIgnoreCase))
            ? appBtn.MonitorDeviceName
            : ResolveDefaultAppOverlayMonitorDeviceName(data, monitors);

        if (string.IsNullOrEmpty(effectiveMon) ||
            !string.Equals(effectiveMon, monitorDeviceName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Reserve slot 0 when App Overlay Button is at default position or resting in the bottom-right corner
        return appBtn.Position == null || (appBtn.Position.RelX >= 0.70 && appBtn.Position.RelY >= 0.85);
    }
}

public class WorkzoneOverlayButtonManager : IDisposable
{
    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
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

    private readonly uint _ownProcessId = (uint)Process.GetCurrentProcess().Id;
    private readonly Dictionary<string, WorkzoneOverlayButtonWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IntPtr> _unbeatableCoveringHwnds = new();
    private bool _isPausedForEditor;

    public event Action<string, string>? TogglePresetOnMonitorRequested;
    public event Action<string, string, OverlayButtonPosition>? ButtonPositionChanged;
    public event Action<double>? OpacityPresetSelected;
    public event Action<string>? DeactivatePresetRequested;
    public event Action? HideAllButtonsRequested;
    public event Action? OpenMainWindowRequested;
    public event Action<string>? TogglePinPresetRequested;
    public event Action<string>? DetectWindowsForPresetRequested;
    public event Action<string, string>? ResetButtonPositionRequested;
    public event Action<bool>? EditorPausedChanged;

    public static string MakePositionKey(string presetId, string monitorDeviceName) =>
        $"{presetId}|{monitorDeviceName}";

    public bool IsOverlayButtonHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        foreach (var win in _windows.Values)
        {
            if (win.WindowHandle == hwnd)
                return true;
        }
        return false;
    }

    public void SetEditorPaused(bool paused)
    {
        _isPausedForEditor = paused;
        if (paused)
        {
            foreach (var win in _windows.Values)
            {
                win.HideOverlay();
            }
        }
        EditorPausedChanged?.Invoke(paused);
    }

    public void UpdateState(
        bool globalEnabled,
        double opacity,
        string? activePresetId,
        IReadOnlyList<ZoneLayoutPreset> allPresets,
        IReadOnlyDictionary<string, OverlayButtonPosition> savedPositions,
        Func<ZoneLayoutPreset, string, int> getLinkedCount,
        Func<string, string, bool> isPresetRaisedOnMonitor,
        Func<string, IReadOnlyList<DisplayScreenInfo>, bool>? shouldReserveBottomSlotForMonitor = null)
    {
        var monitors = MonitorService.GetMonitors();
        var activeDeviceSet = new HashSet<string>(monitors.Select(m => m.DeviceName), StringComparer.OrdinalIgnoreCase);
        var validPresetIds = new HashSet<string>(allPresets.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);

        // Close windows for deleted presets or disconnected monitors
        var staleKeys = _windows
            .Where(kv => !validPresetIds.Contains(kv.Value.PresetId) || !activeDeviceSet.Contains(kv.Value.MonitorDeviceName))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in staleKeys)
        {
            try { _windows[key].Close(); } catch { }
            _windows.Remove(key);
        }

        if (!globalEnabled || _isPausedForEditor)
        {
            foreach (var win in _windows.Values)
                win.HideOverlay();
            return;
        }

        var visibleKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slotCounterByMonitor = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var preset in allPresets)
        {
            if (!preset.ShowOverlayButton || !preset.HasLinkedWindows || preset.Zones.Count == 0)
                continue;

            var zoneCountsByMonitor = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var zone in preset.Zones)
            {
                var targetMon = MonitorService.FindMonitorForZone(zone, monitors);
                if (targetMon == null) continue;

                zoneCountsByMonitor.TryGetValue(targetMon.DeviceName, out int count);
                zoneCountsByMonitor[targetMon.DeviceName] = count + 1;
            }

            foreach (var mon in monitors)
            {
                if (!zoneCountsByMonitor.TryGetValue(mon.DeviceName, out int zoneCount) || zoneCount <= 0)
                    continue;

                int linkedCount = getLinkedCount(preset, mon.DeviceName);
                if (linkedCount <= 0)
                    continue;

                string key = MakePositionKey(preset.Id, mon.DeviceName);
                visibleKeys.Add(key);

                slotCounterByMonitor.TryGetValue(mon.DeviceName, out int slotIndex);
                slotCounterByMonitor[mon.DeviceName] = slotIndex + 1;

                int baseSlotOffset = shouldReserveBottomSlotForMonitor?.Invoke(mon.DeviceName, monitors) == true ? 1 : 0;
                int stackIndexFromBottom = baseSlotOffset + slotIndex;

                if (!_windows.TryGetValue(key, out var win))
                {
                    win = CreateWindow(preset.Id, mon);
                    _windows[key] = win;
                }

                // Strictly use per-(preset, monitor) saved position so switching active layout never moves another layout's button
                savedPositions.TryGetValue(key, out var savedPos);
                bool isRaised = isPresetRaisedOnMonitor(preset.Id, mon.DeviceName);

                win.UpdateInfo(
                    mon,
                    opacity,
                    preset.Name,
                    zoneCount,
                    linkedCount,
                    isRaised,
                    preset.IsPinnedLayout,
                    stackIndexFromBottom,
                    savedPos);

                win.ShowOverlay();
            }
        }

        // Hide any remaining windows belonging to deactivated presets or monitors without zones
        foreach (var kv in _windows)
        {
            if (!visibleKeys.Contains(kv.Key))
            {
                kv.Value.HideOverlay();
            }
        }
    }

    public void SetOpacity(double opacity)
    {
        foreach (var win in _windows.Values)
        {
            win.SetBaseOpacity(opacity);
        }
    }

    public void EnsureAllTopMost()
    {
        if (_isPausedForEditor) return;

        _unbeatableCoveringHwnds.Clear();
        var visibleButtons = _windows.Values
            .Where(w => w.IsVisible && w.WindowHandle != IntPtr.Zero && !w.IsContextMenuOpen)
            .ToList();
        if (visibleButtons.Count == 0) return;

        var ownButtonHwnds = new HashSet<IntPtr>(visibleButtons.Select(w => w.WindowHandle));

        // Pass 1: Fast flicker-free lift to top of Topmost Z-band (HWND_TOPMOST + HWND_TOP)
        foreach (var win in visibleButtons)
        {
            win.EnsureTopMost(hardResetIfNeeded: false);
        }

        // Pass 2: Verify none of the buttons are still covered by an overlapping external window (e.g. stubborn topmost/pinned app)
        foreach (var win in visibleButtons)
        {
            IntPtr blocker = FindCoveringExternalWindowAbove(win.WindowHandle, ownButtonHwnds, skipUnbeatable: false);
            if (blocker == IntPtr.Zero) continue;

            win.EnsureTopMost(hardResetIfNeeded: true);

            // If still covered by the exact same window (e.g. elevated Admin/UIAccess window), remember it so watchdog doesn't thrash
            IntPtr blockerAfter = FindCoveringExternalWindowAbove(win.WindowHandle, ownButtonHwnds, skipUnbeatable: false);
            if (blockerAfter != IntPtr.Zero)
            {
                _unbeatableCoveringHwnds.Add(blockerAfter);
            }
        }
    }

    public void MaintainTopMost()
    {
        if (_isPausedForEditor) return;

        var visibleButtons = _windows.Values
            .Where(w => w.IsVisible && w.WindowHandle != IntPtr.Zero && !w.IsContextMenuOpen)
            .ToList();
        if (visibleButtons.Count == 0) return;

        var ownButtonHwnds = new HashSet<IntPtr>(visibleButtons.Select(w => w.WindowHandle));
        bool needsLift = false;

        foreach (var win in visibleButtons)
        {
            if (!Win32Native.IsWindowTopMost(win.WindowHandle) ||
                FindCoveringExternalWindowAbove(win.WindowHandle, ownButtonHwnds, skipUnbeatable: true) != IntPtr.Zero)
            {
                needsLift = true;
                break;
            }
        }

        if (needsLift)
        {
            EnsureAllTopMost();
        }
    }

    private IntPtr FindCoveringExternalWindowAbove(IntPtr btnHwnd, HashSet<IntPtr> ownButtonHwnds, bool skipUnbeatable)
    {
        if (!Win32Native.GetWindowRect(btnHwnd, out var btnRect) || btnRect.Width <= 0 || btnRect.Height <= 0)
            return IntPtr.Zero;

        IntPtr cur = Win32Native.GetWindow(btnHwnd, Win32Native.GW_HWNDPREV);
        int steps = 0;

        while (cur != IntPtr.Zero && steps++ < 64)
        {
            IntPtr prev = Win32Native.GetWindow(cur, Win32Native.GW_HWNDPREV);

            if (!ownButtonHwnds.Contains(cur) &&
                (!skipUnbeatable || !_unbeatableCoveringHwnds.Contains(cur)) &&
                Win32Native.IsWindowVisible(cur) &&
                !Win32Native.IsIconic(cur) &&
                !Win32Native.IsWindowCloaked(cur))
            {
                Win32Native.GetWindowThreadProcessId(cur, out uint pid);
                if (pid != _ownProcessId)
                {
                    int exStyle = Win32Native.GetWindowLong(cur, Win32Native.GWL_EXSTYLE);
                    if ((exStyle & Win32Native.WS_EX_TRANSPARENT) == 0)
                    {
                        string cls = Win32Native.GetWindowClassName(cur);
                        if (!IgnoredShellClasses.Contains(cls) &&
                            Win32Native.GetWindowRect(cur, out var otherRect) &&
                            otherRect.Width > 0 && otherRect.Height > 0)
                        {
                            int interW = Math.Min(otherRect.Right, btnRect.Right) - Math.Max(otherRect.Left, btnRect.Left);
                            int interH = Math.Min(otherRect.Bottom, btnRect.Bottom) - Math.Max(otherRect.Top, btnRect.Top);
                            if (interW > 0 && interH > 0)
                            {
                                return cur;
                            }
                        }
                    }
                }
            }

            cur = prev;
        }

        return IntPtr.Zero;
    }

    public void RebuildMonitors()
    {
        CloseAll();
    }

    private WorkzoneOverlayButtonWindow CreateWindow(string presetId, DisplayScreenInfo monitor)
    {
        var win = new WorkzoneOverlayButtonWindow(presetId, monitor);
        win.ToggleRequested += (pid, device) => TogglePresetOnMonitorRequested?.Invoke(pid, device);
        win.PositionChanged += (pid, device, pos) => ButtonPositionChanged?.Invoke(pid, device, pos);
        win.OpacityPresetSelected += op => OpacityPresetSelected?.Invoke(op);
        win.DeactivatePresetRequested += pid => DeactivatePresetRequested?.Invoke(pid);
        win.HideAllRequested += () => HideAllButtonsRequested?.Invoke();
        win.OpenMainWindowRequested += () => OpenMainWindowRequested?.Invoke();
        win.TogglePinPresetRequested += pid => TogglePinPresetRequested?.Invoke(pid);
        win.DetectWindowsForPresetRequested += pid => DetectWindowsForPresetRequested?.Invoke(pid);
        win.ResetPositionRequested += (pid, device) => ResetButtonPositionRequested?.Invoke(pid, device);
        return win;
    }

    public void CloseAll()
    {
        foreach (var win in _windows.Values)
        {
            try { win.Close(); } catch { }
        }
        _windows.Clear();
    }

    public void Dispose() => CloseAll();
}
