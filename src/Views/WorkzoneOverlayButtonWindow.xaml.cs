using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using VibeWorkers.Models;
using VibeWorkers.Services;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;

namespace VibeWorkers.Views;

public partial class WorkzoneOverlayButtonWindow : Window
{
    private const int WM_ACTIVATE = 0x0006;

    private static readonly SolidColorBrush IdleBackground = new(WpfColor.FromRgb(0x1A, 0x1A, 0x1A));
    private static readonly SolidColorBrush HoverBackground = new(WpfColor.FromRgb(0x23, 0x28, 0x2B));
    private static readonly SolidColorBrush IdleBorder = new(WpfColor.FromRgb(0x3F, 0x3F, 0x3F));
    private static readonly SolidColorBrush HoverBorder = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleAccentStrip = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleGripBrush = new(WpfColor.FromRgb(0x5E, 0x5E, 0x5E));
    private static readonly SolidColorBrush IdleIconBrush = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleLabelBrush = new(WpfColor.FromRgb(0xF0, 0xF0, 0xF0));
    private static readonly SolidColorBrush IdleBadgeBg = new(WpfColor.FromRgb(0x12, 0x2D, 0x31));
    private static readonly SolidColorBrush IdleBadgeBorder = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleBadgeText = new(WpfColor.FromRgb(0x7C, 0xEA, 0xF2));

    // Active / Raised state: same sleek dark UE5 pill design shifted to warm orange tone
    private static readonly SolidColorBrush ActiveBackground = new(WpfColor.FromRgb(0x1E, 0x18, 0x13));
    private static readonly SolidColorBrush ActiveHoverBackground = new(WpfColor.FromRgb(0x2A, 0x21, 0x18));
    private static readonly SolidColorBrush ActiveBorder = new(WpfColor.FromRgb(0xB8, 0x6D, 0x24));
    private static readonly SolidColorBrush ActiveHoverBorder = new(WpfColor.FromRgb(0xF2, 0x9F, 0x4B));
    private static readonly SolidColorBrush ActiveAccentStrip = new(WpfColor.FromRgb(0xE8, 0x8A, 0x2E));
    private static readonly SolidColorBrush ActiveGripBrush = new(WpfColor.FromRgb(0x7A, 0x62, 0x4B));
    private static readonly SolidColorBrush ActiveIconBrush = new(WpfColor.FromRgb(0xF2, 0x9F, 0x4B));
    private static readonly SolidColorBrush ActiveLabelBrush = new(WpfColor.FromRgb(0xF5, 0xEC, 0xE4));
    private static readonly SolidColorBrush ActiveBadgeBg = new(WpfColor.FromRgb(0x2E, 0x1F, 0x12));
    private static readonly SolidColorBrush ActiveBadgeBorder = new(WpfColor.FromRgb(0xE8, 0x8A, 0x2E));
    private static readonly SolidColorBrush ActiveBadgeText = new(WpfColor.FromRgb(0xF7, 0xBE, 0x7C));

    private static readonly SolidColorBrush LinkedDotBrush = new(WpfColor.FromRgb(0x2D, 0x9E, 0x5B));
    private static readonly SolidColorBrush IdleDotBrush = new(WpfColor.FromRgb(0x6E, 0x6E, 0x6E));

    private string _presetId;
    private DisplayScreenInfo _monitor;
    private IntPtr _hwnd;
    private IntPtr _prevForegroundHwnd;
    private double _baseOpacity = 0.60;
    private OverlayButtonPosition? _savedPosition;
    private int _defaultSlotIndex;
    private string _layoutName = "Layout";
    private int _zoneCount;
    private int _linkedCount;
    private bool _isRaised;
    private bool _isPinnedLayout;

    private bool _isPointerDown;
    private bool _isDragging;
    private bool _isContextMenuOpen;
    private Win32Native.POINT _dragStartCursor;
    private Win32Native.RECT _dragStartRect;

    private readonly DispatcherTimer _flashTimer;

    public string PresetId => _presetId;
    public string MonitorDeviceName => _monitor.DeviceName;
    public IntPtr WindowHandle => _hwnd;
    public bool IsContextMenuOpen => _isContextMenuOpen;

    public event Action<string, string>? ToggleRequested;
    public event Action<string, string, OverlayButtonPosition>? PositionChanged;
    public event Action<double>? OpacityPresetSelected;
    public event Action<string>? DeactivatePresetRequested;
    public event Action? HideAllRequested;
    public event Action? OpenMainWindowRequested;
    public event Action<string>? TogglePinPresetRequested;
    public event Action<string>? DetectWindowsForPresetRequested;
    public event Action<string, string>? ResetPositionRequested;

    public WorkzoneOverlayButtonWindow(string presetId, DisplayScreenInfo monitor)
    {
        _presetId = presetId;
        _monitor = monitor;
        InitializeComponent();

        // Start offscreen until SourceInitialized positions us accurately in physical screen pixels
        Left = -20000;
        Top = -20000;

        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            ApplyVisualState();
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => ApplyPosition(forceTopMost: true);
        SizeChanged += (_, _) =>
        {
            if (!_isDragging && IsVisible)
            {
                ApplyPosition(forceTopMost: false);
            }
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Native.MakeToolWindow(_hwnd);
        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProcHook);
        ApplyPosition(forceTopMost: true);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_ACTIVATE)
        {
            int state = (int)(wParam.ToInt64() & 0xFFFF);
            if (state != 0 && lParam != IntPtr.Zero && lParam != _hwnd)
            {
                _prevForegroundHwnd = lParam;
            }
        }
        return IntPtr.Zero;
    }

    public void UpdateInfo(
        DisplayScreenInfo monitor,
        double opacity,
        string layoutName,
        int zoneCount,
        int linkedCount,
        bool isRaised,
        bool isPinnedLayout,
        int defaultSlotIndex,
        OverlayButtonPosition? savedPosition)
    {
        bool monitorBoundsChanged = _monitor.Bounds != monitor.Bounds || _monitor.WorkingArea != monitor.WorkingArea;
        bool slotChanged = _defaultSlotIndex != defaultSlotIndex;
        _monitor = monitor;
        _baseOpacity = Math.Clamp(opacity, 0.10, 1.0);
        _layoutName = string.IsNullOrWhiteSpace(layoutName) ? "Layout" : layoutName.Trim();
        _zoneCount = zoneCount;
        _linkedCount = linkedCount;
        _isRaised = isRaised;
        _isPinnedLayout = isPinnedLayout;
        _defaultSlotIndex = Math.Max(0, defaultSlotIndex);

        bool posChanged = !PositionsEqual(_savedPosition, savedPosition);
        _savedPosition = savedPosition != null
            ? new OverlayButtonPosition { RelX = savedPosition.RelX, RelY = savedPosition.RelY }
            : null;

        LabelText.Text = _layoutName;
        CountText.Text = $"{_linkedCount}/{_zoneCount}";
        string clickAction = _isRaised
            ? $"Left-click: Send \"{_layoutName}\" behind other windows"
            : $"Left-click: Switch to \"{_layoutName}\" on this screen";
        PillBorder.ToolTip =
            $"{_layoutName}  •  Screen {_monitor.DisplayNumber} ({_linkedCount}/{_zoneCount} linked)\n" +
            $"{clickAction}\n" +
            "Drag: Move button  •  Right-click: Opacity & options";

        ApplyVisualState();

        if (IsVisible && (monitorBoundsChanged || posChanged || (_savedPosition == null && slotChanged)) && !_isDragging)
        {
            ApplyPosition(forceTopMost: false);
        }
    }

    public void SetBaseOpacity(double opacity)
    {
        _baseOpacity = Math.Clamp(opacity, 0.10, 1.0);
        ApplyVisualState();
    }

    public void ShowOverlay()
    {
        if (!IsVisible)
        {
            ApplyVisualState();
            Show();
            ApplyPosition(forceTopMost: true);
        }
        else
        {
            EnsureTopMost();
        }
    }

    public void HideOverlay()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    public void EnsureTopMost(bool hardResetIfNeeded = false)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible || _isContextMenuOpen)
            return;

        const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;

        if (hardResetIfNeeded)
        {
            Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        }

        // Ensure WS_EX_TOPMOST is active, then HWND_TOP lifts the window to Z=0 (above all pinned/topmost windows!)
        Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_TOP, 0, 0, 0, 0, flags);
    }

    public void ApplyPosition(bool forceTopMost)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible)
            return;

        if (!Win32Native.GetWindowRect(_hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0)
            return;

        var bounds = _monitor.Bounds;
        var wa = _monitor.WorkingArea;
        int availW = Math.Max(0, bounds.Width - rect.Width);
        int availH = Math.Max(0, bounds.Height - rect.Height);

        int physX;
        int physY;

        if (_savedPosition != null)
        {
            physX = bounds.X + (int)Math.Round(Math.Clamp(_savedPosition.RelX, 0.0, 1.0) * availW);
            physY = bounds.Y + (int)Math.Round(Math.Clamp(_savedPosition.RelY, 0.0, 1.0) * availH);
        }
        else
        {
            // Default: bottom-right left-aligned vertical column stacked bottom-up in SAVED LAYOUTS order (above VibeWorkers button)
            var dpi = VisualTreeHelper.GetDpi(this);
            (physX, physY) = OverlayButtonLayoutDefaults.ComputeDefaultPosition(
                wa,
                rect.Width,
                rect.Height,
                _defaultSlotIndex,
                dpi.DpiScaleX,
                dpi.DpiScaleY);
        }

        physX = Math.Clamp(physX, bounds.X, Math.Max(bounds.X, bounds.Right - rect.Width));
        physY = Math.Clamp(physY, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - rect.Height));

        if (!forceTopMost && rect.Left == physX && rect.Top == physY)
            return;

        Win32Native.SetWindowPos(
            _hwnd,
            Win32Native.HWND_TOPMOST,
            physX,
            physY,
            0, 0,
            Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);

        if (forceTopMost)
        {
            Win32Native.SetWindowPos(
                _hwnd,
                Win32Native.HWND_TOP,
                0, 0, 0, 0,
                Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
        }
    }

    private void ApplyVisualState()
    {
        bool activeHover = PillBorder.IsMouseOver || _isDragging || _isContextMenuOpen;

        if (_isRaised)
        {
            IconText.Text = "▼";
            AccentStrip.Background = ActiveAccentStrip;
            GripText.Foreground = ActiveGripBrush;
            IconText.Foreground = ActiveIconBrush;
            LabelText.Foreground = ActiveLabelBrush;
            CountBadge.Background = ActiveBadgeBg;
            CountBadge.BorderBrush = ActiveBadgeBorder;
            CountText.Foreground = ActiveBadgeText;
            StatusDot.Fill = _linkedCount > 0 ? LinkedDotBrush : IdleDotBrush;
            PillBorder.Background = activeHover ? ActiveHoverBackground : ActiveBackground;
            PillBorder.BorderBrush = activeHover ? ActiveHoverBorder : ActiveBorder;
        }
        else
        {
            IconText.Text = "▲";
            AccentStrip.Background = IdleAccentStrip;
            GripText.Foreground = IdleGripBrush;
            IconText.Foreground = IdleIconBrush;
            LabelText.Foreground = IdleLabelBrush;
            CountBadge.Background = IdleBadgeBg;
            CountBadge.BorderBrush = IdleBadgeBorder;
            CountText.Foreground = IdleBadgeText;
            StatusDot.Fill = _linkedCount > 0 ? LinkedDotBrush : IdleDotBrush;
            PillBorder.Background = activeHover ? HoverBackground : IdleBackground;
            PillBorder.BorderBrush = activeHover ? HoverBorder : IdleBorder;
        }

        Opacity = _flashTimer.IsEnabled
            ? 1.0
            : activeHover
                ? Math.Min(1.0, Math.Max(_baseOpacity, 0.92))
                : _baseOpacity;
    }

    private void FlashClickFeedback()
    {
        _flashTimer.Stop();
        _flashTimer.Start();
        ApplyVisualState();
    }

    private void PillBorder_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => ApplyVisualState();

    private void PillBorder_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => ApplyVisualState();

    private void PillBorder_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_hwnd == IntPtr.Zero) return;

        if (!Win32Native.GetCursorPos(out _dragStartCursor) ||
            !Win32Native.GetWindowRect(_hwnd, out _dragStartRect))
        {
            return;
        }

        _isPointerDown = true;
        _isDragging = false;
        PillBorder.CaptureMouse();
        e.Handled = true;
    }

    private void PillBorder_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isPointerDown || _hwnd == IntPtr.Zero)
            return;

        if (!Win32Native.GetCursorPos(out var cur))
            return;

        int dx = cur.X - _dragStartCursor.X;
        int dy = cur.Y - _dragStartCursor.Y;

        if (!_isDragging && (Math.Abs(dx) > 5 || Math.Abs(dy) > 5))
        {
            _isDragging = true;
            PillBorder.Cursor = WpfCursors.SizeAll;
        }

        if (_isDragging)
        {
            var bounds = _monitor.Bounds;
            int newX = Math.Clamp(_dragStartRect.Left + dx, bounds.X, Math.Max(bounds.X, bounds.Right - _dragStartRect.Width));
            int newY = Math.Clamp(_dragStartRect.Top + dy, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - _dragStartRect.Height));

            Win32Native.SetWindowPos(
                _hwnd,
                Win32Native.HWND_TOPMOST,
                newX,
                newY,
                0, 0,
                Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
        }
    }

    private void PillBorder_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown)
            return;

        bool wasDragging = _isDragging;
        _isPointerDown = false;
        _isDragging = false;

        if (PillBorder.IsMouseCaptured)
        {
            PillBorder.ReleaseMouseCapture();
        }
        PillBorder.Cursor = WpfCursors.Hand;
        e.Handled = true;

        if (wasDragging)
        {
            if (_hwnd != IntPtr.Zero && Win32Native.GetWindowRect(_hwnd, out var finalRect))
            {
                var bounds = _monitor.Bounds;
                int availW = Math.Max(1, bounds.Width - finalRect.Width);
                int availH = Math.Max(1, bounds.Height - finalRect.Height);

                _savedPosition = new OverlayButtonPosition
                {
                    RelX = Math.Clamp((finalRect.Left - bounds.X) / (double)availW, 0.0, 1.0),
                    RelY = Math.Clamp((finalRect.Top - bounds.Y) / (double)availH, 0.0, 1.0)
                };
                PositionChanged?.Invoke(_presetId, _monitor.DeviceName, _savedPosition);
            }

            // Return focus to whatever app was active before dragging the button
            if (_prevForegroundHwnd != IntPtr.Zero && Win32Native.IsWindow(_prevForegroundHwnd))
            {
                Win32Native.SetForegroundWindow(_prevForegroundHwnd);
            }
            ApplyVisualState();
        }
        else
        {
            FlashClickFeedback();
            ToggleRequested?.Invoke(_presetId, _monitor.DeviceName);
        }
    }

    private void PillBorder_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPointerDown = false;
        _isDragging = false;
        PillBorder.Cursor = WpfCursors.Hand;
        ApplyVisualState();
    }

    private void PillBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = BuildContextMenu();
        menu.PlacementTarget = PillBorder;
        menu.Opened += (_, _) =>
        {
            _isContextMenuOpen = true;
            ApplyVisualState();
        };
        menu.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            ApplyVisualState();
            EnsureTopMost();
        };
        menu.IsOpen = true;
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkOverlayContextMenu")
        };

        var itemStyle = (Style)FindResource("DarkOverlayMenuItem");
        var sepStyle = (Style)FindResource("DarkOverlaySeparator");

        var toggleItem = new MenuItem
        {
            Header = _isRaised
                ? $"▼ Send \"{_layoutName}\" to Back"
                : $"▲ Switch to \"{_layoutName}\"",
            FontWeight = FontWeights.SemiBold,
            Style = itemStyle
        };
        toggleItem.Click += (_, _) =>
        {
            FlashClickFeedback();
            ToggleRequested?.Invoke(_presetId, _monitor.DeviceName);
        };
        menu.Items.Add(toggleItem);

        var detectItem = new MenuItem
        {
            Header = "⟳ Detect Open Windows",
            Style = itemStyle
        };
        detectItem.Click += (_, _) => DetectWindowsForPresetRequested?.Invoke(_presetId);
        menu.Items.Add(detectItem);

        var pinItem = new MenuItem
        {
            Header = _isPinnedLayout ? $"📌 Unpin \"{_layoutName}\"" : $"📌 Pin \"{_layoutName}\" on Top",
            IsChecked = _isPinnedLayout,
            Style = itemStyle
        };
        pinItem.Click += (_, _) => TogglePinPresetRequested?.Invoke(_presetId);
        menu.Items.Add(pinItem);

        menu.Items.Add(new Separator { Style = sepStyle });

        var opacityMenu = new MenuItem
        {
            Header = $"Opacity ({(int)Math.Round(_baseOpacity * 100)}%)",
            Style = itemStyle
        };
        int[] presets = { 15, 30, 50, 65, 80, 100 };
        int currentPct = (int)Math.Round(_baseOpacity * 100);
        foreach (int pct in presets)
        {
            double val = pct / 100.0;
            var opItem = new MenuItem
            {
                Header = $"{pct}%",
                IsChecked = Math.Abs(currentPct - pct) <= 4,
                Style = itemStyle
            };
            opItem.Click += (_, _) => OpacityPresetSelected?.Invoke(val);
            opacityMenu.Items.Add(opItem);
        }
        menu.Items.Add(opacityMenu);

        var resetPosItem = new MenuItem
        {
            Header = "Reset Button Position",
            Style = itemStyle
        };
        resetPosItem.Click += (_, _) => ResetPositionRequested?.Invoke(_presetId, _monitor.DeviceName);
        menu.Items.Add(resetPosItem);

        menu.Items.Add(new Separator { Style = sepStyle });

        var openAppItem = new MenuItem
        {
            Header = "Open VibeWorkers",
            Style = itemStyle
        };
        openAppItem.Click += (_, _) => OpenMainWindowRequested?.Invoke();
        menu.Items.Add(openAppItem);

        var deactivateItem = new MenuItem
        {
            Header = $"Deactivate \"{_layoutName}\" Button",
            Style = itemStyle
        };
        deactivateItem.Click += (_, _) => DeactivatePresetRequested?.Invoke(_presetId);
        menu.Items.Add(deactivateItem);

        var hideAllItem = new MenuItem
        {
            Header = "Disable All Overlay Buttons",
            Style = itemStyle
        };
        hideAllItem.Click += (_, _) => HideAllRequested?.Invoke();
        menu.Items.Add(hideAllItem);

        return menu;
    }

    private static bool PositionsEqual(OverlayButtonPosition? a, OverlayButtonPosition? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return Math.Abs(a.RelX - b.RelX) < 0.0005 && Math.Abs(a.RelY - b.RelY) < 0.0005;
    }
}
