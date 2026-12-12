using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using VibeWorkers.Models;
using VibeWorkers.Services;
using Forms = System.Windows.Forms;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;

namespace VibeWorkers.Views;

public partial class AppOverlayButtonWindow : Window
{
    private const int WM_ACTIVATE = 0x0006;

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

    // Minimized / Hidden state (Cyan dark UE5 pill — click to restore)
    private static readonly SolidColorBrush IdleBackground = new(WpfColor.FromRgb(0x1A, 0x1A, 0x1A));
    private static readonly SolidColorBrush HoverBackground = new(WpfColor.FromRgb(0x23, 0x28, 0x2B));
    private static readonly SolidColorBrush IdleBorder = new(WpfColor.FromRgb(0x3F, 0x3F, 0x3F));
    private static readonly SolidColorBrush HoverBorder = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleAccentStrip = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleGripBrush = new(WpfColor.FromRgb(0x5E, 0x5E, 0x5E));
    private static readonly SolidColorBrush IdleLabelBrush = new(WpfColor.FromRgb(0xF0, 0xF0, 0xF0));
    private static readonly SolidColorBrush IdleBadgeBg = new(WpfColor.FromRgb(0x12, 0x2D, 0x31));
    private static readonly SolidColorBrush IdleBadgeBorder = new(WpfColor.FromRgb(0x48, 0xD4, 0xDF));
    private static readonly SolidColorBrush IdleBadgeText = new(WpfColor.FromRgb(0x7C, 0xEA, 0xF2));

    // Open / Visible state (Warm Orange dark UE5 pill — click to minimize)
    private static readonly SolidColorBrush OpenBackground = new(WpfColor.FromRgb(0x1E, 0x18, 0x13));
    private static readonly SolidColorBrush OpenHoverBackground = new(WpfColor.FromRgb(0x2A, 0x21, 0x18));
    private static readonly SolidColorBrush OpenBorder = new(WpfColor.FromRgb(0xB8, 0x6D, 0x24));
    private static readonly SolidColorBrush OpenHoverBorder = new(WpfColor.FromRgb(0xF2, 0x9F, 0x4B));
    private static readonly SolidColorBrush OpenAccentStrip = new(WpfColor.FromRgb(0xE8, 0x8A, 0x2E));
    private static readonly SolidColorBrush OpenGripBrush = new(WpfColor.FromRgb(0x7A, 0x62, 0x4B));
    private static readonly SolidColorBrush OpenLabelBrush = new(WpfColor.FromRgb(0xF5, 0xEC, 0xE4));
    private static readonly SolidColorBrush OpenBadgeBg = new(WpfColor.FromRgb(0x2E, 0x1F, 0x12));
    private static readonly SolidColorBrush OpenBadgeBorder = new(WpfColor.FromRgb(0xE8, 0x8A, 0x2E));
    private static readonly SolidColorBrush OpenBadgeText = new(WpfColor.FromRgb(0xF7, 0xBE, 0x7C));

    private readonly uint _ownProcessId = (uint)Process.GetCurrentProcess().Id;
    private readonly HashSet<IntPtr> _unbeatableCoveringHwnds = new();

    private IntPtr _hwnd;
    private IntPtr _prevForegroundHwnd;
    private double _baseOpacity = 0.60;
    private bool _isMainWindowOpen = true;
    private bool _isPausedForEditor;
    private bool _isEnabled = true;
    private string _monitorDeviceName = string.Empty;
    private string _defaultMonitorDeviceName = string.Empty;
    private OverlayButtonPosition? _savedPosition;

    private bool _isPointerDown;
    private bool _isDragging;
    private bool _isContextMenuOpen;
    private Win32Native.POINT _dragStartCursor;
    private Win32Native.RECT _dragStartRect;

    private readonly DispatcherTimer _flashTimer;
    private readonly DispatcherTimer _topMostTimer;

    public IntPtr WindowHandle => _hwnd;

    public event Action? ToggleMinimizeRequested;
    public event Action<string, OverlayButtonPosition>? PositionChanged;
    public event Action<double>? OpacityPresetSelected;
    public event Action? ResetPositionRequested;
    public event Action? HideRequested;

    public AppOverlayButtonWindow()
    {
        InitializeComponent();

        Left = -20000;
        Top = -20000;

        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            ApplyVisualState();
        };

        _topMostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _topMostTimer.Tick += (_, _) => MaintainTopMost();

        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _topMostTimer.Start();
            else _topMostTimer.Stop();
        };
        Closed += (_, _) => _topMostTimer.Stop();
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

    public void UpdateState(
        bool enabled,
        double opacity,
        bool isMainWindowOpen,
        string? monitorDeviceName,
        OverlayButtonPosition? savedPosition,
        string? defaultMonitorDeviceName = null)
    {
        _isEnabled = enabled;
        _baseOpacity = Math.Clamp(opacity, 0.10, 1.0);
        _isMainWindowOpen = isMainWindowOpen;

        bool monitorChanged = !string.Equals(_monitorDeviceName, monitorDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                              !string.Equals(_defaultMonitorDeviceName, defaultMonitorDeviceName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        bool posChanged = !PositionsEqual(_savedPosition, savedPosition);

        _monitorDeviceName = monitorDeviceName ?? string.Empty;
        _defaultMonitorDeviceName = defaultMonitorDeviceName ?? string.Empty;
        _savedPosition = savedPosition != null
            ? new OverlayButtonPosition { RelX = savedPosition.RelX, RelY = savedPosition.RelY }
            : null;

        PillBorder.ToolTip = _isMainWindowOpen
            ? "VibeWorkers is open\nLeft-click: Minimize VibeWorkers\nDrag: Move anywhere (across monitors)  •  Right-click: Opacity & options"
            : "VibeWorkers is minimized\nLeft-click: Restore VibeWorkers\nDrag: Move anywhere (across monitors)  •  Right-click: Opacity & options";

        ApplyVisualState();

        bool shouldShow = _isEnabled && !_isPausedForEditor;
        if (shouldShow)
        {
            if (!IsVisible)
            {
                Show();
                ApplyPosition(forceTopMost: true);
            }
            else if ((monitorChanged || posChanged) && !_isDragging)
            {
                ApplyPosition(forceTopMost: true);
            }
            else
            {
                EnsureTopMost();
            }
        }
        else if (IsVisible)
        {
            Hide();
        }
    }

    public void SetMainWindowOpenState(bool isOpen)
    {
        if (_isMainWindowOpen == isOpen) return;
        _isMainWindowOpen = isOpen;
        PillBorder.ToolTip = _isMainWindowOpen
            ? "VibeWorkers is open\nLeft-click: Minimize VibeWorkers\nDrag: Move anywhere (across monitors)  •  Right-click: Opacity & options"
            : "VibeWorkers is minimized\nLeft-click: Restore VibeWorkers\nDrag: Move anywhere (across monitors)  •  Right-click: Opacity & options";
        ApplyVisualState();
    }

    public void SetBaseOpacity(double opacity)
    {
        _baseOpacity = Math.Clamp(opacity, 0.10, 1.0);
        ApplyVisualState();
    }

    public void SetEditorPaused(bool paused)
    {
        _isPausedForEditor = paused;
        if (paused)
        {
            if (IsVisible) Hide();
        }
        else if (_isEnabled)
        {
            if (!IsVisible)
            {
                ApplyVisualState();
                Show();
            }
            ApplyPosition(forceTopMost: true);
        }
    }

    public void EnsureTopMost(bool hardResetIfNeeded = false)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible || _isContextMenuOpen || _isPausedForEditor)
            return;

        if (!hardResetIfNeeded)
            _unbeatableCoveringHwnds.Clear();

        const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER;

        if (hardResetIfNeeded)
        {
            Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        }

        Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
        Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_TOP, 0, 0, 0, 0, flags);

        if (!hardResetIfNeeded)
        {
            IntPtr blocker = FindCoveringExternalWindowAbove(skipUnbeatable: false);
            if (blocker != IntPtr.Zero)
            {
                EnsureTopMost(hardResetIfNeeded: true);
                IntPtr blockerAfter = FindCoveringExternalWindowAbove(skipUnbeatable: false);
                if (blockerAfter != IntPtr.Zero)
                    _unbeatableCoveringHwnds.Add(blockerAfter);
            }
        }
    }

    public void MaintainTopMost()
    {
        if (_hwnd == IntPtr.Zero || !IsVisible || _isContextMenuOpen || _isPausedForEditor)
            return;

        if (!Win32Native.IsWindowTopMost(_hwnd) ||
            FindCoveringExternalWindowAbove(skipUnbeatable: true) != IntPtr.Zero)
        {
            EnsureTopMost(hardResetIfNeeded: false);
        }
    }

    private IntPtr FindCoveringExternalWindowAbove(bool skipUnbeatable)
    {
        if (!Win32Native.GetWindowRect(_hwnd, out var btnRect) || btnRect.Width <= 0 || btnRect.Height <= 0)
            return IntPtr.Zero;

        IntPtr cur = Win32Native.GetWindow(_hwnd, Win32Native.GW_HWNDPREV);
        int steps = 0;

        while (cur != IntPtr.Zero && steps++ < 64)
        {
            IntPtr prev = Win32Native.GetWindow(cur, Win32Native.GW_HWNDPREV);

            if ((!skipUnbeatable || !_unbeatableCoveringHwnds.Contains(cur)) &&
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
                                return cur;
                        }
                    }
                }
            }

            cur = prev;
        }

        return IntPtr.Zero;
    }

    private DisplayScreenInfo? ResolveTargetMonitor()
    {
        var monitors = MonitorService.GetMonitors();
        if (monitors.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(_monitorDeviceName))
        {
            var matched = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, _monitorDeviceName, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }

        if (!string.IsNullOrWhiteSpace(_defaultMonitorDeviceName))
        {
            var fallbackMon = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, _defaultMonitorDeviceName, StringComparison.OrdinalIgnoreCase));
            if (fallbackMon != null) return fallbackMon;
        }

        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    public void ApplyPosition(bool forceTopMost)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible)
            return;

        if (!Win32Native.GetWindowRect(_hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0)
            return;

        var mon = ResolveTargetMonitor();
        if (mon == null) return;

        var bounds = mon.Bounds;
        var wa = mon.WorkingArea;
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
            // Default: bottom-most anchor of the bottom-right overlay column (directly beneath active Workspace layout pills)
            var dpi = VisualTreeHelper.GetDpi(this);
            (physX, physY) = OverlayButtonLayoutDefaults.ComputeDefaultPosition(
                wa,
                rect.Width,
                rect.Height,
                stackIndexFromBottom: 0,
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

        if (_isMainWindowOpen)
        {
            StateGlyph.Text = "▼";
            AccentStrip.Background = OpenAccentStrip;
            GripText.Foreground = OpenGripBrush;
            LabelText.Foreground = OpenLabelBrush;
            StateBadge.Background = OpenBadgeBg;
            StateBadge.BorderBrush = OpenBadgeBorder;
            StateGlyph.Foreground = OpenBadgeText;
            PillBorder.Background = activeHover ? OpenHoverBackground : OpenBackground;
            PillBorder.BorderBrush = activeHover ? OpenHoverBorder : OpenBorder;
        }
        else
        {
            StateGlyph.Text = "▲";
            AccentStrip.Background = IdleAccentStrip;
            GripText.Foreground = IdleGripBrush;
            LabelText.Foreground = IdleLabelBrush;
            StateBadge.Background = IdleBadgeBg;
            StateBadge.BorderBrush = IdleBadgeBorder;
            StateGlyph.Foreground = IdleBadgeText;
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
            var vs = Forms.SystemInformation.VirtualScreen;
            int newX = Math.Clamp(_dragStartRect.Left + dx, vs.Left, Math.Max(vs.Left, vs.Right - _dragStartRect.Width));
            int newY = Math.Clamp(_dragStartRect.Top + dy, vs.Top, Math.Max(vs.Top, vs.Bottom - _dragStartRect.Height));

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
            PillBorder.ReleaseMouseCapture();
        PillBorder.Cursor = WpfCursors.Hand;
        e.Handled = true;

        if (wasDragging)
        {
            if (_hwnd != IntPtr.Zero && Win32Native.GetWindowRect(_hwnd, out var finalRect))
            {
                int cx = finalRect.Left + finalRect.Width / 2;
                int cy = finalRect.Top + finalRect.Height / 2;
                var monitors = MonitorService.GetMonitors();
                var targetMon = monitors.FirstOrDefault(m => m.ContainsPoint(cx, cy))
                                ?? monitors.FirstOrDefault(m => m.IsPrimary)
                                ?? monitors.FirstOrDefault();

                if (targetMon != null)
                {
                    var bounds = targetMon.Bounds;
                    int clampedX = Math.Clamp(finalRect.Left, bounds.X, Math.Max(bounds.X, bounds.Right - finalRect.Width));
                    int clampedY = Math.Clamp(finalRect.Top, bounds.Y, Math.Max(bounds.Y, bounds.Bottom - finalRect.Height));
                    if (clampedX != finalRect.Left || clampedY != finalRect.Top)
                    {
                        Win32Native.SetWindowPos(_hwnd, Win32Native.HWND_TOPMOST, clampedX, clampedY, 0, 0,
                            Win32Native.SWP_NOSIZE | Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOOWNERZORDER);
                    }

                    int availW = Math.Max(1, bounds.Width - finalRect.Width);
                    int availH = Math.Max(1, bounds.Height - finalRect.Height);

                    _monitorDeviceName = targetMon.DeviceName;
                    _savedPosition = new OverlayButtonPosition
                    {
                        RelX = Math.Clamp((clampedX - bounds.X) / (double)availW, 0.0, 1.0),
                        RelY = Math.Clamp((clampedY - bounds.Y) / (double)availH, 0.0, 1.0)
                    };
                    PositionChanged?.Invoke(_monitorDeviceName, _savedPosition);
                }
            }

            if (_prevForegroundHwnd != IntPtr.Zero && Win32Native.IsWindow(_prevForegroundHwnd))
            {
                Win32Native.SetForegroundWindow(_prevForegroundHwnd);
            }
            ApplyVisualState();
        }
        else
        {
            FlashClickFeedback();
            ToggleMinimizeRequested?.Invoke();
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
            Style = (Style)FindResource("DarkAppOverlayContextMenu")
        };

        var itemStyle = (Style)FindResource("DarkAppOverlayMenuItem");
        var sepStyle = (Style)FindResource("DarkAppOverlaySeparator");

        var toggleItem = new MenuItem
        {
            Header = _isMainWindowOpen ? "▼ Minimize VibeWorkers" : "▲ Restore VibeWorkers",
            FontWeight = FontWeights.SemiBold,
            Style = itemStyle
        };
        toggleItem.Click += (_, _) =>
        {
            FlashClickFeedback();
            ToggleMinimizeRequested?.Invoke();
        };
        menu.Items.Add(toggleItem);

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
            Header = "Reset Position",
            Style = itemStyle
        };
        resetPosItem.Click += (_, _) => ResetPositionRequested?.Invoke();
        menu.Items.Add(resetPosItem);

        menu.Items.Add(new Separator { Style = sepStyle });

        var hideItem = new MenuItem
        {
            Header = "Turn Off App Overlay Button",
            Style = itemStyle
        };
        hideItem.Click += (_, _) => HideRequested?.Invoke();
        menu.Items.Add(hideItem);

        return menu;
    }

    private static bool PositionsEqual(OverlayButtonPosition? a, OverlayButtonPosition? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return Math.Abs(a.RelX - b.RelX) < 0.0005 && Math.Abs(a.RelY - b.RelY) < 0.0005;
    }
}
