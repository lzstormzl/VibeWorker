using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using VibeWorkers.Models;
using VibeWorkers.Services;
using WpfCursors = System.Windows.Input.Cursors;
using WpfPoint = System.Windows.Point;
using WpfColor = System.Windows.Media.Color;

namespace VibeWorkers.Views;

public partial class ZoneEditorWindow : Window
{
    private readonly string _presetName;
    private readonly List<DisplayScreenInfo> _monitors;
    private readonly List<ZoneRect> _allWorkingZones;
    private readonly Dictionary<string, Border> _zoneVisuals = new();

    private DisplayScreenInfo _currentMonitor;
    private string? _selectedZoneId;
    private double _scaleX = 1.0;
    private double _scaleY = 1.0;
    private bool _suppressTemplateEvent;

    public List<ZoneRect> ResultZones => _allWorkingZones;

    public ZoneEditorWindow(string presetName, IEnumerable<ZoneRect> initialZones, DisplayScreenInfo? targetMonitor = null)
    {
        InitializeComponent();
        _presetName = presetName;
        _monitors = MonitorService.GetMonitors();
        _currentMonitor = targetMonitor
                          ?? _monitors.FirstOrDefault(m => m.IsPrimary)
                          ?? _monitors[0];

        _allWorkingZones = initialZones.Select(z =>
        {
            var c = z.Clone();
            if (string.IsNullOrEmpty(c.MonitorDeviceName))
            {
                var found = MonitorService.FindMonitorForZone(c, _monitors);
                if (found != null) c.MonitorDeviceName = found.DeviceName;
            }
            return c;
        }).ToList();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        MoveEditorToCurrentMonitor();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshDpiScale();
        UpdateHeaderAndSwitcher();
        RebuildVisuals();
        Focus();
    }

    private void RefreshDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        _scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        _scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
    }

    private void MoveEditorToCurrentMonitor()
    {
        var b = _currentMonitor.Bounds;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            // Move first, then size again so Windows updates DPI cleanly if moving between different-DPI monitors
            Win32Native.SetWindowPos(hwnd, new IntPtr(-1), b.X, b.Y, b.Width, b.Height, 0);
            Win32Native.SetWindowPos(hwnd, new IntPtr(-1), b.X, b.Y, b.Width, b.Height, 0);
        }
    }

    private void SwitchMonitor(DisplayScreenInfo monitor)
    {
        if (string.Equals(_currentMonitor.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
            return;

        _currentMonitor = monitor;
        _selectedZoneId = null;
        MoveEditorToCurrentMonitor();
        RefreshDpiScale();
        UpdateHeaderAndSwitcher();
        RebuildVisuals();
    }

    private void UpdateHeaderAndSwitcher()
    {
        PresetTitleText.Text = _presetName.ToUpperInvariant();
        MonitorSpecText.Text = $"   •   {_currentMonitor.FullLabel}";

        ScreenSwitcherPanel.Children.Clear();
        foreach (var mon in _monitors)
        {
            bool active = string.Equals(mon.DeviceName, _currentMonitor.DeviceName, StringComparison.OrdinalIgnoreCase);
            int count = GetZonesForMonitor(mon).Count;

            var btn = new System.Windows.Controls.Button
            {
                Content = $"{mon.ShortLabel} ({count})",
                Margin = new Thickness(4, 0, 0, 0),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Cursor = WpfCursors.Hand,
                Style = (Style)FindResource(active ? "PrimaryButton" : "SecondaryButton")
            };
            var captured = mon;
            btn.Click += (_, _) => SwitchMonitor(captured);
            ScreenSwitcherPanel.Children.Add(btn);
        }
    }

    private List<ZoneRect> GetZonesForMonitor(DisplayScreenInfo monitor)
    {
        return _allWorkingZones
            .Where(z =>
            {
                var target = MonitorService.FindMonitorForZone(z, _monitors);
                return target != null &&
                       string.Equals(target.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
    }

    private void RebuildVisuals()
    {
        EditorCanvas.Children.Clear();
        _zoneVisuals.Clear();

        foreach (var zone in GetZonesForMonitor(_currentMonitor))
        {
            var visual = CreateZoneVisual(zone);
            _zoneVisuals[zone.Id] = visual;
            EditorCanvas.Children.Add(visual);
            SyncVisualToZone(visual, zone);
        }

        UpdateSelectionVisuals();
        UpdateHeaderAndSwitcher();
    }

    private Border CreateZoneVisual(ZoneRect zone)
    {
        var rootBorder = new Border
        {
            Tag = zone,
            Background = new SolidColorBrush(WpfColor.FromArgb(150, 42, 45, 52)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(225, 160, 165, 175)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(3),
            SnapsToDevicePixels = true
        };

        var grid = new Grid();

        // Main drag thumb covers interior
        var moveThumb = new Thumb
        {
            Background = System.Windows.Media.Brushes.Transparent,
            Opacity = 0,
            Cursor = WpfCursors.SizeAll
        };
        moveThumb.DragStarted += (_, _) => SelectZone(zone.Id);
        moveThumb.DragDelta += (_, args) => MoveZoneByDip(zone, args.HorizontalChange, args.VerticalChange);
        grid.Children.Add(moveThumb);

        // Top-left Screen label tag
        var tagBorder = new Border
        {
            Background = new SolidColorBrush(WpfColor.FromArgb(190, 20, 20, 20)),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(8, 8, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = $"SCREEN {_currentMonitor.DisplayNumber}",
                Foreground = new SolidColorBrush(WpfColor.FromRgb(165, 165, 165)),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold
            }
        };
        grid.Children.Add(tagBorder);

        // Center label
        var centerStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        var nameBlock = new TextBlock
        {
            Text = zone.Name,
            Foreground = new SolidColorBrush(WpfColor.FromRgb(242, 242, 242)),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        var sizeBlock = new TextBlock
        {
            Text = zone.BoundsSummary,
            Foreground = new SolidColorBrush(WpfColor.FromRgb(180, 185, 195)),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        centerStack.Children.Add(nameBlock);
        centerStack.Children.Add(sizeBlock);
        grid.Children.Add(centerStack);

        // Top-right action buttons (Pin Toggle, Duplicate & Delete)
        var actionPanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0)
        };

        var pinBtn = new System.Windows.Controls.Button
        {
            Content = zone.IsPinned ? "📌" : "○",
            ToolTip = zone.IsPinned ? "Zone Pin: ON (stays Always-on-Top when layout is pinned). Click to turn OFF." : "Zone Pin: OFF (will NOT pin on top). Click to turn ON.",
            Width = 26,
            Height = 26,
            Margin = new Thickness(0, 0, 4, 0),
            Background = zone.IsPinned
                ? new SolidColorBrush(WpfColor.FromRgb(18, 45, 49))
                : new SolidColorBrush(WpfColor.FromArgb(220, 32, 32, 32)),
            Foreground = zone.IsPinned
                ? new SolidColorBrush(WpfColor.FromRgb(124, 234, 242))
                : new SolidColorBrush(WpfColor.FromRgb(140, 140, 140)),
            BorderBrush = zone.IsPinned
                ? new SolidColorBrush(WpfColor.FromRgb(72, 212, 223))
                : new SolidColorBrush(WpfColor.FromRgb(85, 85, 85)),
            BorderThickness = new Thickness(1),
            Cursor = WpfCursors.Hand
        };
        pinBtn.Click += (_, _) =>
        {
            zone.IsPinned = !zone.IsPinned;
            RebuildVisuals();
        };

        var dupBtn = new System.Windows.Controls.Button
        {
            Content = "⧉",
            ToolTip = "Duplicate zone",
            Width = 26,
            Height = 26,
            Margin = new Thickness(0, 0, 4, 0),
            Background = new SolidColorBrush(WpfColor.FromArgb(220, 32, 32, 32)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(85, 85, 85)),
            BorderThickness = new Thickness(1),
            Cursor = WpfCursors.Hand
        };
        dupBtn.Click += (_, _) =>
        {
            var copy = zone.Clone();
            copy.Id = Guid.NewGuid().ToString("N")[..8];
            copy.MonitorDeviceName = _currentMonitor.DeviceName;
            copy.Name = $"Zone {GetZonesForMonitor(_currentMonitor).Count + 1}";
            copy.X += 32;
            copy.Y += 32;
            ClampZoneToMonitor(copy);
            _allWorkingZones.Add(copy);
            _selectedZoneId = copy.Id;
            RebuildVisuals();
        };

        var delBtn = new System.Windows.Controls.Button
        {
            Content = "✕",
            ToolTip = "Delete zone",
            Width = 26,
            Height = 26,
            Background = new SolidColorBrush(WpfColor.FromArgb(220, 165, 42, 42)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(210, 90, 90)),
            BorderThickness = new Thickness(1),
            Cursor = WpfCursors.Hand
        };
        delBtn.Click += (_, _) =>
        {
            _allWorkingZones.Remove(zone);
            if (_selectedZoneId == zone.Id) _selectedZoneId = null;
            RebuildVisuals();
        };

        actionPanel.Children.Add(pinBtn);
        actionPanel.Children.Add(dupBtn);
        actionPanel.Children.Add(delBtn);
        grid.Children.Add(actionPanel);

        // 8 Resize Handles
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Left, VerticalAlignment.Stretch, 8, double.NaN, WpfCursors.SizeWE, -1, 0);
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Right, VerticalAlignment.Stretch, 8, double.NaN, WpfCursors.SizeWE, 1, 0);
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 8, WpfCursors.SizeNS, 0, -1);
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 8, WpfCursors.SizeNS, 0, 1);

        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Left, VerticalAlignment.Top, 14, 14, WpfCursors.SizeNWSE, -1, -1);
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Right, VerticalAlignment.Top, 14, 14, WpfCursors.SizeNESW, 1, -1);
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Left, VerticalAlignment.Bottom, 14, 14, WpfCursors.SizeNESW, -1, 1);
        AddResizeThumb(grid, zone, System.Windows.HorizontalAlignment.Right, VerticalAlignment.Bottom, 14, 14, WpfCursors.SizeNWSE, 1, 1);

        rootBorder.Child = grid;
        rootBorder.MouseLeftButtonDown += (_, args) =>
        {
            SelectZone(zone.Id);
            args.Handled = true;
        };

        return rootBorder;
    }

    private void AddResizeThumb(
        Grid grid,
        ZoneRect zone,
        System.Windows.HorizontalAlignment hAlign,
        VerticalAlignment vAlign,
        double width,
        double height,
        System.Windows.Input.Cursor cursor,
        int dirX,
        int dirY)
    {
        var thumb = new Thumb
        {
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign,
            Width = width,
            Height = height,
            Opacity = 0,
            Cursor = cursor
        };

        thumb.DragStarted += (_, _) => SelectZone(zone.Id);
        thumb.DragDelta += (_, args) => ResizeZoneByDip(zone, args.HorizontalChange, args.VerticalChange, dirX, dirY);
        grid.Children.Add(thumb);
    }

    private void MoveZoneByDip(ZoneRect zone, double dxDip, double dyDip)
    {
        int dx = (int)Math.Round(dxDip * _scaleX);
        int dy = (int)Math.Round(dyDip * _scaleY);

        int newX = zone.X + dx;
        int newY = zone.Y + dy;

        if (SnapGridCheck.IsChecked == true)
        {
            newX = _currentMonitor.Bounds.X + SnapToGrid(newX - _currentMonitor.Bounds.X, 16);
            newY = _currentMonitor.Bounds.Y + SnapToGrid(newY - _currentMonitor.Bounds.Y, 16);
        }

        zone.X = newX;
        zone.Y = newY;
        zone.MonitorDeviceName = _currentMonitor.DeviceName;
        ClampZoneToMonitor(zone);

        if (_zoneVisuals.TryGetValue(zone.Id, out var border))
            SyncVisualToZone(border, zone);
    }

    private void ResizeZoneByDip(ZoneRect zone, double dxDip, double dyDip, int dirX, int dirY)
    {
        int dx = (int)Math.Round(dxDip * _scaleX);
        int dy = (int)Math.Round(dyDip * _scaleY);

        int x = zone.X, y = zone.Y, w = zone.Width, h = zone.Height;

        if (dirX < 0)
        {
            int nextW = Math.Max(180, w - dx);
            x += (w - nextW);
            w = nextW;
        }
        else if (dirX > 0)
        {
            w = Math.Max(180, w + dx);
        }

        if (dirY < 0)
        {
            int nextH = Math.Max(140, h - dy);
            y += (h - nextH);
            h = nextH;
        }
        else if (dirY > 0)
        {
            h = Math.Max(140, h + dy);
        }

        if (SnapGridCheck.IsChecked == true)
        {
            if (dirX < 0) { int sx = _currentMonitor.Bounds.X + SnapToGrid(x - _currentMonitor.Bounds.X, 16); w += (x - sx); x = sx; }
            else if (dirX > 0) { w = Math.Max(180, SnapToGrid(w, 16)); }

            if (dirY < 0) { int sy = _currentMonitor.Bounds.Y + SnapToGrid(y - _currentMonitor.Bounds.Y, 16); h += (y - sy); y = sy; }
            else if (dirY > 0) { h = Math.Max(140, SnapToGrid(h, 16)); }
        }

        zone.X = x;
        zone.Y = y;
        zone.Width = w;
        zone.Height = h;
        zone.MonitorDeviceName = _currentMonitor.DeviceName;
        ClampZoneToMonitor(zone);

        if (_zoneVisuals.TryGetValue(zone.Id, out var border))
            SyncVisualToZone(border, zone);
    }

    private void ClampZoneToMonitor(ZoneRect zone)
    {
        var b = _currentMonitor.Bounds;
        zone.Width = Math.Min(zone.Width, b.Width);
        zone.Height = Math.Min(zone.Height, b.Height);
        zone.X = Math.Clamp(zone.X, b.X, b.Right - zone.Width);
        zone.Y = Math.Clamp(zone.Y, b.Y, b.Bottom - zone.Height);
    }

    private static int SnapToGrid(int val, int grid) => (int)Math.Round(val / (double)grid) * grid;

    private void SyncVisualToZone(Border border, ZoneRect zone)
    {
        int monLeft = _currentMonitor.Bounds.X;
        int monTop = _currentMonitor.Bounds.Y;

        Canvas.SetLeft(border, (zone.X - monLeft) / _scaleX);
        Canvas.SetTop(border, (zone.Y - monTop) / _scaleY);
        border.Width = zone.Width / _scaleX;
        border.Height = zone.Height / _scaleY;

        if (border.Child is Grid g)
        {
            foreach (var child in g.Children)
            {
                if (child is StackPanel sp && sp.Children.Count >= 2 && sp.Children[1] is TextBlock sizeTb)
                {
                    sizeTb.Text = zone.BoundsSummary;
                }
            }
        }
    }

    private void SelectZone(string? id)
    {
        _selectedZoneId = id;
        UpdateSelectionVisuals();
    }

    private void UpdateSelectionVisuals()
    {
        foreach (var kv in _zoneVisuals)
        {
            bool isSel = kv.Key == _selectedZoneId;
            kv.Value.BorderBrush = isSel
                ? new SolidColorBrush(WpfColor.FromRgb(72, 212, 223)) // Brand Cyan #48D4DF
                : new SolidColorBrush(WpfColor.FromArgb(225, 160, 165, 175));
            kv.Value.BorderThickness = new Thickness(isSel ? 2.5 : 1.5);
            kv.Value.Background = isSel
                ? new SolidColorBrush(WpfColor.FromArgb(165, 22, 96, 108))
                : new SolidColorBrush(WpfColor.FromArgb(150, 42, 45, 52));
            System.Windows.Controls.Panel.SetZIndex(kv.Value, isSel ? 10 : 1);
        }
    }

    private void EditorCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WpfPoint pos = e.GetPosition(EditorCanvas);
            int px = _currentMonitor.Bounds.X + (int)Math.Round(pos.X * _scaleX) - 320;
            int py = _currentMonitor.Bounds.Y + (int)Math.Round(pos.Y * _scaleY) - 220;

            var zone = new ZoneRect
            {
                Name = $"Zone {GetZonesForMonitor(_currentMonitor).Count + 1}",
                MonitorDeviceName = _currentMonitor.DeviceName,
                X = SnapGridCheck.IsChecked == true ? _currentMonitor.Bounds.X + SnapToGrid(px - _currentMonitor.Bounds.X, 16) : px,
                Y = SnapGridCheck.IsChecked == true ? _currentMonitor.Bounds.Y + SnapToGrid(py - _currentMonitor.Bounds.Y, 16) : py,
                Width = 640,
                Height = 440
            };
            ClampZoneToMonitor(zone);
            _allWorkingZones.Add(zone);
            _selectedZoneId = zone.Id;
            RebuildVisuals();
        }
        else
        {
            SelectZone(null);
        }
    }

    private void AddZone_Click(object sender, RoutedEventArgs e)
    {
        var wa = _currentMonitor.WorkingArea;
        int currentCount = GetZonesForMonitor(_currentMonitor).Count;
        int offset = (currentCount % 6) * 36;

        var zone = new ZoneRect
        {
            Name = $"Zone {currentCount + 1}",
            MonitorDeviceName = _currentMonitor.DeviceName,
            X = wa.X + 80 + offset,
            Y = wa.Y + 120 + offset,
            Width = Math.Min(720, wa.Width / 2),
            Height = Math.Min(480, wa.Height / 2)
        };
        ClampZoneToMonitor(zone);
        _allWorkingZones.Add(zone);
        _selectedZoneId = zone.Id;
        RebuildVisuals();
    }

    private void TemplateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTemplateEvent || TemplateCombo.SelectedIndex <= 0) return;

        // Remove ONLY zones on the current monitor, preserving all other monitors!
        var onThisScreen = GetZonesForMonitor(_currentMonitor);
        foreach (var z in onThisScreen)
            _allWorkingZones.Remove(z);

        var generated = MonitorService.CreateTemplateForMonitor(TemplateCombo.SelectedIndex, _currentMonitor);
        _allWorkingZones.AddRange(generated);

        _selectedZoneId = null;
        RebuildVisuals();

        _suppressTemplateEvent = true;
        TemplateCombo.SelectedIndex = 0;
        _suppressTemplateEvent = false;
    }

    private void ClearScreen_Click(object sender, RoutedEventArgs e)
    {
        var onThisScreen = GetZonesForMonitor(_currentMonitor);
        foreach (var z in onThisScreen)
            _allWorkingZones.Remove(z);

        _selectedZoneId = null;
        RebuildVisuals();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Cancel_Click(sender, e);
            return;
        }

        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Save_Click(sender, e);
            return;
        }

        if (_selectedZoneId == null) return;
        var zone = _allWorkingZones.FirstOrDefault(z => z.Id == _selectedZoneId);
        if (zone == null) return;

        if (e.Key == Key.Delete)
        {
            _allWorkingZones.Remove(zone);
            _selectedZoneId = null;
            RebuildVisuals();
            return;
        }

        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 32 : 8;
        bool moved = true;
        switch (e.Key)
        {
            case Key.Left: zone.X -= step; break;
            case Key.Right: zone.X += step; break;
            case Key.Up: zone.Y -= step; break;
            case Key.Down: zone.Y += step; break;
            default: moved = false; break;
        }

        if (moved)
        {
            ClampZoneToMonitor(zone);
            if (_zoneVisuals.TryGetValue(zone.Id, out var border))
                SyncVisualToZone(border, zone);
        }
    }
}
