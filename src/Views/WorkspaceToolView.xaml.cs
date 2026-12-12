using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VibeWorkers.Models;
using VibeWorkers.Services;
using Forms = System.Windows.Forms;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfDataObject = System.Windows.DataObject;
using WpfPoint = System.Windows.Point;

namespace VibeWorkers.Views;

public partial class WorkspaceToolView : System.Windows.Controls.UserControl
{
    private AppData _data = null!;
    private WindowSnapService _snapService = null!;
    private MultiMonitorOverlayManager _overlayManager = null!;
    private WorkzoneOverlayButtonManager _overlayButtonManager = null!;
    private Action _saveCallback = null!;
    private Action _restoreMainWindowCallback = null!;
    private Action<bool>? _workspaceStateChangedCallback;
    private bool _overlayButtonEventsWired;
    public bool OverlayButtonsReady { get; set; }

    private const string DragPresetFormat = "VibeWorkersZonePreset";
    private const string DragZoneFormat = "VibeWorkersZoneRect";

    private List<DisplayScreenInfo> _monitors = new();
    private DisplayScreenInfo? _selectedMonitor; // null means "All Screens"
    private bool _isInitializing = true;
    private bool _suppressTemplateEvent;

    private WpfPoint _presetDragStart;
    private ZoneLayoutPreset? _pendingDragPreset;
    private bool _isDraggingPreset;

    private WpfPoint _zoneDragStart;
    private ZoneRect? _pendingDragZone;
    private bool _isDraggingZone;
    private DispatcherTimer? _previewTimer;

    public WorkspaceToolView()
    {
        InitializeComponent();
    }

    public void Initialize(
        AppData data,
        WindowSnapService snapService,
        MultiMonitorOverlayManager overlayManager,
        WorkzoneOverlayButtonManager overlayButtonManager,
        Action saveCallback,
        Action restoreMainWindowCallback,
        Action<bool>? workspaceStateChangedCallback = null)
    {
        _data = data;
        _snapService = snapService;
        _overlayManager = overlayManager;
        _overlayButtonManager = overlayButtonManager;
        _saveCallback = saveCallback;
        _restoreMainWindowCallback = restoreMainWindowCallback;
        _workspaceStateChangedCallback = workspaceStateChangedCallback;

        if (!_overlayButtonEventsWired)
        {
            _overlayButtonEventsWired = true;
            _overlayButtonManager.TogglePresetOnMonitorRequested += OnOverlayButtonToggleRequested;
            _overlayButtonManager.ButtonPositionChanged += OnOverlayButtonPositionChanged;
            _overlayButtonManager.OpacityPresetSelected += OnOverlayButtonOpacityPresetSelected;
            _overlayButtonManager.DeactivatePresetRequested += OnDeactivatePresetOverlayButton;
            _overlayButtonManager.HideAllButtonsRequested += () => SetOverlayButtonEnabled(false);
            _overlayButtonManager.OpenMainWindowRequested += () => _restoreMainWindowCallback?.Invoke();
            _overlayButtonManager.TogglePinPresetRequested += OnTogglePinPresetFromOverlay;
            _overlayButtonManager.DetectWindowsForPresetRequested += OnDetectWindowsForPresetFromOverlay;
            _overlayButtonManager.ResetButtonPositionRequested += OnResetSingleButtonOverlayPosition;
        }

        _monitors = MonitorService.GetMonitors();
        _selectedMonitor = _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();

        _isInitializing = true;
        EnableSnapCheck.IsChecked = _data.WorkspaceSettings.SnapEnabled;
        TriggerModeCombo.SelectedIndex = (int)_data.WorkspaceSettings.TriggerMode;
        OpacitySlider.Value = _data.WorkspaceSettings.OverlayOpacity;
        OpacityPercentText.Text = $"{(int)Math.Round(_data.WorkspaceSettings.OverlayOpacity * 100)}%";
        GroupRaiseCheck.IsChecked = _data.WorkspaceSettings.GroupRaiseOnFocus;
        GroupScopeCombo.SelectedIndex = (int)_data.WorkspaceSettings.GroupScope;
        GroupScopeCombo.IsEnabled = _data.WorkspaceSettings.GroupRaiseOnFocus;

        double btnOpacity = Math.Clamp(_data.WorkspaceSettings.ScreenOverlayButtonOpacity, 0.10, 1.0);
        OverlayButtonEnableCheck.IsChecked = _data.WorkspaceSettings.ScreenOverlayButtonEnabled;
        OverlayButtonOpacitySlider.Value = btnOpacity;
        OverlayButtonOpacityText.Text = $"{(int)Math.Round(btnOpacity * 100)}%";
        OverlayButtonOpacitySlider.IsEnabled = _data.WorkspaceSettings.ScreenOverlayButtonEnabled;
        ResetOverlayPosBtn.IsEnabled = _data.WorkspaceSettings.ScreenOverlayButtonEnabled;

        PresetsListBox.ItemsSource = _data.ZonePresets;
        var active = _data.ZonePresets.FirstOrDefault(p => p.Id == _data.WorkspaceSettings.ActivePresetId)
                     ?? _data.ZonePresets.FirstOrDefault();
        PresetsListBox.SelectedItem = active;
        _isInitializing = false;

        RebuildMonitorButtons();
        ApplyActivePreset();
        _snapService.DetectWindowsInZones(false);
        foreach (var p in _data.ZonePresets)
        {
            if (!ReferenceEquals(p, SelectedPreset))
                _snapService.DetectWindowsInZones(false, p.Zones);
        }
        _snapService.SyncLinkedTitles();
        _snapService.SetWorkspaceActive(_data.WorkspaceSettings.WorkspaceEnabled, announceStatus: false);
        UpdateMasterToggleUI();
        RefreshOverlayButtons();
    }

    public void SetWorkspaceEnabled(bool enabled, bool announceStatus = true)
    {
        if (_data == null) return;
        _data.WorkspaceSettings.WorkspaceEnabled = enabled;
        _snapService.SetWorkspaceActive(enabled, announceStatus);
        UpdateMasterToggleUI();
        RefreshOverlayButtons();
        _saveCallback();
    }

    private void WorkspaceMasterToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_data == null) return;
        SetWorkspaceEnabled(!_data.WorkspaceSettings.WorkspaceEnabled, announceStatus: true);
    }

    private void UpdateMasterToggleUI()
    {
        if (_data == null || WorkspaceMasterToggleBtn == null) return;
        bool active = _data.WorkspaceSettings.WorkspaceEnabled;

        if (active)
        {
            WorkspaceMasterToggleBtn.Content = "●  Workspace: ON";
            WorkspaceMasterToggleBtn.Style = (Style)FindResource("SuccessButton");
        }
        else
        {
            WorkspaceMasterToggleBtn.Content = "○  Workspace: OFF";
            WorkspaceMasterToggleBtn.Style = (Style)FindResource("SecondaryButton");
        }

        SnapCheckContainer.IsEnabled = active;
        SnapCheckContainer.Opacity = active ? 1.0 : 0.45;
        WorkspaceSubControlsPanel.IsEnabled = active;
        WorkspaceSubControlsPanel.Opacity = active ? 1.0 : 0.45;

        _workspaceStateChangedCallback?.Invoke(active);
    }

    public void SetSnapEnabled(bool enabled)
    {
        if (_data == null) return;
        _data.WorkspaceSettings.SnapEnabled = enabled;
        _isInitializing = true;
        EnableSnapCheck.IsChecked = enabled;
        _isInitializing = false;
        ApplyActivePreset();
    }

    public void SetOverlayButtonEnabled(bool enabled)
    {
        if (_data == null) return;
        _data.WorkspaceSettings.ScreenOverlayButtonEnabled = enabled;
        _isInitializing = true;
        OverlayButtonEnableCheck.IsChecked = enabled;
        _isInitializing = false;
        OverlayButtonOpacitySlider.IsEnabled = enabled;
        ResetOverlayPosBtn.IsEnabled = enabled;
        RefreshOverlayButtons();
        _saveCallback();
    }

    public void RefreshOverlayButtons()
    {
        if (!OverlayButtonsReady || _data == null || _overlayButtonManager == null || _snapService == null)
            return;

        bool workspaceActive = _data.WorkspaceSettings.WorkspaceEnabled;

        // Enforce rule: any layout with 0 linked windows cannot keep its overlay button active (while Workspace is ON)
        if (workspaceActive)
        {
            bool deactivatedAny = false;
            foreach (var p in _data.ZonePresets)
            {
                if (p.ShowOverlayButton && !p.HasLinkedWindows)
                {
                    p.ShowOverlayButton = false;
                    deactivatedAny = true;
                }
            }
            if (deactivatedAny)
            {
                _saveCallback();
            }
        }

        _overlayButtonManager.UpdateState(
            workspaceActive && _data.WorkspaceSettings.ScreenOverlayButtonEnabled,
            _data.WorkspaceSettings.ScreenOverlayButtonOpacity,
            SelectedPreset?.Id,
            _data.ZonePresets,
            _data.WorkspaceSettings.ScreenOverlayButtonPositions,
            _snapService.GetLinkedWindowCountForPresetOnMonitor,
            _snapService.IsPresetRaisedOnMonitor,
            (monDev, mons) => OverlayButtonLayoutDefaults.IsAppOverlayReservingBottomSlotOnMonitor(_data, monDev, mons));
    }

    public ZoneLayoutPreset? SelectedPreset => PresetsListBox.SelectedItem as ZoneLayoutPreset;

    private DisplayScreenInfo EffectiveTargetMonitor =>
        _selectedMonitor ?? _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors[0];

    public void SelectPresetById(string id)
    {
        var found = _data.ZonePresets.FirstOrDefault(p => p.Id == id);
        if (found != null)
        {
            PresetsListBox.SelectedItem = found;
        }
    }

    #region Drag-and-Drop Reordering for Saved Layouts & Zones

    private void PresetRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragPreset = null;
        if (IsInsideNamedElement(e.OriginalSource as DependencyObject, "PresetActionsPanel"))
            return;

        if (sender is FrameworkElement fe && fe.DataContext is ZoneLayoutPreset preset)
        {
            _presetDragStart = e.GetPosition(null);
            _pendingDragPreset = preset;
        }
    }

    private void PresetRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragPreset == null || _isDraggingPreset)
            return;

        WpfPoint current = e.GetPosition(null);
        if (Math.Abs(current.Y - _presetDragStart.Y) < 6 && Math.Abs(current.X - _presetDragStart.X) < 6)
            return;

        var presetToDrag = _pendingDragPreset;
        _pendingDragPreset = null;
        _isDraggingPreset = true;

        try
        {
            if (sender is DependencyObject dragSource)
            {
                var dataObj = new WpfDataObject(DragPresetFormat, presetToDrag);
                DragDrop.DoDragDrop(dragSource, dataObj, System.Windows.DragDropEffects.Move);
            }
        }
        finally
        {
            _isDraggingPreset = false;
        }
    }

    private void PresetRow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragPresetFormat))
            return;

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is FrameworkElement container && container.DataContext is ZoneLayoutPreset targetPreset)
        {
            var dragged = e.Data.GetData(DragPresetFormat) as ZoneLayoutPreset;
            if (dragged == null || ReferenceEquals(dragged, targetPreset))
            {
                SetRowDropIndicators(container, "PresetDropIndicatorTop", "PresetDropIndicatorBottom", false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(container);
            bool before = pos.Y < container.ActualHeight / 2.0;
            SetRowDropIndicators(container, "PresetDropIndicatorTop", "PresetDropIndicatorBottom", before, !before);
        }
    }

    private void PresetRow_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "PresetDropIndicatorTop", "PresetDropIndicatorBottom", false, false);
    }

    private void PresetRow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "PresetDropIndicatorTop", "PresetDropIndicatorBottom", false, false);

        if (!e.Data.GetDataPresent(DragPresetFormat))
            return;

        e.Handled = true;

        if (e.Data.GetData(DragPresetFormat) is not ZoneLayoutPreset sourcePreset) return;
        if (sender is not FrameworkElement targetFe || targetFe.DataContext is not ZoneLayoutPreset targetPreset) return;
        if (ReferenceEquals(sourcePreset, targetPreset)) return;

        int oldIndex = _data.ZonePresets.IndexOf(sourcePreset);
        int targetIndex = _data.ZonePresets.IndexOf(targetPreset);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(targetFe);
        bool insertAfter = pos.Y >= targetFe.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, _data.ZonePresets.Count - 1);
        if (oldIndex != newIndex)
        {
            _data.ZonePresets.Move(oldIndex, newIndex);
            PresetsListBox.SelectedItem = sourcePreset;
            RefreshOverlayButtons();
            _saveCallback();
        }
    }

    private void ZoneRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragZone = null;
        if (IsInsideNamedElement(e.OriginalSource as DependencyObject, "ZoneActionsPanel"))
            return;

        if (sender is FrameworkElement fe && fe.DataContext is ZoneRect zone)
        {
            _zoneDragStart = e.GetPosition(null);
            _pendingDragZone = zone;
        }
    }

    private void ZoneRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragZone == null || _isDraggingZone)
            return;

        WpfPoint current = e.GetPosition(null);
        if (Math.Abs(current.Y - _zoneDragStart.Y) < 6 && Math.Abs(current.X - _zoneDragStart.X) < 6)
            return;

        var zoneToDrag = _pendingDragZone;
        _pendingDragZone = null;
        _isDraggingZone = true;

        try
        {
            if (sender is DependencyObject dragSource)
            {
                var dataObj = new WpfDataObject(DragZoneFormat, zoneToDrag);
                DragDrop.DoDragDrop(dragSource, dataObj, System.Windows.DragDropEffects.Move);
            }
        }
        finally
        {
            _isDraggingZone = false;
        }
    }

    private void ZoneRow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragZoneFormat))
            return;

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is FrameworkElement container && container.DataContext is ZoneRect targetZone)
        {
            var dragged = e.Data.GetData(DragZoneFormat) as ZoneRect;
            if (dragged == null || ReferenceEquals(dragged, targetZone))
            {
                SetRowDropIndicators(container, "ZoneDropIndicatorTop", "ZoneDropIndicatorBottom", false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(container);
            bool before = pos.Y < container.ActualHeight / 2.0;
            SetRowDropIndicators(container, "ZoneDropIndicatorTop", "ZoneDropIndicatorBottom", before, !before);
        }
    }

    private void ZoneRow_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "ZoneDropIndicatorTop", "ZoneDropIndicatorBottom", false, false);
    }

    private void ZoneRow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "ZoneDropIndicatorTop", "ZoneDropIndicatorBottom", false, false);

        if (!e.Data.GetDataPresent(DragZoneFormat))
            return;

        e.Handled = true;

        var preset = SelectedPreset;
        if (preset == null) return;

        if (e.Data.GetData(DragZoneFormat) is not ZoneRect sourceZone) return;
        if (sender is not FrameworkElement targetFe || targetFe.DataContext is not ZoneRect targetZone) return;
        if (ReferenceEquals(sourceZone, targetZone)) return;

        int oldIndex = preset.Zones.IndexOf(sourceZone);
        int targetIndex = preset.Zones.IndexOf(targetZone);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(targetFe);
        bool insertAfter = pos.Y >= targetFe.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, preset.Zones.Count - 1);
        if (oldIndex != newIndex)
        {
            preset.Zones.Move(oldIndex, newIndex);
            RefreshZoneList();
            RenderMiniPreview();
            _saveCallback();
        }
    }

    private static void SetRowDropIndicators(FrameworkElement container, string topName, string bottomName, bool showTop, bool showBottom)
    {
        if (container is Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is Border b)
                {
                    if (b.Name == topName) b.Visibility = showTop ? Visibility.Visible : Visibility.Collapsed;
                    else if (b.Name == bottomName) b.Visibility = showBottom ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }
    }

    private static bool IsInsideNamedElement(DependencyObject? d, string targetName)
    {
        while (d != null)
        {
            if (d is FrameworkElement fe && fe.Name == targetName)
                return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    #endregion

    private void RebuildMonitorButtons()
    {
        MonitorButtonsPanel.Children.Clear();
        var preset = SelectedPreset;

        foreach (var mon in _monitors)
        {
            bool isSelected = _selectedMonitor != null &&
                              string.Equals(_selectedMonitor.DeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase);

            int zoneCount = preset == null
                ? 0
                : preset.Zones.Count(z =>
                {
                    var target = MonitorService.FindMonitorForZone(z, _monitors);
                    return target != null && string.Equals(target.DeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase);
                });

            var btn = new System.Windows.Controls.Button
            {
                Content = $"{mon.ShortLabel} ({zoneCount})",
                Style = (Style)FindResource(isSelected ? "PrimaryButton" : "SecondaryButton"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 2, 6, 2),
                FontSize = 11.5,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                ToolTip = $"Click to select {mon.FullLabel}"
            };
            var captured = mon;
            btn.Click += (_, _) => SelectMonitor(captured);
            MonitorButtonsPanel.Children.Add(btn);
        }

        // "All Screens" filter button when multiple displays exist
        if (_monitors.Count > 1)
        {
            bool allSel = _selectedMonitor == null;
            var allBtn = new System.Windows.Controls.Button
            {
                Content = $"All ({_monitors.Count})",
                Style = (Style)FindResource(allSel ? "PrimaryButton" : "SecondaryButton"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 2, 6, 2),
                FontSize = 11.5,
                FontWeight = allSel ? FontWeights.SemiBold : FontWeights.Normal
            };
            allBtn.Click += (_, _) => SelectMonitor(null);
            MonitorButtonsPanel.Children.Add(allBtn);
        }

        var refreshBtn = new System.Windows.Controls.Button
        {
            Content = "↻",
            ToolTip = "Refresh connected displays",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 2, 0, 2),
            FontSize = 11.5
        };
        refreshBtn.Click += RefreshMonitors_Click;
        MonitorButtonsPanel.Children.Add(refreshBtn);

        EditOnScreenBtn.Content = _selectedMonitor != null
            ? $"✎  Edit Zones on Screen {_selectedMonitor.DisplayNumber}"
            : $"✎  Edit Zones on Screen {EffectiveTargetMonitor.DisplayNumber}";

        SwapScreensBtn.IsEnabled = _monitors.Count >= 2;
    }

    private void SelectMonitor(DisplayScreenInfo? monitor)
    {
        _selectedMonitor = monitor;
        RebuildMonitorButtons();
        RefreshZoneList();
        RenderMiniPreview();
    }

    private void RefreshMonitors_Click(object sender, RoutedEventArgs e)
    {
        string? prevDevice = _selectedMonitor?.DeviceName;
        _monitors = MonitorService.GetMonitors();
        _overlayManager.RebuildMonitors();
        _overlayButtonManager.RebuildMonitors();

        _selectedMonitor = prevDevice != null
            ? _monitors.FirstOrDefault(m => string.Equals(m.DeviceName, prevDevice, StringComparison.OrdinalIgnoreCase))
              ?? _monitors.FirstOrDefault(m => m.IsPrimary)
            : null;

        RebuildMonitorButtons();
        ApplyActivePreset();
    }

    private void SwapScreens_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null || _monitors.Count < 2)
        {
            System.Windows.MessageBox.Show("You need at least 2 connected displays to swap screens.", "VibeWorkers", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SwapScreensDialog(preset.Name, _monitors, preset.Zones, _selectedMonitor)
        {
            Owner = Window.GetWindow(this)
        };

        if (dlg.ShowDialog() == true && dlg.SelectedScreenA != null && dlg.SelectedScreenB != null)
        {
            int count = MonitorService.SwapZonesBetweenMonitors(
                preset.Zones,
                dlg.SelectedScreenA,
                dlg.SelectedScreenB,
                _monitors,
                dlg.ScaleProportionally);

            if (count == 0)
            {
                System.Windows.MessageBox.Show(
                    $"Neither Screen {dlg.SelectedScreenA.DisplayNumber} nor Screen {dlg.SelectedScreenB.DisplayNumber} has any zones in \"{preset.Name}\".",
                    "Swap Screens",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            // Switch selection to destination screen so user sees the swapped zones immediately
            _selectedMonitor = dlg.SelectedScreenB;
            ApplyActivePreset();

            if (dlg.MoveLinkedWindows)
            {
                _snapService.ResnapLinkedWindows(preset.Zones);
            }
        }
    }

    private void RefreshZoneList()
    {
        var preset = SelectedPreset;
        if (preset == null)
        {
            ZonesListBox.ItemsSource = null;
            return;
        }

        if (_selectedMonitor == null)
        {
            ZoneListHeaderText.Text = $"ALL ZONES ({preset.Zones.Count})";
            ZonesListBox.ItemsSource = preset.Zones;
        }
        else
        {
            var filtered = preset.Zones
                .Where(z =>
                {
                    var m = MonitorService.FindMonitorForZone(z, _monitors);
                    return m != null && string.Equals(m.DeviceName, _selectedMonitor.DeviceName, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

            ZoneListHeaderText.Text = $"ZONES ON SCREEN {_selectedMonitor.DisplayNumber}  ({filtered.Count})  —  {_selectedMonitor.ResolutionLabel}";
            ZonesListBox.ItemsSource = filtered;
        }
    }

    private void ApplyActivePreset()
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        _data.WorkspaceSettings.ActivePresetId = preset.Id;

        _snapService.IsEnabled = _data.WorkspaceSettings.SnapEnabled;
        _snapService.TriggerMode = _data.WorkspaceSettings.TriggerMode;
        _snapService.GroupRaiseOnFocus = _data.WorkspaceSettings.GroupRaiseOnFocus;
        _snapService.GroupScope = _data.WorkspaceSettings.GroupScope;
        _snapService.AllPresets = _data.ZonePresets;
        _snapService.ActivePresetId = preset.Id;
        _snapService.PinnedPresetId = _data.WorkspaceSettings.PinnedPresetId;
        _snapService.ActiveZones = preset.Zones;
        _snapService.SyncLinkedTitles();
        _snapService.ReconcilePinnedWindows();

        UpdatePinUIState();

        _overlayManager.UpdateZones(preset.Zones, _data.WorkspaceSettings.OverlayOpacity);
        _snapService.RefreshOverlayVisibility();
        RefreshOverlayButtons();

        RebuildMonitorButtons();
        RefreshZoneList();
        RenderMiniPreview();
        _saveCallback();
    }

    private void RenderMiniPreview()
    {
        PreviewCanvas.Children.Clear();
        var preset = SelectedPreset;
        if (preset == null) return;

        var vs = Forms.SystemInformation.VirtualScreen;
        ScreenInfoText.Text = $"{_monitors.Count} Screen{(_monitors.Count > 1 ? "s" : "")}  •  Virtual {vs.Width} × {vs.Height}";

        double cw = PreviewCanvas.ActualWidth;
        double ch = PreviewCanvas.ActualHeight;
        if (cw < 20 || ch < 20 || vs.Width <= 0 || vs.Height <= 0) return;

        double pad = 12;
        double scale = Math.Min((cw - pad * 2) / vs.Width, (ch - pad * 2) / vs.Height);
        double offsetX = (cw - vs.Width * scale) / 2.0;
        double offsetY = (ch - vs.Height * scale) / 2.0;

        // Draw interactive monitor rectangles
        foreach (var mon in _monitors)
        {
            bool isSelected = _selectedMonitor != null &&
                              string.Equals(_selectedMonitor.DeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase);

            var mGrid = new Grid();
            mGrid.Children.Add(new TextBlock
            {
                Text = $"{mon.ShortLabel}  ({mon.ResolutionLabel})",
                Foreground = isSelected
                    ? new SolidColorBrush(WpfColor.FromRgb(116, 229, 238))
                    : new SolidColorBrush(WpfColor.FromRgb(120, 120, 120)),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(5, 3, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false
            });

            var mRect = new Border
            {
                Width = mon.Bounds.Width * scale,
                Height = mon.Bounds.Height * scale,
                Background = isSelected
                    ? new SolidColorBrush(WpfColor.FromRgb(18, 34, 38))
                    : new SolidColorBrush(WpfColor.FromRgb(22, 22, 22)),
                BorderBrush = isSelected
                    ? new SolidColorBrush(WpfColor.FromRgb(72, 212, 223))
                    : new SolidColorBrush(WpfColor.FromRgb(64, 64, 64)),
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                CornerRadius = new CornerRadius(2),
                Cursor = WpfCursors.Hand,
                Child = mGrid
            };

            var capturedMon = mon;
            mRect.MouseLeftButtonDown += (_, args) =>
            {
                SelectMonitor(capturedMon);
                if (args.ClickCount == 2)
                {
                    OpenEditorForMonitor(capturedMon);
                }
                args.Handled = true;
            };

            Canvas.SetLeft(mRect, offsetX + (mon.Bounds.X - vs.X) * scale);
            Canvas.SetTop(mRect, offsetY + (mon.Bounds.Y - vs.Y) * scale);
            PreviewCanvas.Children.Add(mRect);
        }

        // Draw zones on top of monitors
        foreach (var zone in preset.Zones)
        {
            var zoneMon = MonitorService.FindMonitorForZone(zone, _monitors);
            bool belongsToSelected = _selectedMonitor == null ||
                                     (zoneMon != null && string.Equals(zoneMon.DeviceName, _selectedMonitor.DeviceName, StringComparison.OrdinalIgnoreCase));

            var zBorder = new Border
            {
                Width = Math.Max(10, zone.Width * scale),
                Height = Math.Max(10, zone.Height * scale),
                Background = belongsToSelected
                    ? new SolidColorBrush(WpfColor.FromArgb(145, 34, 158, 170))
                    : new SolidColorBrush(WpfColor.FromArgb(110, 72, 75, 82)),
                BorderBrush = belongsToSelected
                    ? new SolidColorBrush(WpfColor.FromRgb(72, 212, 223))
                    : new SolidColorBrush(WpfColor.FromRgb(115, 118, 125)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = zone.IsPinned ? $"📌 {zone.Name}" : zone.Name,
                    Foreground = belongsToSelected
                        ? System.Windows.Media.Brushes.White
                        : new SolidColorBrush(WpfColor.FromRgb(170, 170, 170)),
                    FontSize = 9.5,
                    FontWeight = FontWeights.Medium,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(2)
                }
            };
            Canvas.SetLeft(zBorder, offsetX + (zone.X - vs.X) * scale);
            Canvas.SetTop(zBorder, offsetY + (zone.Y - vs.Y) * scale);
            PreviewCanvas.Children.Add(zBorder);
        }
    }

    private void PreviewCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderMiniPreview();

    public void TogglePinActiveLayout()
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        bool alreadyPinned = string.Equals(_data.WorkspaceSettings.PinnedPresetId, preset.Id, StringComparison.OrdinalIgnoreCase)
                             && preset.Zones.Any(z => z.IsPinned);

        if (alreadyPinned)
        {
            foreach (var z in preset.Zones)
                z.IsPinned = false;
            _data.WorkspaceSettings.PinnedPresetId = null;
        }
        else
        {
            // Exclusive single shared pin: unpin every other layout first
            ClearPinsOnOtherLayouts(preset.Id);
            foreach (var z in preset.Zones)
                z.IsPinned = true;
            _data.WorkspaceSettings.PinnedPresetId = preset.Id;
            _snapService.DetectWindowsInZones(false, preset.Zones);
        }

        _snapService.AllPresets = _data.ZonePresets;
        _snapService.PinnedPresetId = _data.WorkspaceSettings.PinnedPresetId;
        _snapService.ReconcilePinnedWindows(announceStatus: true);
        UpdatePinUIState();
        RefreshOverlayButtons();
        RenderMiniPreview();
        _saveCallback();
    }

    private void TogglePinLayout_Click(object sender, RoutedEventArgs e) => TogglePinActiveLayout();

    private void ToggleZonePin_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        if (sender is FrameworkElement fe && fe.Tag is ZoneRect zone)
        {
            bool nextPinned = !zone.IsPinned;

            if (nextPinned)
            {
                // Pinning ANY zone immediately transfers the single global pin to THIS layout
                // and unpins all zones in every other layout!
                ClearPinsOnOtherLayouts(preset.Id);
                zone.IsPinned = true;
                _data.WorkspaceSettings.PinnedPresetId = preset.Id;
                _snapService.DetectWindowsInZones(false, preset.Zones);
            }
            else
            {
                zone.IsPinned = false;
                // If no pinned zones remain in this layout, clear the global layout pin
                if (!preset.Zones.Any(z => z.IsPinned) &&
                    string.Equals(_data.WorkspaceSettings.PinnedPresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _data.WorkspaceSettings.PinnedPresetId = null;
                }
            }

            _snapService.AllPresets = _data.ZonePresets;
            _snapService.PinnedPresetId = _data.WorkspaceSettings.PinnedPresetId;
            _snapService.ReconcilePinnedWindows(announceStatus: true);
            UpdatePinUIState();
            RefreshOverlayButtons();
            RenderMiniPreview();
            _saveCallback();
        }
    }

    private void ClearPinsOnOtherLayouts(string keepPresetId)
    {
        foreach (var p in _data.ZonePresets)
        {
            if (string.Equals(p.Id, keepPresetId, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var z in p.Zones)
                z.IsPinned = false;
        }
    }

    private void UpdatePinUIState()
    {
        string? pinnedId = _data.WorkspaceSettings.PinnedPresetId;
        ZoneLayoutPreset? pinnedPreset = null;

        foreach (var p in _data.ZonePresets)
        {
            bool isPinned = !string.IsNullOrEmpty(pinnedId) &&
                            string.Equals(p.Id, pinnedId, StringComparison.OrdinalIgnoreCase) &&
                            p.Zones.Any(z => z.IsPinned);
            p.IsPinnedLayout = isPinned;
            if (isPinned) pinnedPreset = p;
        }

        if (pinnedPreset == null)
            _data.WorkspaceSettings.PinnedPresetId = null;

        var selected = SelectedPreset;
        bool isSelectedPinned = selected != null && selected.IsPinnedLayout;

        if (isSelectedPinned)
        {
            int count = selected!.Zones.Count(z => z.IsPinned);
            PinLayoutBtn.Content = $"📌 Unpin Layout ({count})";
            PinLayoutBtn.Style = (Style)FindResource("PrimaryButton");
            PinLayoutBtn.ToolTip = $"This layout has {count} pinned zone(s) Always-on-Top. Click to unpin all.";
        }
        else if (pinnedPreset != null)
        {
            PinLayoutBtn.Content = "📌 Pin All Zones";
            PinLayoutBtn.Style = (Style)FindResource("SecondaryButton");
            PinLayoutBtn.ToolTip = $"Currently pinned: \"{pinnedPreset.Name}\". Clicking pins this layout instead and unpins \"{pinnedPreset.Name}\".";
        }
        else
        {
            PinLayoutBtn.Content = "📌 Pin All Zones";
            PinLayoutBtn.Style = (Style)FindResource("SecondaryButton");
            PinLayoutBtn.ToolTip = "Pin all zones in this layout Always-on-Top (or click Pin on any single zone below).";
        }
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _data.WorkspaceSettings.SnapEnabled = EnableSnapCheck.IsChecked == true;
        ApplyActivePreset();
    }

    private void GroupSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool on = GroupRaiseCheck.IsChecked == true;
        _data.WorkspaceSettings.GroupRaiseOnFocus = on;
        GroupScopeCombo.IsEnabled = on;
        ApplyActivePreset();
    }

    private void GroupScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || GroupScopeCombo.SelectedIndex < 0) return;
        _data.WorkspaceSettings.GroupScope = (GroupRaiseScope)GroupScopeCombo.SelectedIndex;
        ApplyActivePreset();
    }

    private void BringGroupToFront_Click(object sender, RoutedEventArgs e)
    {
        string? monFilter = _data.WorkspaceSettings.GroupScope == GroupRaiseScope.SameScreenOnly
            ? _selectedMonitor?.DeviceName
            : null;
        _snapService.BringAllZonedWindowsToFront(monFilter);
    }

    private void DetectOpenWindows_Click(object sender, RoutedEventArgs e)
    {
        _snapService.DetectWindowsInZones(true);
    }

    private void UnlinkZone_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is ZoneRect zone)
        {
            _snapService.UnlinkZone(zone.Id);
        }
    }

    private void TriggerModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || TriggerModeCombo.SelectedIndex < 0) return;
        _data.WorkspaceSettings.TriggerMode = (SnapTriggerMode)TriggerModeCombo.SelectedIndex;
        ApplyActivePreset();
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityPercentText != null)
            OpacityPercentText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
        if (_isInitializing) return;
        _data.WorkspaceSettings.OverlayOpacity = OpacitySlider.Value;
        if (SelectedPreset != null)
        {
            _overlayManager.UpdateZones(SelectedPreset.Zones, _data.WorkspaceSettings.OverlayOpacity);
        }
        _saveCallback();
    }

    private void OverlayButtonSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool on = OverlayButtonEnableCheck.IsChecked == true;
        _data.WorkspaceSettings.ScreenOverlayButtonEnabled = on;
        OverlayButtonOpacitySlider.IsEnabled = on;
        ResetOverlayPosBtn.IsEnabled = on;
        RefreshOverlayButtons();
        _saveCallback();
    }

    private void OverlayButtonOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OverlayButtonOpacityText != null)
            OverlayButtonOpacityText.Text = $"{(int)Math.Round(OverlayButtonOpacitySlider.Value * 100)}%";
        if (_isInitializing) return;

        double val = Math.Clamp(OverlayButtonOpacitySlider.Value, 0.10, 1.0);
        _data.WorkspaceSettings.ScreenOverlayButtonOpacity = val;
        _overlayButtonManager?.SetOpacity(val);
        _saveCallback();
    }

    private void ResetOverlayButtonPositions_Click(object sender, RoutedEventArgs e)
    {
        _data.WorkspaceSettings.ScreenOverlayButtonPositions.Clear();
        RefreshOverlayButtons();
        _saveCallback();
    }

    private void TogglePresetOverlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is ZoneLayoutPreset preset)
        {
            if (!preset.ShowOverlayButton)
            {
                // Cannot activate overlay button for a layout that isn't linked to any open window
                if (!preset.HasLinkedWindows)
                {
                    _snapService.DetectWindowsInZones(false, preset.Zones);
                }

                if (!preset.HasLinkedWindows)
                {
                    preset.ShowOverlayButton = false;
                    return;
                }
            }

            preset.ShowOverlayButton = !preset.ShowOverlayButton;

            // If user activates a layout's button while master toggle is off, turn master toggle on too
            if (preset.ShowOverlayButton && !_data.WorkspaceSettings.ScreenOverlayButtonEnabled)
            {
                _data.WorkspaceSettings.ScreenOverlayButtonEnabled = true;
                _isInitializing = true;
                OverlayButtonEnableCheck.IsChecked = true;
                _isInitializing = false;
                OverlayButtonOpacitySlider.IsEnabled = true;
                ResetOverlayPosBtn.IsEnabled = true;
            }

            RefreshOverlayButtons();
            _saveCallback();
        }
    }

    private void OnOverlayButtonToggleRequested(string presetId, string monitorDeviceName)
    {
        var preset = _data.ZonePresets.FirstOrDefault(p =>
            string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset == null) return;

        if (_snapService.IsPresetRaisedOnMonitor(preset.Id, monitorDeviceName))
        {
            _snapService.SendPresetWindowsToBack(preset, monitorDeviceName);
            _overlayButtonManager.EnsureAllTopMost();
            RefreshOverlayButtons();
            return;
        }

        // Switch active layout in VibeWorkers to this layout so snapping & Alt+Tab follow the switched layout
        if (!string.Equals(SelectedPreset?.Id, preset.Id, StringComparison.OrdinalIgnoreCase))
        {
            PresetsListBox.SelectedItem = preset;
        }

        int raised = _snapService.BringPresetWindowsToFront(preset, monitorDeviceName);
        if (raised == 0)
        {
            if (preset.Zones.Count > 0)
            {
                StartOverlayPreview(preset.Zones, monitorDeviceName, TimeSpan.FromSeconds(2.0));
            }
        }
        else
        {
            _overlayButtonManager.EnsureAllTopMost();
        }
        RefreshOverlayButtons();
    }

    private void OnOverlayButtonPositionChanged(string presetId, string monitorDeviceName, OverlayButtonPosition pos)
    {
        string key = WorkzoneOverlayButtonManager.MakePositionKey(presetId, monitorDeviceName);
        _data.WorkspaceSettings.ScreenOverlayButtonPositions[key] = pos;
        _saveCallback();
    }

    private void OnOverlayButtonOpacityPresetSelected(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.10, 1.0);
        _data.WorkspaceSettings.ScreenOverlayButtonOpacity = clamped;
        _isInitializing = true;
        OverlayButtonOpacitySlider.Value = clamped;
        _isInitializing = false;
        OverlayButtonOpacityText.Text = $"{(int)Math.Round(clamped * 100)}%";
        _overlayButtonManager.SetOpacity(clamped);
        _saveCallback();
    }

    private void OnDeactivatePresetOverlayButton(string presetId)
    {
        var preset = _data.ZonePresets.FirstOrDefault(p =>
            string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset == null) return;

        preset.ShowOverlayButton = false;
        RefreshOverlayButtons();
        _saveCallback();
    }

    private void OnTogglePinPresetFromOverlay(string presetId)
    {
        SelectPresetById(presetId);
        TogglePinActiveLayout();
    }

    private void OnDetectWindowsForPresetFromOverlay(string presetId)
    {
        var preset = _data.ZonePresets.FirstOrDefault(p =>
            string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset == null) return;

        _snapService.DetectWindowsInZones(true, preset.Zones);
        RefreshOverlayButtons();
    }

    private void OnResetSingleButtonOverlayPosition(string presetId, string monitorDeviceName)
    {
        string key = WorkzoneOverlayButtonManager.MakePositionKey(presetId, monitorDeviceName);
        _data.WorkspaceSettings.ScreenOverlayButtonPositions.Remove(key);
        _data.WorkspaceSettings.ScreenOverlayButtonPositions.Remove(monitorDeviceName);
        RefreshOverlayButtons();
        _saveCallback();
    }

    private void PresetsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        ApplyActivePreset();
    }

    private void QuickTemplateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTemplateEvent || _isInitializing || QuickTemplateCombo.SelectedIndex <= 0) return;
        var preset = SelectedPreset;
        if (preset == null) return;

        var target = EffectiveTargetMonitor;
        var toRemove = preset.Zones
            .Where(z =>
            {
                var m = MonitorService.FindMonitorForZone(z, _monitors);
                return m != null && string.Equals(m.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        foreach (var z in toRemove)
            preset.Zones.Remove(z);

        foreach (var z in MonitorService.CreateTemplateForMonitor(QuickTemplateCombo.SelectedIndex, target))
            preset.Zones.Add(z);

        ApplyActivePreset();

        _suppressTemplateEvent = true;
        QuickTemplateCombo.SelectedIndex = 0;
        _suppressTemplateEvent = false;
    }

    private void EditZonesOnScreen_Click(object sender, RoutedEventArgs e)
    {
        OpenEditorForMonitor(EffectiveTargetMonitor);
    }

    private void OpenEditorForMonitor(DisplayScreenInfo monitor)
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        _snapService.SetEditorPaused(true);
        _overlayButtonManager.SetEditorPaused(true);
        _overlayManager.SetOverlayState(false, null);

        var mainWin = Window.GetWindow(this);
        bool wasVisible = mainWin?.IsVisible == true;
        if (mainWin != null) mainWin.Hide();

        try
        {
            var editor = new ZoneEditorWindow(preset.Name, preset.Zones, monitor);
            if (editor.ShowDialog() == true)
            {
                preset.Zones.Clear();
                foreach (var z in editor.ResultZones)
                    preset.Zones.Add(z);

                if (preset.Zones.Any(z => z.IsPinned))
                {
                    ClearPinsOnOtherLayouts(preset.Id);
                    _data.WorkspaceSettings.PinnedPresetId = preset.Id;
                }
                else if (string.Equals(_data.WorkspaceSettings.PinnedPresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _data.WorkspaceSettings.PinnedPresetId = null;
                }

                ApplyActivePreset();
            }
        }
        finally
        {
            if (mainWin != null && wasVisible)
            {
                mainWin.Show();
                mainWin.Activate();
            }
            _snapService.SetEditorPaused(false);
            _overlayButtonManager.SetEditorPaused(false);
            _snapService.RefreshOverlayVisibility();
            RefreshOverlayButtons();
        }
    }

    private void NewPreset_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InputDialog("New Layout Preset", "Preset name:", $"Layout {_data.ZonePresets.Count + 1}")
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true)
        {
            var preset = new ZoneLayoutPreset { Name = dlg.Value };
            _data.ZonePresets.Add(preset);
            PresetsListBox.SelectedItem = preset;
            ApplyActivePreset();
        }
    }

    private void RenamePreset_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        var dlg = new InputDialog("Rename Layout Preset", "New name:", preset.Name)
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true)
        {
            preset.Name = dlg.Value;
            RefreshOverlayButtons();
            _saveCallback();
        }
    }

    private void DuplicatePreset_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        var copy = preset.Clone();
        _data.ZonePresets.Add(copy);
        PresetsListBox.SelectedItem = copy;
        ApplyActivePreset();
    }

    private void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null) return;
        if (_data.ZonePresets.Count <= 1)
        {
            System.Windows.MessageBox.Show("You must keep at least one layout preset.", "VibeWorkers", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (System.Windows.MessageBox.Show($"Delete preset \"{preset.Name}\"?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            if (string.Equals(_data.WorkspaceSettings.PinnedPresetId, preset.Id, StringComparison.OrdinalIgnoreCase))
            {
                _data.WorkspaceSettings.PinnedPresetId = null;
            }
            string posPrefix = preset.Id + "|";
            var obsoletePosKeys = _data.WorkspaceSettings.ScreenOverlayButtonPositions.Keys
                .Where(k => k.StartsWith(posPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var k in obsoletePosKeys)
                _data.WorkspaceSettings.ScreenOverlayButtonPositions.Remove(k);

            _data.ZonePresets.Remove(preset);
            PresetsListBox.SelectedItem = _data.ZonePresets[0];
            ApplyActivePreset();
        }
    }

    private void QuickAddZone_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        var target = EffectiveTargetMonitor;
        var wa = target.WorkingArea;
        int onScreenCount = preset.Zones.Count(z =>
        {
            var m = MonitorService.FindMonitorForZone(z, _monitors);
            return m != null && string.Equals(m.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase);
        });

        int offset = (onScreenCount % 6) * 32;
        preset.Zones.Add(new ZoneRect
        {
            Name = $"Zone {onScreenCount + 1}",
            MonitorDeviceName = target.DeviceName,
            X = wa.X + 80 + offset,
            Y = wa.Y + 80 + offset,
            Width = Math.Min(700, wa.Width / 2),
            Height = Math.Min(460, wa.Height / 2)
        });
        ApplyActivePreset();
    }

    private void RenameZone_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is ZoneRect zone)
        {
            var dlg = new InputDialog("Rename Zone", "Zone name:", zone.Name)
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() == true)
            {
                zone.Name = dlg.Value;
                ApplyActivePreset();
            }
        }
    }

    private void RemoveZone_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null) return;

        if (sender is FrameworkElement fe && fe.Tag is ZoneRect zone)
        {
            preset.Zones.Remove(zone);
            ApplyActivePreset();
        }
    }

    private void FlashOverlay_Click(object sender, RoutedEventArgs e)
    {
        var preset = SelectedPreset;
        if (preset == null || preset.Zones.Count == 0) return;

        StartOverlayPreview(preset.Zones, _selectedMonitor?.DeviceName, TimeSpan.FromSeconds(2.0));
    }

    private void StartOverlayPreview(IReadOnlyList<ZoneRect> zones, string? onlyMonitorDeviceName, TimeSpan duration)
    {
        _previewTimer?.Stop();

        _overlayManager.UpdateZones(zones, _data.WorkspaceSettings.OverlayOpacity);
        _overlayManager.SetOverlayState(true, null, onlyMonitorDeviceName);
        _overlayButtonManager?.EnsureAllTopMost();

        _previewTimer = new DispatcherTimer { Interval = duration };
        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer?.Stop();
            _snapService.RefreshOverlayVisibility();
        };
        _previewTimer.Start();
    }
}
