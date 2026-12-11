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
        int x = wa.X, y = wa.Y, w = wa.Width, h = wa.Height, pad = 16;
        string dev = monitor.DeviceName;
        var zones = new List<Models.ZoneRect>();

        switch (templateIndex)
        {
            case 1: // 3-Zone Studio
                zones.Add(new Models.ZoneRect { Name = "Top Left", MonitorDeviceName = dev, X = x + pad, Y = y + pad, Width = (int)(w * 0.44), Height = (int)(h * 0.50) });
                zones.Add(new Models.ZoneRect { Name = "Bottom Left", MonitorDeviceName = dev, X = x + (int)(w * 0.06), Y = y + (int)(h * 0.54), Width = (int)(w * 0.44), Height = (int)(h * 0.43) });
                zones.Add(new Models.ZoneRect { Name = "Right Main", MonitorDeviceName = dev, X = x + (int)(w * 0.54), Y = y + (int)(h * 0.11), Width = (int)(w * 0.44), Height = (int)(h * 0.52) });
                break;
            case 2: // 2-Column Split
                int halfW = (w - pad * 3) / 2;
                zones.Add(new Models.ZoneRect { Name = "Left", MonitorDeviceName = dev, X = x + pad, Y = y + pad, Width = halfW, Height = h - pad * 2 });
                zones.Add(new Models.ZoneRect { Name = "Right", MonitorDeviceName = dev, X = x + pad * 2 + halfW, Y = y + pad, Width = halfW, Height = h - pad * 2 });
                break;
            case 3: // 3-Column Split
                int colW = (w - pad * 4) / 3;
                zones.Add(new Models.ZoneRect { Name = "Left", MonitorDeviceName = dev, X = x + pad, Y = y + pad, Width = colW, Height = h - pad * 2 });
                zones.Add(new Models.ZoneRect { Name = "Center", MonitorDeviceName = dev, X = x + pad * 2 + colW, Y = y + pad, Width = colW, Height = h - pad * 2 });
                zones.Add(new Models.ZoneRect { Name = "Right", MonitorDeviceName = dev, X = x + pad * 3 + colW * 2, Y = y + pad, Width = colW, Height = h - pad * 2 });
                break;
            case 4: // 2x2 Grid
                int gw = (w - pad * 3) / 2;
                int gh = (h - pad * 3) / 2;
                zones.Add(new Models.ZoneRect { Name = "Top Left", MonitorDeviceName = dev, X = x + pad, Y = y + pad, Width = gw, Height = gh });
                zones.Add(new Models.ZoneRect { Name = "Top Right", MonitorDeviceName = dev, X = x + pad * 2 + gw, Y = y + pad, Width = gw, Height = gh });
                zones.Add(new Models.ZoneRect { Name = "Bottom Left", MonitorDeviceName = dev, X = x + pad, Y = y + pad * 2 + gh, Width = gw, Height = gh });
                zones.Add(new Models.ZoneRect { Name = "Bottom Right", MonitorDeviceName = dev, X = x + pad * 2 + gw, Y = y + pad * 2 + gh, Width = gw, Height = gh });
                break;
            case 5: // Main + 2 Side
                int mainW = (int)((w - pad * 3) * 0.62);
                int sideW = (w - pad * 3) - mainW;
                int sideH = (h - pad * 3) / 2;
                zones.Add(new Models.ZoneRect { Name = "Main Viewport", MonitorDeviceName = dev, X = x + pad, Y = y + pad, Width = mainW, Height = h - pad * 2 });
                zones.Add(new Models.ZoneRect { Name = "Side Top", MonitorDeviceName = dev, X = x + pad * 2 + mainW, Y = y + pad, Width = sideW, Height = sideH });
                zones.Add(new Models.ZoneRect { Name = "Side Bottom", MonitorDeviceName = dev, X = x + pad * 2 + mainW, Y = y + pad * 2 + sideH, Width = sideW, Height = sideH });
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
