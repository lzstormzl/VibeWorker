using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VibeWorkers.Models;
using VibeWorkers.Services;
using Forms = System.Windows.Forms;
using WpfDataObject = System.Windows.DataObject;
using WpfPoint = System.Windows.Point;

namespace VibeWorkers.Views;

public partial class LocknAppToolView : System.Windows.Controls.UserControl
{
    private AppData _appData = null!;
    private Action _saveCallback = null!;
    private Action<string> _statusCallback = null!;
    private Action _minimizeToTrayCallback = null!;
    private Action _restoreMainCallback = null!;
    private Action<bool, string>? _lockStateChangedCallback;

    private LockListProfile? _selectedList;
    private readonly LockEngineService _engine = new();
    private LockSession? _activeSession;
    private ObservableCollection<ActiveLockItem> _activeItems = new();

    private DispatcherTimer? _watchdogTimer;
    private DispatcherTimer? _uiTimer;
    private DispatcherTimer? _cooldownTimer;
    private LockBlockedPopupWindow? _blockedPopup;

    private const string DragLockListFormat = "VibeWorkersLockList";
    private const string DragLockItemFormat = "VibeWorkersLockItem";

    private string _activePasswordHash = string.Empty;
    private int _resendCooldown;
    private bool _isSendingEmail;
    private bool _showingUnlockPass;
    private bool _isSuppressingTextEvents;

    private WpfPoint _listDragStart;
    private LockListProfile? _pendingDragList;
    private bool _isDraggingList;

    private WpfPoint _itemDragStart;
    private LockItemConfig? _pendingDragItem;
    private bool _isDraggingItem;

    public bool IsLockActive => _activeSession != null;

    public LocknAppToolView()
    {
        InitializeComponent();
        _engine.AttemptBlocked += OnAttemptBlocked;
    }

    public void Initialize(
        AppData appData,
        Action saveCallback,
        Action<string> statusCallback,
        Action minimizeToTrayCallback,
        Action restoreMainCallback,
        Action<bool, string>? lockStateChangedCallback)
    {
        _appData = appData;
        _saveCallback = saveCallback;
        _statusCallback = statusCallback;
        _minimizeToTrayCallback = minimizeToTrayCallback;
        _restoreMainCallback = restoreMainCallback;
        _lockStateChangedCallback = lockStateChangedCallback;

        _isSuppressingTextEvents = true;
        RecoveryEmailBox.Text = _appData.LocknApp.RecoveryEmail;
        ResumeOnRebootCheck.IsChecked = _appData.LocknApp.ResumeOnReboot;
        _isSuppressingTextEvents = false;

        RefreshGmailBadge();

        LockListsBox.ItemsSource = _appData.LocknApp.Lists;
        var initial = _appData.LocknApp.Lists.FirstOrDefault(l => l.Id == _appData.LocknApp.SelectedListId)
                      ?? _appData.LocknApp.Lists.FirstOrDefault();
        if (initial != null)
            LockListsBox.SelectedItem = initial;

        UpdateListButtonsState();
    }

    public bool TryResumeSavedSession(bool revivedFromKill)
    {
        var saved = LockEngineService.LoadSession();
        if (saved == null || saved.Items.Count == 0) return false;

        bool hasActive = false;
        foreach (var item in saved.Items)
        {
            if (!item.IsUnlocked && item.Remaining > TimeSpan.Zero)
                hasActive = true;
            else
                _engine.ReleaseItemLock(item);
        }

        if (!hasActive)
        {
            LockEngineService.DeleteSession();
            LockEngineService.SetResumeOnReboot(false);
            LockEngineService.SetScheduledTaskWatchdog(false);
            return false;
        }

        BeginActiveSession(saved, revivedFromKill);
        return true;
    }

    public void ShowExitBlockedAlert()
    {
        ShowBlockedPopup(
            "CANNOT EXIT WHILE LOCK APPS IS ACTIVE",
            "VibeWorkers Lock Session Protected",
            "You cannot close or exit VibeWorkers while a lock session is active. Use Unlock via recovery email or minimize VibeWorkers to the System Tray.",
            GetMaxRemaining());
    }

    public string GetTraySummary()
    {
        if (_activeSession == null) return string.Empty;
        int lockedCount = _activeItems.Count(i => !i.IsUnlocked);
        var max = GetMaxRemaining();
        return $"🔒 Lock Apps: {lockedCount} locked ({(int)max.TotalHours:00}:{max.Minutes:00}:{max.Seconds:00})";
    }

    public void ShutdownCleanup()
    {
        StopTimers();
        if (_blockedPopup != null)
        {
            try { _blockedPopup.ForceShutdown(); } catch { }
            _blockedPopup = null;
        }
    }

    private Window? OwnerWindow => Window.GetWindow(this);

    private void RefreshGmailBadge()
    {
        string sender = string.IsNullOrWhiteSpace(_appData.LocknApp.SenderEmail)
            ? "stormspirit0530@gmail.com"
            : _appData.LocknApp.SenderEmail;
        string pw = LockSecurityService.UnprotectString(_appData.LocknApp.EncryptedAppPassword);

        SenderHintText.Text = $"Sender: {sender}";
        if (string.IsNullOrWhiteSpace(pw))
        {
            GmailStatusDot.Fill = BrushFromHex("#D99B26");
            GmailStatusText.Text = "Gmail SMTP: Not Configured";
            GmailStatusText.Foreground = BrushFromHex("#F2BC4E");
        }
        else
        {
            GmailStatusDot.Fill = BrushFromHex("#2D9E5B");
            GmailStatusText.Text = "Gmail SMTP: Connected";
            GmailStatusText.Foreground = BrushFromHex("#7CEAF2");
        }
    }

    private void UpdateListButtonsState()
    {
        DeleteListBtn.IsEnabled = _appData.LocknApp.Lists.Count > 1;
        LockMultiBtn.IsEnabled = _appData.LocknApp.Lists.Count > 1;
        if (_selectedList != null)
        {
            SelectedListHeaderText.Text = _selectedList.Name.ToUpperInvariant();
            string shortName = _selectedList.Name.Length > 16 ? _selectedList.Name[..15] + "…" : _selectedList.Name;
            LockCurrentBtn.Content = $"🔒 Lock \"{shortName}\"";
        }
    }

    private void LoadIconsAsync(IEnumerable<LockItemConfig> items)
    {
        var snapshot = items.ToList();
        _ = Task.Run(() =>
        {
            foreach (var it in snapshot)
            {
                if (string.IsNullOrWhiteSpace(it.Path)) continue;
                var qType = it.Type == LockTargetType.Folder ? QuickItemType.Folder : QuickItemType.App;
                var icon = ShellIconService.GetIcon(it.Path, qType, it.IconPath);
                if (icon != null)
                    Dispatcher.BeginInvoke(() => it.Icon = icon);
            }
        });
    }

    private void LoadActiveIconsAsync(IEnumerable<ActiveLockItem> items)
    {
        var snapshot = items.ToList();
        _ = Task.Run(() =>
        {
            foreach (var it in snapshot)
            {
                var qType = it.Type == LockTargetType.Folder ? QuickItemType.Folder : QuickItemType.App;
                var icon = ShellIconService.GetIcon(it.Path, qType, it.IconPath);
                if (icon != null)
                    Dispatcher.BeginInvoke(() => it.Icon = icon);
            }
        });
    }

    // ==================== LIST MANAGEMENT ====================

    private void LockListsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedList = LockListsBox.SelectedItem as LockListProfile;
        if (_selectedList == null) return;

        _appData.LocknApp.SelectedListId = _selectedList.Id;
        TargetsItemsControl.ItemsSource = _selectedList.Items;
        UpdateListButtonsState();
        LoadIconsAsync(_selectedList.Items);
        _saveCallback?.Invoke();
    }

    #region Drag-and-Drop Reordering for Lock Lists & Target Items

    private void LockListRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragList = null;
        if (sender is FrameworkElement fe && fe.DataContext is LockListProfile list)
        {
            _listDragStart = e.GetPosition(null);
            _pendingDragList = list;
        }
    }

    private void LockListRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragList == null || _isDraggingList)
            return;

        WpfPoint current = e.GetPosition(null);
        if (Math.Abs(current.Y - _listDragStart.Y) < 6 && Math.Abs(current.X - _listDragStart.X) < 6)
            return;

        var listToDrag = _pendingDragList;
        _pendingDragList = null;
        _isDraggingList = true;

        try
        {
            if (sender is DependencyObject dragSource)
            {
                var dataObj = new WpfDataObject(DragLockListFormat, listToDrag);
                DragDrop.DoDragDrop(dragSource, dataObj, System.Windows.DragDropEffects.Move);
            }
        }
        finally
        {
            _isDraggingList = false;
        }
    }

    private void LockListRow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragLockListFormat))
            return;

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is FrameworkElement container && container.DataContext is LockListProfile targetList)
        {
            var dragged = e.Data.GetData(DragLockListFormat) as LockListProfile;
            if (dragged == null || ReferenceEquals(dragged, targetList))
            {
                SetRowDropIndicators(container, "ListDropIndicatorTop", "ListDropIndicatorBottom", false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(container);
            bool before = pos.Y < container.ActualHeight / 2.0;
            SetRowDropIndicators(container, "ListDropIndicatorTop", "ListDropIndicatorBottom", before, !before);
        }
    }

    private void LockListRow_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "ListDropIndicatorTop", "ListDropIndicatorBottom", false, false);
    }

    private void LockListRow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "ListDropIndicatorTop", "ListDropIndicatorBottom", false, false);

        if (!e.Data.GetDataPresent(DragLockListFormat))
            return;

        e.Handled = true;

        if (e.Data.GetData(DragLockListFormat) is not LockListProfile sourceList) return;
        if (sender is not FrameworkElement targetFe || targetFe.DataContext is not LockListProfile targetList) return;
        if (ReferenceEquals(sourceList, targetList)) return;

        int oldIndex = _appData.LocknApp.Lists.IndexOf(sourceList);
        int targetIndex = _appData.LocknApp.Lists.IndexOf(targetList);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(targetFe);
        bool insertAfter = pos.Y >= targetFe.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, _appData.LocknApp.Lists.Count - 1);
        if (oldIndex != newIndex)
        {
            _appData.LocknApp.Lists.Move(oldIndex, newIndex);
            LockListsBox.SelectedItem = sourceList;
            _saveCallback?.Invoke();
        }
    }

    private void TargetCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragItem = null;
        if (IsInsideInteractiveControl(e.OriginalSource as DependencyObject))
            return;

        if (sender is FrameworkElement fe && fe.DataContext is LockItemConfig item)
        {
            _itemDragStart = e.GetPosition(null);
            _pendingDragItem = item;
        }
    }

    private void TargetCard_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pendingDragItem == null || _isDraggingItem)
            return;

        WpfPoint current = e.GetPosition(null);
        if (Math.Abs(current.Y - _itemDragStart.Y) < 6 && Math.Abs(current.X - _itemDragStart.X) < 6)
            return;

        var itemToDrag = _pendingDragItem;
        _pendingDragItem = null;
        _isDraggingItem = true;

        try
        {
            if (sender is DependencyObject dragSource)
            {
                var dataObj = new WpfDataObject(DragLockItemFormat, itemToDrag);
                DragDrop.DoDragDrop(dragSource, dataObj, System.Windows.DragDropEffects.Move);
            }
        }
        finally
        {
            _isDraggingItem = false;
        }
    }

    private void TargetCard_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragLockItemFormat))
            return; // Allow FileDrop to bubble up cleanly

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is FrameworkElement container && container.DataContext is LockItemConfig targetItem)
        {
            var dragged = e.Data.GetData(DragLockItemFormat) as LockItemConfig;
            if (dragged == null || ReferenceEquals(dragged, targetItem))
            {
                SetRowDropIndicators(container, "DropLineTop", "DropLineBottom", false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(container);
            bool before = pos.Y < container.ActualHeight / 2.0;
            SetRowDropIndicators(container, "DropLineTop", "DropLineBottom", before, !before);
        }
    }

    private void TargetCard_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "DropLineTop", "DropLineBottom", false, false);
    }

    private void TargetCard_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetRowDropIndicators(container, "DropLineTop", "DropLineBottom", false, false);

        if (!e.Data.GetDataPresent(DragLockItemFormat))
            return; // Let FileDrop bubble up cleanly

        e.Handled = true;

        if (_selectedList == null) return;
        if (e.Data.GetData(DragLockItemFormat) is not LockItemConfig sourceItem) return;
        if (sender is not FrameworkElement targetFe || targetFe.DataContext is not LockItemConfig targetItem) return;
        if (ReferenceEquals(sourceItem, targetItem)) return;

        int oldIndex = _selectedList.Items.IndexOf(sourceItem);
        int targetIndex = _selectedList.Items.IndexOf(targetItem);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(targetFe);
        bool insertAfter = pos.Y >= targetFe.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, _selectedList.Items.Count - 1);
        if (oldIndex != newIndex)
        {
            _selectedList.Items.Move(oldIndex, newIndex);
            _saveCallback?.Invoke();
            _statusCallback?.Invoke($"Moved \"{sourceItem.DisplayName}\" to position {newIndex + 1}");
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

    private static bool IsInsideInteractiveControl(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.TextBoxBase || d is System.Windows.Controls.Primitives.ButtonBase)
                return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    #endregion

    private void NewList_Click(object sender, RoutedEventArgs e)
    {
        string defaultName = $"List {_appData.LocknApp.Lists.Count + 1}";
        var dlg = new InputDialog("New Lock List", "Enter a name for the new lock list:", defaultName)
        {
            Owner = OwnerWindow
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value))
        {
            var newList = new LockListProfile { Name = dlg.Value.Trim() };
            _appData.LocknApp.Lists.Add(newList);
            LockListsBox.SelectedItem = newList;
            UpdateListButtonsState();
            _saveCallback?.Invoke();
        }
    }

    private void RenameList_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedList == null) return;
        var dlg = new InputDialog("Rename Lock List", $"Enter a new name for \"{_selectedList.Name}\":", _selectedList.Name)
        {
            Owner = OwnerWindow
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value))
        {
            _selectedList.Name = dlg.Value.Trim();
            UpdateListButtonsState();
            _saveCallback?.Invoke();
        }
    }

    private void DeleteList_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedList == null || _appData.LocknApp.Lists.Count <= 1) return;
        bool ok = LockMessageDialog.ShowConfirm(
            OwnerWindow,
            "Delete Lock List",
            $"Remove list \"{_selectedList.Name}\"? Your actual files and games on disk will not be affected.",
            "Delete",
            "Cancel");
        if (!ok) return;

        int idx = _appData.LocknApp.Lists.IndexOf(_selectedList);
        _appData.LocknApp.Lists.Remove(_selectedList);
        LockListsBox.SelectedItem = _appData.LocknApp.Lists[Math.Clamp(idx, 0, _appData.LocknApp.Lists.Count - 1)];
        UpdateListButtonsState();
        _saveCallback?.Invoke();
    }

    // ==================== ADDING & EDITING TARGETS ====================

    private void AddTarget(LockTargetType type, string path, string displayName, string iconPath = "", int durationMinutes = 60)
    {
        if (_selectedList == null) return;
        string norm = string.IsNullOrWhiteSpace(path) ? string.Empty : LockEngineService.NormalizePath(path);

        if (!string.IsNullOrEmpty(norm))
        {
            if (_selectedList.Items.Any(i => string.Equals(LockEngineService.NormalizePath(i.Path), norm, StringComparison.OrdinalIgnoreCase)))
            {
                _statusCallback?.Invoke($"Target already in {_selectedList.Name}: {Path.GetFileName(norm)}");
                return;
            }
        }

        var item = new LockItemConfig
        {
            Type = type,
            Path = norm,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(norm) : displayName,
            IconPath = iconPath,
            DurationMinutes = Math.Clamp(durationMinutes, 1, 240)
        };
        _selectedList.Items.Add(item);
        LoadIconsAsync(new[] { item });
        _saveCallback?.Invoke();
    }

    private void AddApp_Click(object sender, RoutedEventArgs e)
    {
        using var ofd = new Forms.OpenFileDialog
        {
            Title = "Select App (.exe) or Shortcut (.lnk / Steam .url)",
            Filter = "Apps & Shortcuts (*.exe;*.lnk;*.url)|*.exe;*.lnk;*.url|All Files (*.*)|*.*",
            Multiselect = true
        };
        if (ofd.ShowDialog() == Forms.DialogResult.OK)
        {
            foreach (string file in ofd.FileNames)
            {
                string resolved = LockEngineService.ResolveShortcutOrUrl(file, out var type, out string friendly);
                AddTarget(type, resolved, friendly);
            }
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        using var fbd = new Forms.FolderBrowserDialog
        {
            Description = "Select folder or Steam game directory to lock"
        };
        if (fbd.ShowDialog() == Forms.DialogResult.OK)
        {
            AddTarget(LockTargetType.Folder, fbd.SelectedPath, Path.GetFileName(fbd.SelectedPath));
        }
    }

    private void SuggestSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedList == null) return;
        var existing = _selectedList.Items.Select(i => i.Path);
        var dlg = new SuggestionPickerDialog(SuggestionMode.SteamGames, existing)
        {
            Owner = OwnerWindow
        };
        if (dlg.ShowDialog() == true)
        {
            int added = 0;
            foreach (var entry in dlg.SelectedEntries)
            {
                string? gameDir = DiscoveryService.ResolveSteamGameFolder(entry.LaunchPath);
                if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
                {
                    AddTarget(LockTargetType.Folder, gameDir, entry.Name, entry.IconPath);
                    added++;
                }
            }
            if (added > 0)
                _statusCallback?.Invoke($"Added {added} Steam game(s) to {_selectedList.Name}");
        }
    }

    private void SuggestApps_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedList == null) return;
        var existing = _selectedList.Items.Select(i => i.Path);
        var dlg = new SuggestionPickerDialog(SuggestionMode.InstalledApps, existing)
        {
            Owner = OwnerWindow
        };
        if (dlg.ShowDialog() == true)
        {
            int added = 0;
            foreach (var entry in dlg.SelectedEntries)
            {
                string resolved = LockEngineService.ResolveShortcutOrUrl(entry.LaunchPath, out var type, out _);
                if (!string.IsNullOrWhiteSpace(resolved) && (File.Exists(resolved) || Directory.Exists(resolved)))
                {
                    AddTarget(type, resolved, entry.Name, entry.IconPath);
                    added++;
                }
            }
            if (added > 0)
                _statusCallback?.Invoke($"Added {added} installed app(s) to {_selectedList.Name}");
        }
    }

    private void AddBlankRow_Click(object sender, RoutedEventArgs e)
    {
        AddTarget(LockTargetType.App, string.Empty, string.Empty);
    }

    private void ToggleTargetType_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LockItemConfig item) return;
        item.Type = item.Type == LockTargetType.App ? LockTargetType.Folder : LockTargetType.App;
        LoadIconsAsync(new[] { item });
        _saveCallback?.Invoke();
    }

    private void TargetPath_LostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LockItemConfig item && !string.IsNullOrWhiteSpace(item.Path))
        {
            string norm = LockEngineService.NormalizePath(item.Path);
            item.Path = norm;
            if (Directory.Exists(norm)) item.Type = LockTargetType.Folder;
            else if (File.Exists(norm)) item.Type = LockTargetType.App;
            if (string.IsNullOrWhiteSpace(item.DisplayName))
                item.DisplayName = Path.GetFileName(norm);
            LoadIconsAsync(new[] { item });
            _saveCallback?.Invoke();
        }
    }

    private void BrowseTarget_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LockItemConfig item) return;

        if (item.Type == LockTargetType.App)
        {
            using var ofd = new Forms.OpenFileDialog
            {
                Title = "Select App (.exe) or Shortcut",
                Filter = "Apps & Shortcuts (*.exe;*.lnk;*.url)|*.exe;*.lnk;*.url|All Files (*.*)|*.*"
            };
            if (ofd.ShowDialog() == Forms.DialogResult.OK)
            {
                string resolved = LockEngineService.ResolveShortcutOrUrl(ofd.FileName, out var type, out string friendly);
                item.Type = type;
                item.Path = resolved;
                item.DisplayName = friendly;
                LoadIconsAsync(new[] { item });
                _saveCallback?.Invoke();
            }
        }
        else
        {
            using var fbd = new Forms.FolderBrowserDialog { Description = "Select folder to lock" };
            if (Directory.Exists(item.Path)) fbd.SelectedPath = item.Path;
            if (fbd.ShowDialog() == Forms.DialogResult.OK)
            {
                item.Path = fbd.SelectedPath;
                item.DisplayName = Path.GetFileName(fbd.SelectedPath);
                LoadIconsAsync(new[] { item });
                _saveCallback?.Invoke();
            }
        }
    }

    private void HoursMinus_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LockItemConfig item) { item.AdjustHours(-1); _saveCallback?.Invoke(); }
    }

    private void HoursPlus_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LockItemConfig item) { item.AdjustHours(1); _saveCallback?.Invoke(); }
    }

    private void MinutesMinus_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LockItemConfig item) { item.AdjustMinutes(-5); _saveCallback?.Invoke(); }
    }

    private void MinutesPlus_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LockItemConfig item) { item.AdjustMinutes(5); _saveCallback?.Invoke(); }
    }

    private void HoursStepper_Wheel(object sender, MouseWheelEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LockItemConfig item)
        {
            item.AdjustHours(e.Delta > 0 ? 1 : -1);
            _saveCallback?.Invoke();
            e.Handled = true;
        }
    }

    private void MinutesStepper_Wheel(object sender, MouseWheelEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LockItemConfig item)
        {
            item.AdjustMinutes(e.Delta > 0 ? 1 : -1);
            _saveCallback?.Invoke();
            e.Handled = true;
        }
    }

    private void RemoveTarget_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedList == null || (sender as FrameworkElement)?.Tag is not LockItemConfig item) return;
        _selectedList.Items.Remove(item);
        _saveCallback?.Invoke();
    }

    private void TargetsArea_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!IsLockActive && e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
            e.Effects = System.Windows.DragDropEffects.Copy;
        else
            e.Effects = System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void TargetsArea_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (IsLockActive || !e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            foreach (string f in files)
            {
                string resolved = LockEngineService.ResolveShortcutOrUrl(f, out var type, out string friendly);
                AddTarget(type, resolved, friendly);
            }
        }
    }

    // ==================== SETTINGS & GMAIL ====================

    private void RecoveryEmailBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSuppressingTextEvents || _appData == null) return;
        _appData.LocknApp.RecoveryEmail = RecoveryEmailBox.Text.Trim();
        _saveCallback?.Invoke();
    }

    private void ResumeOnReboot_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSuppressingTextEvents || _appData == null) return;
        _appData.LocknApp.ResumeOnReboot = ResumeOnRebootCheck.IsChecked == true;
        _saveCallback?.Invoke();
    }

    private void GmailSettings_Click(object sender, RoutedEventArgs e)
    {
        if (IsLockActive)
        {
            LockMessageDialog.ShowWarning(OwnerWindow, "Lock Session Active", "Gmail SMTP settings cannot be modified while a lock session is active.");
            return;
        }

        string currentPw = LockSecurityService.UnprotectString(_appData.LocknApp.EncryptedAppPassword);
        var dlg = new LockGmailDialog(_appData.LocknApp.SenderEmail, currentPw, RecoveryEmailBox.Text.Trim())
        {
            Owner = OwnerWindow
        };

        if (dlg.ShowDialog() == true)
        {
            _appData.LocknApp.SenderEmail = dlg.SenderEmail;
            _appData.LocknApp.EncryptedAppPassword = LockSecurityService.ProtectString(dlg.SmtpAppPassword);
            _saveCallback?.Invoke();
            RefreshGmailBadge();
            _statusCallback?.Invoke("Saved Lock Apps Gmail SMTP settings");
        }
    }

    // ==================== STARTING LOCK SESSION ====================

    private void LockCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedList == null) return;
        StartLockForLists(new List<LockListProfile> { _selectedList });
    }

    private void LockMultiple_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new LockMultiListDialog(_appData.LocknApp.Lists, _selectedList?.Id ?? string.Empty)
        {
            Owner = OwnerWindow
        };
        if (dlg.ShowDialog() == true && dlg.SelectedLists.Count > 0)
        {
            StartLockForLists(dlg.SelectedLists);
        }
    }

    private void StartLockForLists(List<LockListProfile> chosenLists)
    {
        string recEmail = RecoveryEmailBox.Text.Trim();
        string senderEmail = string.IsNullOrWhiteSpace(_appData.LocknApp.SenderEmail)
            ? "stormspirit0530@gmail.com"
            : _appData.LocknApp.SenderEmail.Trim();
        string appPass = LockSecurityService.UnprotectString(_appData.LocknApp.EncryptedAppPassword);

        if (!LockEmailService.IsValidEmail(recEmail))
        {
            LockMessageDialog.ShowWarning(OwnerWindow, "Missing Recovery Email", "Please enter a valid recovery email address before starting a lock session.");
            RecoveryEmailBox.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(appPass))
        {
            var choice = LockMessageDialog.ShowThreeWay(
                OwnerWindow,
                "Gmail SMTP Not Configured",
                $"Gmail sender ({senderEmail}) is not connected yet.\n\n" +
                "• Configure Gmail: 1-time Google App Password setup so Unlock can send random 15-character passwords.\n" +
                "• Lock Anyway: Lock in timer-only mode (cannot unlock early via email — auto-unlocks at 00:00:00).",
                "Configure Gmail",
                "Lock Anyway",
                "Cancel");

            if (choice == LockDialogChoice.Primary)
            {
                GmailSettings_Click(this, new RoutedEventArgs());
                return;
            }
            if (choice != LockDialogChoice.Secondary)
                return;
        }

        var activeList = new List<ActiveLockItem>();
        var byPath = new Dictionary<string, ActiveLockItem>(StringComparer.OrdinalIgnoreCase);
        var listNames = new List<string>();
        DateTime nowUtc = DateTime.UtcNow;

        foreach (var list in chosenLists)
        {
            listNames.Add(list.Name);
            foreach (var cfg in list.Items)
            {
                string raw = (cfg.Path ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(raw)) continue;

                LockTargetType actualType = cfg.Type;
                string friendly = cfg.DisplayName;
                string resolved = raw;

                string ext = Path.GetExtension(raw).ToLowerInvariant();
                if (ext == ".lnk" || ext == ".url")
                {
                    resolved = LockEngineService.ResolveShortcutOrUrl(raw, out actualType, out friendly);
                }
                else
                {
                    resolved = LockEngineService.NormalizePath(raw);
                    if (Directory.Exists(resolved)) actualType = LockTargetType.Folder;
                    else if (File.Exists(resolved)) actualType = LockTargetType.App;
                }

                string? err = LockEngineService.ValidateTargetPath(resolved, actualType);
                if (err != null)
                {
                    LockMessageDialog.ShowWarning(OwnerWindow, $"Invalid Target ({list.Name})", err);
                    return;
                }

                int mins = Math.Clamp(cfg.DurationMinutes, 1, 240);
                DateTime unlockUtc = nowUtc.AddMinutes(mins);

                if (byPath.TryGetValue(resolved, out var existing))
                {
                    if (unlockUtc > existing.UnlockAtUtc)
                        existing.UnlockAtUtc = unlockUtc;
                    continue;
                }

                var item = new ActiveLockItem
                {
                    Path = resolved,
                    Type = actualType,
                    DisplayName = string.IsNullOrWhiteSpace(friendly) ? Path.GetFileName(resolved) : friendly,
                    IconPath = cfg.IconPath,
                    LockedAtUtc = nowUtc,
                    UnlockAtUtc = unlockUtc,
                    IsUnlocked = false
                };
                activeList.Add(item);
                byPath[resolved] = item;
            }
        }

        if (activeList.Count == 0)
        {
            LockMessageDialog.ShowWarning(OwnerWindow, "Empty List", "Please add at least one .exe app, Steam game, or folder before starting a lock session.");
            return;
        }

        _appData.LocknApp.RecoveryEmail = recEmail;
        _saveCallback?.Invoke();

        var session = new LockSession
        {
            ListName = string.Join(" + ", listNames),
            SenderEmail = senderEmail,
            RecoveryEmail = recEmail,
            ResumeOnReboot = ResumeOnRebootCheck.IsChecked == true,
            Items = activeList
        };

        BeginActiveSession(session, false);
    }

    private void BeginActiveSession(LockSession session, bool revivedFromKill)
    {
        _activeSession = session;
        _activeItems = new ObservableCollection<ActiveLockItem>(session.Items);
        ActiveItemsControl.ItemsSource = _activeItems;
        LoadActiveIconsAsync(_activeItems);

        _activePasswordHash = string.Empty;
        _resendCooldown = 0;
        UnlockPasswordRow.Visibility = Visibility.Collapsed;
        UnlockRequestBtn.IsEnabled = true;
        UnlockRequestBtn.Content = "🔓 Unlock — Send 15-Char Random Password to Email";
        UnlockStatusText.Foreground = BrushFromHex("#9A9A9A");
        UnlockStatusText.Text = $"Sender: {session.SenderEmail}   •   Recovery: {session.RecoveryEmail}";

        ActiveBannerTitle.Text = string.IsNullOrWhiteSpace(session.ListName)
            ? "LOCK SESSION ACTIVE"
            : $"LOCK SESSION ACTIVE  —  {session.ListName.ToUpperInvariant()}";

        HeaderAccentBar.Background = BrushFromHex("#C73E3E");
        SetupViewGrid.Visibility = Visibility.Collapsed;
        ActiveLockViewGrid.Visibility = Visibility.Visible;

        foreach (var item in session.Items)
        {
            if (!item.IsUnlocked && item.Remaining > TimeSpan.Zero)
                _engine.ApplyItemLock(item);
            else
                _engine.ReleaseItemLock(item);
        }

        LockEngineService.SaveSession(session);
        if (session.ResumeOnReboot)
            LockEngineService.SetResumeOnReboot(true);

        // Start detached companion watchdog & Scheduled Task fallback
        LockEngineService.EnsureGuardRunning();
        LockEngineService.SetScheduledTaskWatchdog(true);

        StopTimers();
        _watchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _watchdogTimer.Tick += (_, _) =>
        {
            if (_activeSession != null)
            {
                _engine.EnforceActiveLocks(_activeSession.Items);
                LockEngineService.EnsureGuardRunning();
            }
        };
        _watchdogTimer.Start();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += (_, _) => RefreshActiveCountdownUi();
        _uiTimer.Start();

        _cooldownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _cooldownTimer.Tick += (_, _) =>
        {
            if (_resendCooldown > 0)
            {
                _resendCooldown--;
                if (_resendCooldown > 0)
                {
                    ResendCodeBtn.IsEnabled = false;
                    ResendCodeBtn.Content = $"↻ Resend ({_resendCooldown}s)";
                }
                else
                {
                    ResendCodeBtn.IsEnabled = true;
                    ResendCodeBtn.Content = "↻ Resend";
                    _cooldownTimer.Stop();
                }
            }
        };

        RefreshActiveCountdownUi();
        _lockStateChangedCallback?.Invoke(true, session.ListName);
        _statusCallback?.Invoke($"Lock Apps active: {session.Items.Count} target(s) locked");

        if (revivedFromKill)
        {
            ShowBlockedPopup(
                "END TASK BLOCKED — LOCK SESSION RESTORED",
                "VibeWorkers Lock Apps Automatically Resumed",
                "Closing VibeWorkers via Taskbar or Task Manager is blocked during an active lock session. Use Unlock via recovery email or wait for the timer.",
                GetMaxRemaining());
        }
    }

    private void RefreshActiveCountdownUi()
    {
        if (_activeSession == null) return;

        int activeCount = 0;
        bool stateChanged = false;

        foreach (var item in _activeItems)
        {
            TimeSpan rem = item.Remaining;
            if (!item.IsUnlocked && rem <= TimeSpan.Zero)
            {
                _engine.ReleaseItemLock(item);
                stateChanged = true;
            }

            if (item.IsUnlocked)
            {
                item.CountdownText = "00:00:00";
                item.StatusText = "UNLOCKED";
                item.ProgressPercent = 0;
                item.IsLowTime = false;
            }
            else
            {
                activeCount++;
                item.CountdownText = $"{(int)rem.TotalHours:00}:{rem.Minutes:00}:{rem.Seconds:00}";
                item.StatusText = "LOCKED";
                item.IsLowTime = rem.TotalMinutes <= 5;
                item.ProgressPercent = Math.Clamp(rem.TotalSeconds / item.TotalDuration.TotalSeconds * 100.0, 0, 100);
            }
        }

        if (stateChanged)
            LockEngineService.SaveSession(_activeSession);

        ActiveSummaryText.Text = $"Locked: {activeCount}/{_activeItems.Count}  •  Blocked: {_engine.BlockedAttempts} attempt(s)  •  Auto-unlocks when countdown hits 00:00:00";

        if (activeCount == 0)
        {
            CompleteUnlock(unlockedByTimer: true);
        }
    }

    // ==================== UNLOCK FLOW ====================

    private async void UnlockRequest_Click(object sender, RoutedEventArgs e)
    {
        if (_isSendingEmail || _activeSession == null) return;

        string appPass = LockSecurityService.UnprotectString(_appData.LocknApp.EncryptedAppPassword);
        if (string.IsNullOrWhiteSpace(appPass))
        {
            LockMessageDialog.ShowWarning(
                OwnerWindow,
                "Gmail SMTP Not Configured",
                "Gmail SMTP was not configured before starting this lock session, so early unlock email cannot be sent.\nAll targets will unlock automatically when their timers hit 00:00:00.");
            return;
        }

        _isSendingEmail = true;
        UnlockRequestBtn.IsEnabled = false;
        ResendCodeBtn.IsEnabled = false;
        UnlockStatusText.Foreground = BrushFromHex("#D99B26");
        UnlockStatusText.Text = $"Generating 15-char random password and sending to {_activeSession.RecoveryEmail}...";

        string? plainPass = LockSecurityService.GenerateUnlockPassword(15);
        string hash = LockSecurityService.ComputeSha256(plainPass);

        try
        {
            await LockEmailService.SendUnlockPasswordAsync(
                _activeSession.SenderEmail,
                appPass,
                _activeSession.RecoveryEmail,
                plainPass,
                _activeSession.Items);

            plainPass = null;
            _activePasswordHash = hash;

            UnlockStatusText.Foreground = BrushFromHex("#5CE093");
            UnlockStatusText.Text = $"15-char password sent to {_activeSession.RecoveryEmail}! Check Inbox/Spam and enter it below:";
            UnlockRequestBtn.Content = "✓ Unlock Password Sent to Recovery Email";

            UnlockPasswordRow.Visibility = Visibility.Visible;
            UnlockPassHiddenBox.Password = string.Empty;
            UnlockPassVisibleBox.Text = string.Empty;
            if (_showingUnlockPass) UnlockPassVisibleBox.Focus();
            else UnlockPassHiddenBox.Focus();

            _resendCooldown = 30;
            ResendCodeBtn.IsEnabled = false;
            ResendCodeBtn.Content = "↻ Resend (30s)";
            _cooldownTimer?.Start();
        }
        catch (Exception ex)
        {
            plainPass = null;
            UnlockStatusText.Foreground = BrushFromHex("#F08A8A");
            UnlockStatusText.Text = $"Email failed: {ex.Message}";
            UnlockRequestBtn.IsEnabled = true;
            if (_resendCooldown == 0) ResendCodeBtn.IsEnabled = true;

            LockMessageDialog.ShowError(
                OwnerWindow,
                "Email Delivery Failed",
                $"Could not send unlock password.\n\nDetails: {ex.Message}\n\nCheck your internet connection and Google App Password.");
        }
        finally
        {
            _isSendingEmail = false;
        }
    }

    private void UnlockTogglePass_Click(object sender, RoutedEventArgs e)
    {
        if (_showingUnlockPass)
        {
            UnlockPassHiddenBox.Password = UnlockPassVisibleBox.Text;
            UnlockPassVisibleBox.Visibility = Visibility.Collapsed;
            UnlockPassHiddenBox.Visibility = Visibility.Visible;
            UnlockTogglePassBtn.Content = "Show";
            _showingUnlockPass = false;
        }
        else
        {
            UnlockPassVisibleBox.Text = UnlockPassHiddenBox.Password;
            UnlockPassHiddenBox.Visibility = Visibility.Collapsed;
            UnlockPassVisibleBox.Visibility = Visibility.Visible;
            UnlockTogglePassBtn.Content = "Hide";
            _showingUnlockPass = true;
        }
    }

    private void UnlockPass_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            VerifyUnlockPassword();
        }
    }

    private void VerifyUnlock_Click(object sender, RoutedEventArgs e) => VerifyUnlockPassword();

    private void VerifyUnlockPassword()
    {
        string entered = (_showingUnlockPass ? UnlockPassVisibleBox.Text : UnlockPassHiddenBox.Password).Trim();
        if (string.IsNullOrEmpty(entered))
        {
            UnlockStatusText.Foreground = BrushFromHex("#F08A8A");
            UnlockStatusText.Text = "Please enter the 15-character password sent to your recovery email.";
            return;
        }

        if (LockSecurityService.VerifyPasswordHash(entered, _activePasswordHash))
        {
            CompleteUnlock(unlockedByTimer: false);
        }
        else
        {
            UnlockStatusText.Foreground = BrushFromHex("#F08A8A");
            UnlockStatusText.Text = "Incorrect password! Check uppercase, lowercase, digits, and special characters.";
            if (_showingUnlockPass) UnlockPassVisibleBox.SelectAll();
            else UnlockPassHiddenBox.SelectAll();
        }
    }

    private void CompleteUnlock(bool unlockedByTimer)
    {
        StopTimers();
        var itemsToRelease = _activeSession?.Items ?? new List<ActiveLockItem>();
        _activeSession = null;
        _activePasswordHash = string.Empty;

        _engine.ReleaseAllLocks(itemsToRelease);
        LockEngineService.DeleteSession();

        HeaderAccentBar.Background = BrushFromHex("#48D4DF");
        ActiveLockViewGrid.Visibility = Visibility.Collapsed;
        SetupViewGrid.Visibility = Visibility.Visible;

        if (_blockedPopup != null && _blockedPopup.IsVisible)
            _blockedPopup.Hide();

        _lockStateChangedCallback?.Invoke(false, string.Empty);
        _statusCallback?.Invoke("Lock Apps unlocked — all targets restored");

        _restoreMainCallback?.Invoke();

        string title = unlockedByTimer ? "Timer Completed — Unlocked!" : "Password Verified — Unlocked!";
        string msg = unlockedByTimer
            ? "All locked apps, Steam games, and folders have been automatically unlocked. Great job staying focused!"
            : "All locked apps, Steam games, and folders have been unlocked and restored.";
        LockMessageDialog.ShowSuccess(OwnerWindow, title, msg, "Done");
    }

    // ==================== POPUPS & HELPERS ====================

    private void OnAttemptBlocked(ActiveLockItem item, string detail)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_activeSession == null) return;
            string kind = item.Type == LockTargetType.Folder ? "Folder / Game" : "Application";
            ShowBlockedPopup(
                "ACCESS BLOCKED BY LOCK APPS",
                item.DisplayName,
                $"This {kind} is currently locked by VibeWorkers Lock Apps (blocked: {detail}).",
                item.Remaining);
        });
    }

    private void ActiveCard_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ActiveLockItem item && !item.IsUnlocked)
        {
            ShowBlockedPopup(
                "TARGET IS CURRENTLY LOCKED",
                item.DisplayName,
                "Wait for the countdown to reach 00:00:00 or click Unlock to receive a 15-character password via recovery email.",
                item.Remaining);
        }
    }

    private void MinimizeToTray_Click(object sender, RoutedEventArgs e) => _minimizeToTrayCallback?.Invoke();

    private void ShowBlockedPopup(string headline, string targetName, string detail, TimeSpan remaining)
    {
        try
        {
            _blockedPopup ??= new LockBlockedPopupWindow(() => _restoreMainCallback?.Invoke());
            _blockedPopup.ShowAlert(headline, targetName, detail, remaining);
        }
        catch { }
    }

    private TimeSpan GetMaxRemaining()
    {
        TimeSpan max = TimeSpan.Zero;
        if (_activeSession != null)
        {
            foreach (var item in _activeSession.Items)
            {
                if (!item.IsUnlocked && item.Remaining > max)
                    max = item.Remaining;
            }
        }
        return max;
    }

    private void StopTimers()
    {
        _watchdogTimer?.Stop();
        _watchdogTimer = null;
        _uiTimer?.Stop();
        _uiTimer = null;
        _cooldownTimer?.Stop();
        _cooldownTimer = null;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
}
