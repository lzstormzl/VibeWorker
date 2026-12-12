using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using VibeWorkers.Models;
using VibeWorkers.Services;
using WpfColor = System.Windows.Media.Color;

namespace VibeWorkers.Views;

public partial class ZoneOverlayWindow : Window
{
    private readonly DisplayScreenInfo _monitor;
    private double _opacity = 0.55;
    private IReadOnlyList<ZoneRect> _zones = Array.Empty<ZoneRect>();
    private ZoneRect? _hoveredZone;

    // Unreal Engine 5 Viewport Slate Palette + Brand Cyan (#48D4DF) Highlight
    private static readonly WpfColor NormalFillRgb = WpfColor.FromRgb(42, 45, 52);
    private static readonly SolidColorBrush NormalBorderBrush = new(WpfColor.FromArgb(220, 150, 156, 168));
    private static readonly WpfColor HoverFillRgb = WpfColor.FromRgb(36, 156, 168);
    private static readonly SolidColorBrush HoverBorderBrush = new(WpfColor.FromRgb(72, 212, 223));
    private static readonly SolidColorBrush LabelForeground = new(WpfColor.FromRgb(242, 242, 242));
    private static readonly SolidColorBrush SubLabelForeground = new(WpfColor.FromArgb(205, 195, 200, 210));
    private static readonly SolidColorBrush ScreenTagBrush = new(WpfColor.FromArgb(170, 18, 18, 18));

    public string MonitorDeviceName => _monitor.DeviceName;

    public ZoneOverlayWindow(DisplayScreenInfo monitor)
    {
        _monitor = monitor;
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.MakeClickThrough(hwnd);
        SyncToMonitor();
    }

    private void SyncToMonitor()
    {
        var b = _monitor.Bounds;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32Native.SetWindowPos(
                hwnd,
                Win32Native.HWND_TOPMOST,
                b.X, b.Y, b.Width, b.Height,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
            Win32Native.SetWindowPos(
                hwnd,
                Win32Native.HWND_TOP,
                0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
        }
    }

    public void UpdateZones(IReadOnlyList<ZoneRect> zones, double opacity)
    {
        _zones = zones;
        _opacity = Math.Clamp(opacity, 0.15, 0.92);
        if (IsVisible)
        {
            RenderZones();
        }
    }

    public void SetOverlayState(bool visible, ZoneRect? hoveredZone)
    {
        bool hoverChanged = _hoveredZone?.Id != hoveredZone?.Id;
        _hoveredZone = hoveredZone;

        if (!visible || _zones.Count == 0)
        {
            if (IsVisible) Hide();
            return;
        }

        if (!IsVisible)
        {
            Show();
            SyncToMonitor();
            RenderZones();
        }
        else if (hoverChanged)
        {
            RenderZones();
        }
    }

    private void RenderZones()
    {
        OverlayCanvas.Children.Clear();
        if (_zones.Count == 0) return;

        var source = PresentationSource.FromVisual(this);
        double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        byte normalAlpha = (byte)Math.Clamp((int)(_opacity * 255), 35, 235);
        byte hoverAlpha = (byte)Math.Clamp((int)(Math.Min(_opacity + 0.16, 0.86) * 255), 90, 235);

        var normalFill = new SolidColorBrush(WpfColor.FromArgb(normalAlpha, NormalFillRgb.R, NormalFillRgb.G, NormalFillRgb.B));
        var hoverFill = new SolidColorBrush(WpfColor.FromArgb(hoverAlpha, HoverFillRgb.R, HoverFillRgb.G, HoverFillRgb.B));

        int monLeft = _monitor.Bounds.X;
        int monTop = _monitor.Bounds.Y;

        for (int i = 0; i < _zones.Count; i++)
        {
            var zone = _zones[i];
            bool isHovered = _hoveredZone != null && zone.Id == _hoveredZone.Id;

            double left = (zone.X - monLeft) / scaleX;
            double top = (zone.Y - monTop) / scaleY;
            double width = zone.Width / scaleX;
            double height = zone.Height / scaleY;

            var border = new Border
            {
                Width = width,
                Height = height,
                Background = isHovered ? hoverFill : normalFill,
                BorderBrush = isHovered ? HoverBorderBrush : NormalBorderBrush,
                BorderThickness = new Thickness(isHovered ? 2.0 : 1.2),
                CornerRadius = new CornerRadius(3),
                SnapsToDevicePixels = true
            };

            var rootGrid = new Grid();

            // Corner screen badge
            var badge = new Border
            {
                Background = ScreenTagBrush,
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(8, 8, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = $"SCREEN {_monitor.DisplayNumber}",
                    Foreground = SubLabelForeground,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold
                }
            };
            rootGrid.Children.Add(badge);

            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };

            string zoneLabel = string.IsNullOrWhiteSpace(zone.Name) ? $"Zone {i + 1}" : zone.Name;
            stack.Children.Add(new TextBlock
            {
                Text = zone.IsPinned ? $"📌 {zoneLabel}" : zoneLabel,
                Foreground = LabelForeground,
                FontSize = isHovered ? 20 : 16,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            });

            stack.Children.Add(new TextBlock
            {
                Text = isHovered ? "Release to snap here" : $"{zone.Width} × {zone.Height}",
                Foreground = SubLabelForeground,
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            });

            rootGrid.Children.Add(stack);
            border.Child = rootGrid;

            Canvas.SetLeft(border, left);
            Canvas.SetTop(border, top);
            OverlayCanvas.Children.Add(border);
        }
    }
}
