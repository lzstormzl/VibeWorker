using System.ComponentModel;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using VibeWorkers.Models;
using VibeWorkers.Services;
using VibeWorkers.Views;
using Forms = System.Windows.Forms;
using WpfDataObject = System.Windows.DataObject;
using WpfPoint = System.Windows.Point;

namespace VibeWorkers;

public partial class MainWindow : Window
{
    private const string DragModuleFormat = "VibeWorkersSidebarModule";

    private readonly DataService _dataService;
    private readonly AppData _appData;
    private readonly WindowSnapService _snapService;
    private readonly MultiMonitorOverlayManager _overlayManager;
    private readonly WorkzoneOverlayButtonManager _overlayButtonManager;
    private readonly AppOverlayButtonWindow _appOverlayButton;
    private readonly Forms.NotifyIcon _trayIcon;
    private bool _isInitializingAppOverlay = true;
    private bool _isExiting;

    private WpfPoint _moduleDragStart;
    private Grid? _pendingDragModule;
    private bool _isDraggingModule;

    public MainWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.ApplyUnrealDarkTitleBar(hwnd);
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProcHook);
        };

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && LocknAppView.IsLockActive)
            {
                Hide();
                _trayIcon?.ShowBalloonTip(2000, "VibeWorkers Lock Apps", "Minimized to System Tray — lock session remains active.", Forms.ToolTipIcon.Info);
            }
            SyncAppOverlayState();
        };

        IsVisibleChanged += (_, _) => SyncAppOverlayState();

        PreviewKeyDown += (_, ke) =>
        {
            if (LocknAppView.IsLockActive && ke.Key == System.Windows.Input.Key.System && ke.SystemKey == System.Windows.Input.Key.F4)
            {
                ke.Handled = true;
                NavLocknAppBtn.IsChecked = true;
                LocknAppView.ShowExitBlockedAlert();
            }
        };

        _dataService = new DataService();
        _appData = _dataService.Load();

        _overlayManager = new MultiMonitorOverlayManager();
        _overlayButtonManager = new WorkzoneOverlayButtonManager();
        _appOverlayButton = new AppOverlayButtonWindow();
        _appOverlayButton.ToggleMinimizeRequested += ToggleMainWindowMinimizeFromOverlay;
        _appOverlayButton.PositionChanged += (monDev, pos) =>
        {
            _appData.AppOverlayButton.MonitorDeviceName = monDev;
            _appData.AppOverlayButton.Position = pos;
            WorkspaceView?.RefreshOverlayButtons();
            SaveData();
        };
        _appOverlayButton.OpacityPresetSelected += SetAppOverlayOpacity;
        _appOverlayButton.ResetPositionRequested += ResetAppOverlayPosition;
        _appOverlayButton.HideRequested += () => SetAppOverlayEnabled(false);

        _overlayButtonManager.EditorPausedChanged += paused => _appOverlayButton.SetEditorPaused(paused);

        _snapService = new WindowSnapService();
        _snapService.IsInternalOverlayHwnd = h =>
            _overlayButtonManager.IsOverlayButtonHwnd(h) ||
            (_appOverlayButton.WindowHandle != IntPtr.Zero && h == _appOverlayButton.WindowHandle);
        _snapService.OverlayStateChanged += (visible, hovered) =>
        {
            Dispatcher.Invoke(() => _overlayManager.SetOverlayState(visible, hovered));
        };
        _snapService.ZOrderEnforced += () =>
        {
            Dispatcher.Invoke(() =>
            {
                _overlayButtonManager.EnsureAllTopMost();
                _appOverlayButton.EnsureTopMost();
            });
        };
        _snapService.OverlayTopMostCheckRequested += () =>
        {
            Dispatcher.Invoke(() =>
            {
                _overlayButtonManager.MaintainTopMost();
                _appOverlayButton.MaintainTopMost();
            });
        };
        _snapService.LinkedWindowsChanged += () =>
        {
            Dispatcher.Invoke(() => WorkspaceView.RefreshOverlayButtons());
        };
        _snapService.RaiseStateChanged += () =>
        {
            Dispatcher.Invoke(() => WorkspaceView.RefreshOverlayButtons());
        };
        _snapService.StatusMessage += msg =>
        {
            Dispatcher.Invoke(() => SetStatus(msg));
        };

        MinimizeToTrayCheck.IsChecked = _appData.WorkspaceSettings.MinimizeToTray;
        InitializeAppOverlayControls();
        ApplySavedModuleOrder();

        WorkspaceView.Initialize(_appData, _snapService, _overlayManager, _overlayButtonManager, SaveData, RestoreFromTray, OnWorkspaceStateChanged);
        QuickListsView.Initialize(_appData, SaveData, SetStatus);
        LocknAppView.Initialize(
            _appData,
            SaveData,
            SetStatus,
            MinimizeToTrayFromLock,
            RestoreToLockTab,
            OnLockStateChanged);

        _trayIcon = CreateTrayIcon();
        _snapService.Start();

        Loaded += (_, _) =>
        {
            WorkspaceView.OverlayButtonsReady = true;
            WorkspaceView.RefreshOverlayButtons();
            RefreshAppOverlayButton();

            if (LocknAppView.TryResumeSavedSession(App.LaunchedAsLockRevived))
            {
                NavLocknAppBtn.IsChecked = true;
            }
        };
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == App.ShowWindowMessage)
        {
            Dispatcher.Invoke(RestoreFromTray);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void MinimizeToTrayFromLock()
    {
        Hide();
        _trayIcon.ShowBalloonTip(2000, "VibeWorkers Lock Apps", "Minimized to System Tray — lock session remains active.", Forms.ToolTipIcon.Info);
    }

    private void RestoreToLockTab()
    {
        RestoreFromTray();
        NavLocknAppBtn.IsChecked = true;
    }

    private void OnWorkspaceStateChanged(bool isActive)
    {
        if (NavWorkspaceOffBadge != null)
        {
            NavWorkspaceOffBadge.Visibility = isActive ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnLockStateChanged(bool isLocked, string listName)
    {
        NavLockActiveBadge.Visibility = isLocked ? Visibility.Visible : Visibility.Collapsed;
        _trayIcon.Text = isLocked
            ? "VibeWorkers — Lock Apps ACTIVE"
            : "VibeWorkers — Workspace Zones, Quick Lists & Lock Apps";
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var icon = new Forms.NotifyIcon
        {
            Text = "VibeWorkers — Workspace Zones & Quick Lists",
            Icon = CreateAppTrayIcon(),
            Visible = true
        };

        icon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);

        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => RebuildTrayMenu(menu);
        icon.ContextMenuStrip = menu;

        return icon;
    }

    private void RebuildTrayMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();

        var openItem = new Forms.ToolStripMenuItem("Open VibeWorkers");
        openItem.Font = new Font(openItem.Font, System.Drawing.FontStyle.Bold);
        openItem.Click += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        menu.Items.Add(openItem);

        if (LocknAppView.IsLockActive)
        {
            var lockStatusItem = new Forms.ToolStripMenuItem(LocknAppView.GetTraySummary());
            lockStatusItem.Click += (_, _) => Dispatcher.Invoke(RestoreToLockTab);
            menu.Items.Add(lockStatusItem);
        }

        bool wsActive = _appData.WorkspaceSettings.WorkspaceEnabled;

        var raiseGroupItem = new Forms.ToolStripMenuItem("▲ Bring Workspace Windows to Front")
        {
            Enabled = wsActive
        };
        raiseGroupItem.Click += (_, _) => Dispatcher.Invoke(() => _snapService.BringAllZonedWindowsToFront());
        menu.Items.Add(raiseGroupItem);

        bool activePinned = !string.IsNullOrEmpty(_appData.WorkspaceSettings.PinnedPresetId) &&
                            string.Equals(_appData.WorkspaceSettings.PinnedPresetId, _appData.WorkspaceSettings.ActivePresetId, StringComparison.OrdinalIgnoreCase);
        var pinLayoutItem = new Forms.ToolStripMenuItem("📌 Pin Active Layout on Top")
        {
            Checked = activePinned,
            Enabled = wsActive
        };
        pinLayoutItem.Click += (_, _) => Dispatcher.Invoke(() => WorkspaceView.TogglePinActiveLayout());
        menu.Items.Add(pinLayoutItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var workspaceMasterToggle = new Forms.ToolStripMenuItem("Workspace Zones Active (Master)")
        {
            Checked = wsActive,
            CheckOnClick = true
        };
        workspaceMasterToggle.Click += (_, _) => Dispatcher.Invoke(() => WorkspaceView.SetWorkspaceEnabled(workspaceMasterToggle.Checked));
        menu.Items.Add(workspaceMasterToggle);

        var snapToggle = new Forms.ToolStripMenuItem("Window Snapping Active")
        {
            Checked = _appData.WorkspaceSettings.SnapEnabled,
            CheckOnClick = true,
            Enabled = wsActive
        };
        snapToggle.Click += (_, _) => Dispatcher.Invoke(() => WorkspaceView.SetSnapEnabled(snapToggle.Checked));
        menu.Items.Add(snapToggle);

        var overlayBtnToggle = new Forms.ToolStripMenuItem("Screen Overlay Buttons")
        {
            Checked = _appData.WorkspaceSettings.ScreenOverlayButtonEnabled,
            CheckOnClick = true,
            Enabled = wsActive
        };
        overlayBtnToggle.Click += (_, _) => Dispatcher.Invoke(() => WorkspaceView.SetOverlayButtonEnabled(overlayBtnToggle.Checked));
        menu.Items.Add(overlayBtnToggle);

        var appOverlayToggle = new Forms.ToolStripMenuItem("App Floating Toggle Button")
        {
            Checked = _appData.AppOverlayButton.Enabled,
            CheckOnClick = true
        };
        appOverlayToggle.Click += (_, _) => Dispatcher.Invoke(() => SetAppOverlayEnabled(appOverlayToggle.Checked));
        menu.Items.Add(appOverlayToggle);

        var presetMenu = new Forms.ToolStripMenuItem("Switch Layout Preset");
        foreach (var preset in _appData.ZonePresets)
        {
            var pItem = new Forms.ToolStripMenuItem(preset.Name)
            {
                Checked = preset.Id == _appData.WorkspaceSettings.ActivePresetId
            };
            string presetId = preset.Id;
            pItem.Click += (_, _) => Dispatcher.Invoke(() => WorkspaceView.SelectPresetById(presetId));
            presetMenu.DropDownItems.Add(pItem);
        }
        menu.Items.Add(presetMenu);

        menu.Items.Add(new Forms.ToolStripSeparator());

        if (LocknAppView.IsLockActive)
        {
            var lockedExitItem = new Forms.ToolStripMenuItem("🔒 Exit Blocked (Lock Apps Active)") { Enabled = false };
            menu.Items.Add(lockedExitItem);
        }
        else
        {
            var exitItem = new Forms.ToolStripMenuItem("Exit");
            exitItem.Click += (_, _) => Dispatcher.Invoke(ExitApplication);
            menu.Items.Add(exitItem);
        }
    }

    private static Icon CreateAppTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app_icon.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo != null)
            {
                using var stream = streamInfo.Stream;
                return new Icon(stream, new System.Drawing.Size(32, 32));
            }
        }
        catch { }

        return SystemIcons.Application;
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32Native.AllowSetForegroundWindow(-1);
            const uint flags = Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_SHOWWINDOW | Win32Native.SWP_NOOWNERZORDER;
            Win32Native.SetWindowPos(hwnd, Win32Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
            Win32Native.SetWindowPos(hwnd, Win32Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            Win32Native.SetForegroundWindow(hwnd);
        }

        _overlayButtonManager?.EnsureAllTopMost();
        _appOverlayButton?.EnsureTopMost();
        SyncAppOverlayState();
    }

    private bool IsMainWindowVisibleAndNormal => IsVisible && WindowState != WindowState.Minimized;

    private void InitializeAppOverlayControls()
    {
        _isInitializingAppOverlay = true;
        bool on = _appData.AppOverlayButton.Enabled;
        double op = Math.Clamp(_appData.AppOverlayButton.Opacity, 0.10, 1.0);
        AppOverlayEnableCheck.IsChecked = on;
        AppOverlayOpacitySlider.Value = op;
        AppOverlayOpacityText.Text = $"{(int)Math.Round(op * 100)}%";
        AppOverlayOpacitySlider.IsEnabled = on;
        ResetAppOverlayPosBtn.IsEnabled = on;
        _isInitializingAppOverlay = false;
    }

    private void RefreshAppOverlayButton()
    {
        if (_appOverlayButton == null || _appData == null) return;
        var monitors = MonitorService.GetMonitors();
        string? defaultMon = OverlayButtonLayoutDefaults.ResolveDefaultAppOverlayMonitorDeviceName(_appData, monitors);
        _appOverlayButton.UpdateState(
            _appData.AppOverlayButton.Enabled,
            _appData.AppOverlayButton.Opacity,
            IsMainWindowVisibleAndNormal,
            _appData.AppOverlayButton.MonitorDeviceName,
            _appData.AppOverlayButton.Position,
            defaultMon);
    }

    private void SyncAppOverlayState()
    {
        _appOverlayButton?.SetMainWindowOpenState(IsMainWindowVisibleAndNormal);
    }

    private void ToggleMainWindowMinimizeFromOverlay()
    {
        if (!IsMainWindowVisibleAndNormal)
        {
            RestoreFromTray();
            SetStatus("Restored VibeWorkers");
            return;
        }

        var mainHwnd = new WindowInteropHelper(this).Handle;
        if (mainHwnd != IntPtr.Zero && IsMainWindowCoveredByAnotherApp(mainHwnd))
        {
            RestoreFromTray();
            SetStatus("Brought VibeWorkers to front");
            return;
        }

        if (LocknAppView.IsLockActive || _appData.WorkspaceSettings.MinimizeToTray)
        {
            Hide();
        }
        else
        {
            WindowState = WindowState.Minimized;
        }
        SyncAppOverlayState();
        SetStatus("Minimized VibeWorkers");
    }

    private static bool IsMainWindowCoveredByAnotherApp(IntPtr mainHwnd)
    {
        if (!Win32Native.GetWindowRect(mainHwnd, out var mainRect) || mainRect.Width <= 0 || mainRect.Height <= 0)
            return false;

        uint ownPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
        double mainArea = Math.Max(1.0, (double)mainRect.Width * mainRect.Height);

        IntPtr cur = Win32Native.GetWindow(mainHwnd, Win32Native.GW_HWNDPREV);
        int steps = 0;
        while (cur != IntPtr.Zero && steps++ < 96)
        {
            IntPtr prev = Win32Native.GetWindow(cur, Win32Native.GW_HWNDPREV);
            if (Win32Native.IsWindowVisible(cur) && !Win32Native.IsIconic(cur) && !Win32Native.IsWindowCloaked(cur))
            {
                Win32Native.GetWindowThreadProcessId(cur, out uint pid);
                if (pid != ownPid)
                {
                    int ex = Win32Native.GetWindowLong(cur, Win32Native.GWL_EXSTYLE);
                    if ((ex & (Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_TRANSPARENT)) == 0 &&
                        Win32Native.GetWindowRect(cur, out var r) && r.Width >= 120 && r.Height >= 80)
                    {
                        int iw = Math.Min(r.Right, mainRect.Right) - Math.Max(r.Left, mainRect.Left);
                        int ih = Math.Min(r.Bottom, mainRect.Bottom) - Math.Max(r.Top, mainRect.Top);
                        if (iw > 0 && ih > 0 && ((double)iw * ih) / mainArea >= 0.25)
                            return true;
                    }
                }
            }
            cur = prev;
        }

        return false;
    }

    private void SetAppOverlayEnabled(bool enabled)
    {
        if (_appData == null) return;
        _appData.AppOverlayButton.Enabled = enabled;
        _isInitializingAppOverlay = true;
        AppOverlayEnableCheck.IsChecked = enabled;
        _isInitializingAppOverlay = false;
        AppOverlayOpacitySlider.IsEnabled = enabled;
        ResetAppOverlayPosBtn.IsEnabled = enabled;
        RefreshAppOverlayButton();
        WorkspaceView?.RefreshOverlayButtons();
        SaveData();
    }

    private void SetAppOverlayOpacity(double opacity)
    {
        if (_appData == null) return;
        double clamped = Math.Clamp(opacity, 0.10, 1.0);
        _appData.AppOverlayButton.Opacity = clamped;
        _isInitializingAppOverlay = true;
        AppOverlayOpacitySlider.Value = clamped;
        _isInitializingAppOverlay = false;
        AppOverlayOpacityText.Text = $"{(int)Math.Round(clamped * 100)}%";
        _appOverlayButton?.SetBaseOpacity(clamped);
        SaveData();
    }

    private void ResetAppOverlayPosition()
    {
        if (_appData == null) return;
        _appData.AppOverlayButton.MonitorDeviceName = string.Empty;
        _appData.AppOverlayButton.Position = null;
        RefreshAppOverlayButton();
        WorkspaceView?.RefreshOverlayButtons();
        SaveData();
        SetStatus("Reset floating VibeWorkers button position");
    }

    private void AppOverlayEnable_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingAppOverlay || _appData == null) return;
        SetAppOverlayEnabled(AppOverlayEnableCheck.IsChecked == true);
    }

    private void AppOverlayOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AppOverlayOpacityText != null)
            AppOverlayOpacityText.Text = $"{(int)Math.Round(AppOverlayOpacitySlider.Value * 100)}%";
        if (_isInitializingAppOverlay || _appData == null) return;

        double val = Math.Clamp(AppOverlayOpacitySlider.Value, 0.10, 1.0);
        _appData.AppOverlayButton.Opacity = val;
        _appOverlayButton?.SetBaseOpacity(val);
        SaveData();
    }

    private void ResetAppOverlayPos_Click(object sender, RoutedEventArgs e) => ResetAppOverlayPosition();

    private void SaveData() => _dataService.Save(_appData);

    private void SetStatus(string text) => StatusText.Text = text;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (WorkspaceView == null || QuickListsView == null || LocknAppView == null) return;

        WorkspaceView.Visibility = NavWorkspaceBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        QuickListsView.Visibility = NavQuickListsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LocknAppView.Visibility = NavLocknAppBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    #region Drag-and-Drop Reordering for Sidebar Modules

    private void ApplySavedModuleOrder()
    {
        if (_appData.ModuleOrder == null || _appData.ModuleOrder.Count == 0) return;

        var rows = new Dictionary<string, UIElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorkspaceZones"] = ModuleRowWorkspace,
            ["QuickLists"] = ModuleRowQuickLists,
            ["LockApps"] = ModuleRowLockApps
        };

        var ordered = new List<UIElement>();
        foreach (string id in _appData.ModuleOrder)
        {
            if (rows.TryGetValue(id, out var el) && !ordered.Contains(el))
                ordered.Add(el);
        }
        foreach (var kv in rows)
        {
            if (!ordered.Contains(kv.Value))
                ordered.Add(kv.Value);
        }

        ModulesNavPanel.Children.Clear();
        foreach (var el in ordered)
            ModulesNavPanel.Children.Add(el);

        // Activate whichever module the user placed first in the rail
        if (ordered.Count > 0 && ordered[0] is Grid firstRow)
        {
            foreach (var child in firstRow.Children)
            {
                if (child is System.Windows.Controls.RadioButton rb)
                {
                    rb.IsChecked = true;
                    break;
                }
            }
        }
    }

    private void ModuleRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragModule = null;
        if (sender is Grid row)
        {
            _moduleDragStart = e.GetPosition(null);
            _pendingDragModule = row;
        }
    }

    private void ModuleRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragModule == null || _isDraggingModule)
            return;

        WpfPoint current = e.GetPosition(null);
        if (Math.Abs(current.Y - _moduleDragStart.Y) < 6 && Math.Abs(current.X - _moduleDragStart.X) < 6)
            return;

        var rowToDrag = _pendingDragModule;
        _pendingDragModule = null;
        _isDraggingModule = true;

        try
        {
            var dataObj = new WpfDataObject(DragModuleFormat, rowToDrag);
            DragDrop.DoDragDrop(rowToDrag, dataObj, System.Windows.DragDropEffects.Move);
        }
        finally
        {
            _isDraggingModule = false;
        }
    }

    private void ModuleRow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragModuleFormat)) return;

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is Grid targetRow)
        {
            var dragged = e.Data.GetData(DragModuleFormat) as Grid;
            if (dragged == null || ReferenceEquals(dragged, targetRow))
            {
                SetModuleDropIndicators(targetRow, false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(targetRow);
            bool before = pos.Y < targetRow.ActualHeight / 2.0;
            SetModuleDropIndicators(targetRow, before, !before);
        }
    }

    private void ModuleRow_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is Grid targetRow)
            SetModuleDropIndicators(targetRow, false, false);
    }

    private void ModuleRow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is Grid targetRow)
            SetModuleDropIndicators(targetRow, false, false);

        if (!e.Data.GetDataPresent(DragModuleFormat)) return;
        e.Handled = true;

        if (e.Data.GetData(DragModuleFormat) is not Grid sourceRow) return;
        if (sender is not Grid destRow || ReferenceEquals(sourceRow, destRow)) return;

        int oldIndex = ModulesNavPanel.Children.IndexOf(sourceRow);
        int targetIndex = ModulesNavPanel.Children.IndexOf(destRow);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(destRow);
        bool insertAfter = pos.Y >= destRow.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex) newIndex--;
        newIndex = Math.Clamp(newIndex, 0, ModulesNavPanel.Children.Count - 1);

        if (oldIndex != newIndex)
        {
            ModulesNavPanel.Children.RemoveAt(oldIndex);
            ModulesNavPanel.Children.Insert(newIndex, sourceRow);

            _appData.ModuleOrder = ModulesNavPanel.Children
                .OfType<Grid>()
                .Select(g => g.Tag as string ?? string.Empty)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();
            SaveData();
            SetStatus($"Reordered module to position {newIndex + 1}");
        }
    }

    private static void SetModuleDropIndicators(Grid row, bool showTop, bool showBottom)
    {
        foreach (var child in row.Children)
        {
            if (child is Border b)
            {
                if (b.VerticalAlignment == VerticalAlignment.Top)
                    b.Visibility = showTop ? Visibility.Visible : Visibility.Collapsed;
                else if (b.VerticalAlignment == VerticalAlignment.Bottom)
                    b.Visibility = showBottom ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    #endregion

    private void MinimizeToTray_Changed(object sender, RoutedEventArgs e)
    {
        if (_appData == null) return;
        _appData.WorkspaceSettings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        SaveData();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (LocknAppView.IsLockActive)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(2000, "VibeWorkers Lock Apps", "Running in System Tray — lock session stays active until unlocked.", Forms.ToolTipIcon.Info);
            return;
        }

        if (!_isExiting && _appData.WorkspaceSettings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(1800, "VibeWorkers", "Running in background — Workspace Zones stays active across all screens.", Forms.ToolTipIcon.Info);
            return;
        }

        CleanupAndExit();
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void ExitApplication()
    {
        if (LocknAppView.IsLockActive)
        {
            RestoreToLockTab();
            LocknAppView.ShowExitBlockedAlert();
            return;
        }

        _isExiting = true;
        CleanupAndExit();
        System.Windows.Application.Current.Shutdown();
    }

    private void CleanupAndExit()
    {
        SaveData();
        LocknAppView.ShutdownCleanup();
        _snapService.Stop();
        _snapService.Dispose();
        try { _appOverlayButton.Close(); } catch { }
        _overlayButtonManager.Dispose();
        _overlayManager.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
    }
}
