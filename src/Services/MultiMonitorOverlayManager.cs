using VibeWorkers.Models;
using VibeWorkers.Views;

namespace VibeWorkers.Services;

public class MultiMonitorOverlayManager : IDisposable
{
    private readonly List<ZoneOverlayWindow> _windows = new();
    private List<DisplayScreenInfo> _monitors = new();
    private IReadOnlyList<ZoneRect> _allZones = Array.Empty<ZoneRect>();
    private double _opacity = 0.55;

    public MultiMonitorOverlayManager()
    {
        RebuildMonitors();
    }

    public void RebuildMonitors()
    {
        CloseAll();
        _monitors = MonitorService.GetMonitors();
        foreach (var mon in _monitors)
        {
            _windows.Add(new ZoneOverlayWindow(mon));
        }
        DistributeZones();
    }

    public void UpdateZones(IReadOnlyList<ZoneRect> zones, double opacity)
    {
        _allZones = zones;
        _opacity = opacity;

        // Refresh monitors if display topology changed (e.g. plugged/unplugged screen)
        var current = MonitorService.GetMonitors();
        if (current.Count != _monitors.Count ||
            !current.Select(m => m.Bounds).SequenceEqual(_monitors.Select(m => m.Bounds)))
        {
            RebuildMonitors();
            return;
        }

        DistributeZones();
    }

    private void DistributeZones()
    {
        foreach (var win in _windows)
        {
            var monZones = _allZones
                .Where(z =>
                {
                    var target = MonitorService.FindMonitorForZone(z, _monitors);
                    return target != null &&
                           string.Equals(target.DeviceName, win.MonitorDeviceName, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            win.UpdateZones(monZones, _opacity);
        }
    }

    public void SetOverlayState(bool visible, ZoneRect? hoveredZone, string? onlyMonitorDeviceName = null)
    {
        foreach (var win in _windows)
        {
            bool showThis = visible && (string.IsNullOrEmpty(onlyMonitorDeviceName) ||
                string.Equals(win.MonitorDeviceName, onlyMonitorDeviceName, StringComparison.OrdinalIgnoreCase));
            win.SetOverlayState(showThis, hoveredZone);
        }
    }

    public void CloseAll()
    {
        foreach (var win in _windows)
        {
            try { win.Close(); } catch { }
        }
        _windows.Clear();
    }

    public void Dispose() => CloseAll();
}
