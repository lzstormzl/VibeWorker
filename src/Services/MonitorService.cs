using Forms = System.Windows.Forms;

namespace VibeWorkers.Services;

public class DisplayScreenInfo
{
    public int DisplayNumber { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public bool IsPrimary { get; init; }
    public System.Drawing.Rectangle Bounds { get; init; }
    public System.Drawing.Rectangle WorkingArea { get; init; }

    public string ShortLabel => IsPrimary ? $"Screen {DisplayNumber} ★" : $"Screen {DisplayNumber}";
    public string ResolutionLabel => $"{Bounds.Width} × {Bounds.Height}";
    public string FullLabel => IsPrimary
        ? $"Screen {DisplayNumber} (Primary) — {Bounds.Width}×{Bounds.Height}"
        : $"Screen {DisplayNumber} — {Bounds.Width}×{Bounds.Height}";

    public bool ContainsPoint(int px, int py) =>
        px >= Bounds.Left && px < Bounds.Right && py >= Bounds.Top && py < Bounds.Bottom;
}

public static class MonitorService
{
    public static List<DisplayScreenInfo> GetMonitors()
    {
        var ordered = Forms.Screen.AllScreens
            .OrderBy(s => s.Bounds.X)
            .ThenBy(s => s.Bounds.Y)
            .ToList();

        var list = new List<DisplayScreenInfo>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            list.Add(new DisplayScreenInfo
            {
                DisplayNumber = i + 1,
                DeviceName = s.DeviceName,
                IsPrimary = s.Primary,
                Bounds = s.Bounds,
                WorkingArea = s.WorkingArea
            });
        }
        return list;
    }

    public static DisplayScreenInfo? FindMonitorForZone(Models.ZoneRect zone, IReadOnlyList<DisplayScreenInfo> monitors)
    {
        if (monitors.Count == 0) return null;

        if (!string.IsNullOrEmpty(zone.MonitorDeviceName))
        {
            var byDevice = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, zone.MonitorDeviceName, StringComparison.OrdinalIgnoreCase));
            if (byDevice != null) return byDevice;
        }

        int cx = zone.X + zone.Width / 2;
        int cy = zone.Y + zone.Height / 2;
        var byCenter = monitors.FirstOrDefault(m => m.ContainsPoint(cx, cy));
        return byCenter ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    public static List<Models.ZoneRect> CreateTemplateForMonitor(int templateIndex, DisplayScreenInfo monitor)
    {
        var wa = monitor.WorkingArea;
        int x = wa.X, y = wa.Y, w = wa.Width, h = wa.Height;
        string dev = monitor.DeviceName;
        var zones = new List<Models.ZoneRect>();

        switch (templateIndex)
        {
            case 1: // 2 Top 1 Bot
                int topH = (int)Math.Round(h * (512.0 / 1080.0));
                int botH = h - topH;
                int topLeftW = w / 2;
                int topRightW = w - topLeftW;
                zones.Add(new Models.ZoneRect { Name = "Top Left", MonitorDeviceName = dev, X = x, Y = y, Width = topLeftW, Height = topH });
                zones.Add(new Models.ZoneRect { Name = "Right Main", MonitorDeviceName = dev, X = x + topLeftW, Y = y, Width = topRightW, Height = topH });
                zones.Add(new Models.ZoneRect { Name = "Bottom Left", MonitorDeviceName = dev, X = x, Y = y + topH, Width = w, Height = botH });
                break;
            case 2: // Fullscreen Window
                zones.Add(new Models.ZoneRect { Name = "Zone 1", MonitorDeviceName = dev, X = x, Y = y, Width = w, Height = h });
                break;
            case 3: // Folder (2x2 flush)
                int fwLeft = w / 2;
                int fwRight = w - fwLeft;
                int fhTop = h / 2;
                int fhBot = h - fhTop;
                zones.Add(new Models.ZoneRect { Name = "Zone 1", MonitorDeviceName = dev, X = x, Y = y, Width = fwLeft, Height = fhTop });
                zones.Add(new Models.ZoneRect { Name = "Zone 2", MonitorDeviceName = dev, X = x + fwLeft, Y = y, Width = fwRight, Height = fhTop });
                zones.Add(new Models.ZoneRect { Name = "Zone 3", MonitorDeviceName = dev, X = x + fwLeft, Y = y + fhTop, Width = fwRight, Height = fhBot });
                zones.Add(new Models.ZoneRect { Name = "Zone 4", MonitorDeviceName = dev, X = x, Y = y + fhTop, Width = fwLeft, Height = fhBot });
                break;
            case 4: // Vertical 2x2 (Left / Right split)
                int vwLeft = w / 2;
                int vwRight = w - vwLeft;
                zones.Add(new Models.ZoneRect { Name = "Zone 1", MonitorDeviceName = dev, X = x, Y = y, Width = vwLeft, Height = h });
                zones.Add(new Models.ZoneRect { Name = "Zone 2", MonitorDeviceName = dev, X = x + vwLeft, Y = y, Width = vwRight, Height = h });
                break;
            case 5: // Horizontal 2x2 (Top / Bottom split)
                int hhTop = h / 2;
                int hhBot = h - hhTop;
                zones.Add(new Models.ZoneRect { Name = "Zone 1", MonitorDeviceName = dev, X = x, Y = y, Width = w, Height = hhTop });
                zones.Add(new Models.ZoneRect { Name = "Zone 2", MonitorDeviceName = dev, X = x, Y = y + hhTop, Width = w, Height = hhBot });
                break;
        }

        return zones;
    }

    public static int SwapZonesBetweenMonitors(
        IEnumerable<Models.ZoneRect> allZones,
        DisplayScreenInfo screenA,
        DisplayScreenInfo screenB,
        IReadOnlyList<DisplayScreenInfo> allMonitors,
        bool scaleProportionally = true)
    {
        if (string.Equals(screenA.DeviceName, screenB.DeviceName, StringComparison.OrdinalIgnoreCase))
            return 0;

        var zonesOnA = new List<Models.ZoneRect>();
        var zonesOnB = new List<Models.ZoneRect>();

        foreach (var z in allZones)
        {
            var m = FindMonitorForZone(z, allMonitors);
            if (m == null) continue;

            if (string.Equals(m.DeviceName, screenA.DeviceName, StringComparison.OrdinalIgnoreCase))
                zonesOnA.Add(z);
            else if (string.Equals(m.DeviceName, screenB.DeviceName, StringComparison.OrdinalIgnoreCase))
                zonesOnB.Add(z);
        }

        foreach (var z in zonesOnA)
            RemapZoneToMonitor(z, screenA, screenB, scaleProportionally);

        foreach (var z in zonesOnB)
            RemapZoneToMonitor(z, screenB, screenA, scaleProportionally);

        return zonesOnA.Count + zonesOnB.Count;
    }

    public static void RemapZoneToMonitor(
        Models.ZoneRect zone,
        DisplayScreenInfo fromMonitor,
        DisplayScreenInfo toMonitor,
        bool scaleProportionally)
    {
        var fromWa = fromMonitor.WorkingArea;
        var toWa = toMonitor.WorkingArea;

        int newX, newY, newW, newH;

        if (scaleProportionally && fromWa.Width > 0 && fromWa.Height > 0)
        {
            double relX = (zone.X - fromWa.X) / (double)fromWa.Width;
            double relY = (zone.Y - fromWa.Y) / (double)fromWa.Height;
            double relW = zone.Width / (double)fromWa.Width;
            double relH = zone.Height / (double)fromWa.Height;

            newX = toWa.X + (int)Math.Round(relX * toWa.Width);
            newY = toWa.Y + (int)Math.Round(relY * toWa.Height);
            newW = Math.Max(160, (int)Math.Round(relW * toWa.Width));
            newH = Math.Max(120, (int)Math.Round(relH * toWa.Height));
        }
        else
        {
            newX = toWa.X + (zone.X - fromWa.X);
            newY = toWa.Y + (zone.Y - fromWa.Y);
            newW = zone.Width;
            newH = zone.Height;
        }

        var bounds = toMonitor.Bounds;
        newW = Math.Min(newW, bounds.Width);
        newH = Math.Min(newH, bounds.Height);
        newX = Math.Clamp(newX, bounds.X, bounds.Right - newW);
        newY = Math.Clamp(newY, bounds.Y, bounds.Bottom - newH);

        zone.X = newX;
        zone.Y = newY;
        zone.Width = newW;
        zone.Height = newH;
        zone.MonitorDeviceName = toMonitor.DeviceName;
    }
}
