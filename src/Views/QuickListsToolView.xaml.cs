using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VibeWorkers.Models;
using VibeWorkers.Services;
using Forms = System.Windows.Forms;
using Win32 = Microsoft.Win32;
using WpfPoint = System.Windows.Point;
using WpfDataObject = System.Windows.DataObject;

namespace VibeWorkers.Views;

public partial class QuickListsToolView : System.Windows.Controls.UserControl
{
    private const string DragItemFormat = "VibeWorkersQuickItem";
    private const string DragListFormat = "VibeWorkersQuickList";

    private AppData _data = null!;
    private Action _saveCallback = null!;
    private Action<string> _statusCallback = null!;

    // Drag-to-reorder state for Items
    private WpfPoint _itemDragStart;
    private QuickItem? _pendingDragItem;
    private bool _isDraggingItem;

    // Drag-to-reorder state for Lists
    private WpfPoint _listDragStart;
    private QuickList? _pendingDragList;
    private bool _isDraggingList;

    public QuickListsToolView()
    {
        InitializeComponent();
    }

    public void Initialize(AppData data, Action saveCallback, Action<string> statusCallback)
    {
        _data = data;
        _saveCallback = saveCallback;
        _statusCallback = statusCallback;

        ListsBox.ItemsSource = _data.QuickLists;
        if (_data.QuickLists.Count > 0)
        {
            ListsBox.SelectedIndex = 0;
        }
    }

    private QuickList? SelectedList => ListsBox.SelectedItem as QuickList;

    private void ListsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshItemsView();
    }

    private void RefreshItemsView()
    {
        var list = SelectedList;
        if (list == null)
        {
            SelectedListTitle.Text = "No list selected";
            ItemsListControl.ItemsSource = null;
            return;
        }

        SelectedListTitle.Text = list.Name;
        foreach (var item in list.Items)
        {
            if (item.IsUrl)
            {
                item.BrowserIcon ??= !string.IsNullOrWhiteSpace(item.BrowserPath)
                    ? ShellIconService.GetIcon(item.BrowserPath, QuickItemType.App, item.BrowserPath)
                    : null;
            }
            else
            {
                string? iconOverride = string.IsNullOrWhiteSpace(item.IconPath) ? null : item.IconPath;
                item.Icon ??= ShellIconService.GetIcon(item.Path, item.ItemType, iconOverride);
            }
        }

        string query = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            ItemsListControl.ItemsSource = list.Items;
        }
        else
        {
            ItemsListControl.ItemsSource = list.Items
                .Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            i.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            i.SteamAccountName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            i.SteamPersonaName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshItemsView();

    #region Drag-and-Drop Reordering for Items

    private void ItemCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragItem = null;

        if (sender is not FrameworkElement fe || fe.DataContext is not QuickItem item)
            return;

        // Ignore clicks on the right-side action buttons (Reveal / Edit / Delete)
        if (IsInsideNamedElement(e.OriginalSource as DependencyObject, "ActionButtonsPanel"))
            return;

        _itemDragStart = e.GetPosition(null);
        _pendingDragItem = item;
    }

    private void ItemCard_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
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
                var dataObj = new WpfDataObject(DragItemFormat, itemToDrag);
                DragDrop.DoDragDrop(dragSource, dataObj, System.Windows.DragDropEffects.Move);
            }
        }
        finally
        {
            _isDraggingItem = false;
        }
    }

    private void ItemCard_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragItemFormat))
            return; // Let external FileDrop bubble up to ItemsArea_DragOver

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is FrameworkElement container && container.DataContext is QuickItem targetItem)
        {
            var dragged = e.Data.GetData(DragItemFormat) as QuickItem;
            if (dragged == null || ReferenceEquals(dragged, targetItem))
            {
                SetDropIndicators(container, false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(container);
            bool insertBefore = pos.Y < container.ActualHeight / 2.0;
            SetDropIndicators(container, insertBefore, !insertBefore);
        }
    }

    private void ItemCard_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetDropIndicators(container, false, false);
    }

    private void ItemCard_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetDropIndicators(container, false, false);

        if (!e.Data.GetDataPresent(DragItemFormat))
            return; // Let FileDrop bubble up

        e.Handled = true;

        var list = SelectedList;
        if (list == null) return;

        if (e.Data.GetData(DragItemFormat) is not QuickItem sourceItem) return;
        if (sender is not FrameworkElement targetFe || targetFe.DataContext is not QuickItem targetItem) return;
        if (ReferenceEquals(sourceItem, targetItem)) return;

        int oldIndex = list.Items.IndexOf(sourceItem);
        int targetIndex = list.Items.IndexOf(targetItem);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(targetFe);
        bool insertAfter = pos.Y >= targetFe.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, list.Items.Count - 1);
        if (oldIndex != newIndex)
        {
            list.Items.Move(oldIndex, newIndex);
            _saveCallback();
            RefreshItemsView();
            _statusCallback($"Moved \"{sourceItem.Name}\" to position {newIndex + 1}");
        }
    }

    private static void SetDropIndicators(FrameworkElement container, bool showTop, bool showBottom)
    {
        if (container is Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is Border b)
                {
                    if (b.Name == "DropLineTop") b.Visibility = showTop ? Visibility.Visible : Visibility.Collapsed;
                    else if (b.Name == "DropLineBottom") b.Visibility = showBottom ? Visibility.Visible : Visibility.Collapsed;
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

    #region Drag-and-Drop Reordering for Lists

    private void ListRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingDragList = null;
        if (sender is FrameworkElement fe && fe.DataContext is QuickList list)
        {
            _listDragStart = e.GetPosition(null);
            _pendingDragList = list;
        }
    }

    private void ListRow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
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
                var dataObj = new WpfDataObject(DragListFormat, listToDrag);
                DragDrop.DoDragDrop(dragSource, dataObj, System.Windows.DragDropEffects.Move);
            }
        }
        finally
        {
            _isDraggingList = false;
        }
    }

    private void ListRow_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragListFormat))
            return;

        e.Effects = System.Windows.DragDropEffects.Move;
        e.Handled = true;

        if (sender is FrameworkElement container && container.DataContext is QuickList targetList)
        {
            var dragged = e.Data.GetData(DragListFormat) as QuickList;
            if (dragged == null || ReferenceEquals(dragged, targetList))
            {
                SetListDropIndicators(container, false, false);
                return;
            }

            WpfPoint pos = e.GetPosition(container);
            bool before = pos.Y < container.ActualHeight / 2.0;
            SetListDropIndicators(container, before, !before);
        }
    }

    private void ListRow_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetListDropIndicators(container, false, false);
    }

    private void ListRow_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (sender is FrameworkElement container)
            SetListDropIndicators(container, false, false);

        if (!e.Data.GetDataPresent(DragListFormat))
            return;

        e.Handled = true;

        if (e.Data.GetData(DragListFormat) is not QuickList sourceList) return;
        if (sender is not FrameworkElement targetFe || targetFe.DataContext is not QuickList targetList) return;
        if (ReferenceEquals(sourceList, targetList)) return;

        int oldIndex = _data.QuickLists.IndexOf(sourceList);
        int targetIndex = _data.QuickLists.IndexOf(targetList);
        if (oldIndex < 0 || targetIndex < 0) return;

        WpfPoint pos = e.GetPosition(targetFe);
        bool insertAfter = pos.Y >= targetFe.ActualHeight / 2.0;

        int newIndex = insertAfter ? targetIndex + 1 : targetIndex;
        if (oldIndex < newIndex)
            newIndex--;

        newIndex = Math.Clamp(newIndex, 0, _data.QuickLists.Count - 1);
        if (oldIndex != newIndex)
        {
            _data.QuickLists.Move(oldIndex, newIndex);
            ListsBox.SelectedItem = sourceList;
            _saveCallback();
        }
    }

    private static void SetListDropIndicators(FrameworkElement container, bool showTop, bool showBottom)
    {
        if (container is Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is Border b)
                {
                    if (b.Name == "ListDropIndicatorTop") b.Visibility = showTop ? Visibility.Visible : Visibility.Collapsed;
                    else if (b.Name == "ListDropIndicatorBottom") b.Visibility = showBottom ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }
    }

    #endregion

    private void NewList_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InputDialog("New List", "List name:", $"List {_data.QuickLists.Count + 1}")
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true)
        {
            var list = new QuickList { Name = dlg.Value };
            _data.QuickLists.Add(list);
            ListsBox.SelectedItem = list;
            _saveCallback();
        }
    }

    private void RenameList_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null) return;

        var dlg = new InputDialog("Rename List", "New list name:", list.Name)
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true)
        {
            list.Name = dlg.Value;
            SelectedListTitle.Text = list.Name;
            _saveCallback();
        }
    }

    private void DeleteList_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null) return;

        if (System.Windows.MessageBox.Show($"Delete list \"{list.Name}\" and its {list.Items.Count} item(s)?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            _data.QuickLists.Remove(list);
            if (_data.QuickLists.Count > 0) ListsBox.SelectedIndex = 0;
            _saveCallback();
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null) return;

        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Select folder to add to list",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            AddPathToList(list, dlg.SelectedPath);
        }
    }

    private void AddApp_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null) return;

        var dlg = new Win32.OpenFileDialog
        {
            Title = "Select App, Game, Shortcut, or File",
            Filter = "Apps & Shortcuts (*.exe;*.lnk;*.bat;*.cmd;*.url)|*.exe;*.lnk;*.bat;*.cmd;*.url|All Files (*.*)|*.*",
            Multiselect = true,
            DereferenceLinks = false
        };
        if (dlg.ShowDialog() == true)
        {
            foreach (var file in dlg.FileNames)
            {
                AddPathToList(list, file);
            }
        }
    }

    private void SuggestSteamGames_Click(object sender, RoutedEventArgs e)
    {
        OpenSuggestionPicker(SuggestionMode.SteamGames);
    }

    private void SuggestInstalledApps_Click(object sender, RoutedEventArgs e)
    {
        OpenSuggestionPicker(SuggestionMode.InstalledApps);
    }

    private void OpenSuggestionPicker(SuggestionMode mode)
    {
        var list = SelectedList;
        if (list == null) return;

        var existingPairs = list.Items.Select(i => (i.Path, i.SteamAccountName));
        var dlg = new SuggestionPickerDialog(mode, existingPairs)
        {
            Owner = Window.GetWindow(this)
        };

        if (dlg.ShowDialog() == true && dlg.SelectedEntries.Count > 0)
        {
            var chosenSteamAcc = mode == SuggestionMode.SteamGames ? dlg.SelectedSteamAccount : null;
            string accName = chosenSteamAcc != null && !chosenSteamAcc.IsDefaultCurrent ? chosenSteamAcc.AccountName : string.Empty;
            string personaName = chosenSteamAcc != null && !chosenSteamAcc.IsDefaultCurrent ? chosenSteamAcc.PersonaName : string.Empty;
            string steamId64 = chosenSteamAcc != null && !chosenSteamAcc.IsDefaultCurrent ? chosenSteamAcc.SteamId64 : string.Empty;

            int added = 0;
            foreach (var entry in dlg.SelectedEntries)
            {
                if (list.Items.Any(i =>
                        string.Equals(i.Path, entry.LaunchPath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(i.SteamAccountName, accName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var item = new QuickItem
                {
                    Name = entry.Name,
                    Path = entry.LaunchPath,
                    IconPath = entry.IconPath,
                    ItemType = entry.ItemType,
                    SteamAccountName = accName,
                    SteamPersonaName = personaName,
                    SteamId64 = steamId64,
                    Icon = entry.Icon ?? ShellIconService.GetIcon(entry.LaunchPath, entry.ItemType, entry.IconPath)
                };
                list.Items.Add(item);
                added++;
            }

            if (added > 0)
            {
                _saveCallback();
                RefreshItemsView();
                string accSuffix = !string.IsNullOrWhiteSpace(accName) ? $" (Steam: {personaName})" : string.Empty;
                _statusCallback($"Added {added} item(s) to \"{list.Name}\"{accSuffix}");
            }
        }
    }

    private void AddCustom_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null) return;

        var dlg = new QuickItemDialog(existing: null, urlOnlyMode: true) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            var item = dlg.ResultItem;
            item.Icon = ShellIconService.GetIcon(item.Path, item.ItemType, item.IconPath);
            item.BrowserIcon = item.IsUrl && !string.IsNullOrWhiteSpace(item.BrowserPath)
                ? ShellIconService.GetIcon(item.BrowserPath, QuickItemType.App, item.BrowserPath)
                : null;
            list.Items.Add(item);
            _saveCallback();
            RefreshItemsView();
            _statusCallback($"Added URL \"{item.Name}\" to {list.Name}");
        }
    }

    private void AddPathToList(QuickList list, string rawPath)
    {
        string path = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path)) return;

        QuickItemType type;
        string name;

        if (Directory.Exists(path))
        {
            type = QuickItemType.Folder;
            name = Path.GetFileName(path.TrimEnd('\\'));
            if (string.IsNullOrWhiteSpace(name)) name = path;
        }
        else if (path.Contains("://"))
        {
            type = QuickItemType.Url;
            name = path;
        }
        else
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            type = ext is ".exe" or ".lnk" or ".bat" or ".cmd" or ".url"
                ? QuickItemType.App
                : QuickItemType.File;
            name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(path);
        }

        var item = new QuickItem
        {
            Name = name,
            Path = path,
            ItemType = type,
            Icon = ShellIconService.GetIcon(path, type)
        };
        list.Items.Add(item);
        _saveCallback();
        RefreshItemsView();
        _statusCallback($"Added \"{item.Name}\" to {list.Name}");
    }

    private void PickSteamAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not QuickItem item)
            return;

        var accounts = SteamAccountService.DiscoverRememberedAccounts(includeDefaultOption: true);
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkQuickContextMenu"),
            PlacementTarget = btn,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var itemStyle = (Style)FindResource("DarkQuickMenuItem");
        var sepStyle = (Style)FindResource("DarkQuickSeparator");

        var defaultOption = accounts[0];
        var defaultMi = new MenuItem
        {
            Header = defaultOption.DisplayLabel,
            IsChecked = !item.HasSteamAccount,
            Style = itemStyle
        };
        defaultMi.Click += (_, _) =>
        {
            item.SteamAccountName = string.Empty;
            item.SteamPersonaName = string.Empty;
            item.SteamId64 = string.Empty;
            _saveCallback();
            _statusCallback($"\"{item.Name}\" → Current Steam Account (Default)");
        };
        menu.Items.Add(defaultMi);

        if (accounts.Count > 1)
        {
            menu.Items.Add(new Separator { Style = sepStyle });
            for (int i = 1; i < accounts.Count; i++)
            {
                var acc = accounts[i];
                var mi = new MenuItem
                {
                    Header = acc.DisplayLabel,
                    IsChecked = string.Equals(item.SteamAccountName, acc.AccountName, StringComparison.OrdinalIgnoreCase),
                    Style = itemStyle
                };
                mi.Click += (_, _) =>
                {
                    item.SteamAccountName = acc.AccountName;
                    item.SteamPersonaName = acc.PersonaName;
                    item.SteamId64 = acc.SteamId64;
                    _saveCallback();
                    _statusCallback($"\"{item.Name}\" → Steam account \"{acc.ShortDisplayName}\" ({acc.AccountName})");
                };
                menu.Items.Add(mi);
            }
        }
        else
        {
            menu.Items.Add(new Separator { Style = sepStyle });
            menu.Items.Add(new MenuItem
            {
                Header = "No remembered Steam accounts found",
                IsEnabled = false,
                Style = itemStyle
            });
        }

        menu.IsOpen = true;
    }

    private async void LaunchItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isDraggingItem) return;
        if (sender is FrameworkElement fe && fe.Tag is QuickItem item)
        {
            await LaunchItemAsync(item);
        }
    }

    private async Task LaunchItemAsync(QuickItem item)
    {
        try
        {
            if (item.IsSteamGame && item.HasSteamAccount)
            {
                var (success, message) = await SteamAccountService.LaunchSteamGameForAccountAsync(
                    item.Path,
                    item.Arguments,
                    item.SteamAccountName,
                    item.SteamId64,
                    item.SteamPersonaName,
                    item.Name,
                    status => Dispatcher.BeginInvoke(() => _statusCallback(status)));

                _statusCallback(message);
                if (!success)
                {
                    LockMessageDialog.ShowError(Window.GetWindow(this), "Steam Account Switch", message);
                }
                return;
            }

            ProcessStartInfo psi;

            if (item.ItemType == QuickItemType.Url &&
                !string.IsNullOrWhiteSpace(item.BrowserPath) &&
                File.Exists(item.BrowserPath))
            {
                psi = new ProcessStartInfo
                {
                    FileName = item.BrowserPath,
                    Arguments = $"\"{item.Path}\"",
                    UseShellExecute = false
                };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = item.Path,
                    Arguments = item.Arguments ?? string.Empty,
                    UseShellExecute = true
                };

                if (item.ItemType != QuickItemType.Folder && item.ItemType != QuickItemType.Url && File.Exists(item.Path))
                {
                    string? dir = Path.GetDirectoryName(item.Path);
                    if (!string.IsNullOrEmpty(dir))
                        psi.WorkingDirectory = dir;
                }
            }

            Process.Start(psi);
            string suffix = item.ItemType == QuickItemType.Url && !string.IsNullOrWhiteSpace(item.BrowserName)
                ? $" ({item.BrowserName})"
                : string.Empty;
            _statusCallback($"Opened \"{item.Name}\"{suffix}");
        }
        catch (Exception ex)
        {
            LockMessageDialog.ShowError(Window.GetWindow(this), "Launch Error", $"Could not open \"{item.Name}\":\n{ex.Message}");
        }
    }

    private async void OpenAll_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null || list.Items.Count == 0) return;

        if (list.Items.Count > 5)
        {
            var res = System.Windows.MessageBox.Show($"Open all {list.Items.Count} items in \"{list.Name}\"?", "Open All", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
        }

        foreach (var item in list.Items.ToList())
        {
            await LaunchItemAsync(item);
        }
    }

    private static string? ResolveItemFolderPath(QuickItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Path))
            return null;

        // 1. Direct folder
        if (Directory.Exists(item.Path))
            return item.Path;

        // 2. Steam game URI -> resolve real steamapps\common\<game> folder
        if (item.Path.StartsWith("steam://", StringComparison.OrdinalIgnoreCase))
        {
            string? steamDir = DiscoveryService.ResolveSteamGameFolder(item.Path);
            if (!string.IsNullOrEmpty(steamDir))
                return steamDir;

            if (!string.IsNullOrWhiteSpace(item.IconPath) &&
                item.IconPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(item.IconPath))
            {
                return Path.GetDirectoryName(item.IconPath);
            }
            return null;
        }

        // 3. Windows shortcut (.lnk) -> resolve real target app's containing folder
        if (item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(item.Path))
        {
            string? target = DiscoveryService.ResolveShortcutTarget(item.Path);
            if (!string.IsNullOrEmpty(target))
            {
                if (Directory.Exists(target)) return target;
                string? targetDir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir))
                    return targetDir;
            }
        }

        // 4. Local file / app executable -> its containing directory
        if (File.Exists(item.Path))
            return Path.GetDirectoryName(item.Path);

        // 5. Fallback for non-existing local paths with directory component
        if (!item.Path.Contains("://"))
        {
            string? dir = Path.GetDirectoryName(item.Path);
            if (!string.IsNullOrEmpty(dir)) return dir;
        }

        return null;
    }

    private void CopyFolderPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not QuickItem item)
            return;

        string? folderPath = ResolveItemFolderPath(item);
        string toCopy = !string.IsNullOrEmpty(folderPath) ? folderPath : item.Path;

        if (string.IsNullOrWhiteSpace(toCopy))
            return;

        try
        {
            System.Windows.Clipboard.SetText(toCopy);
            _statusCallback($"Copied folder path: {toCopy}");
        }
        catch (Exception ex)
        {
            _statusCallback($"Clipboard error: {ex.Message}");
        }
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is QuickItem item)
        {
            try
            {
                if (Directory.Exists(item.Path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Path}\"") { UseShellExecute = true });
                }
                else if (item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(item.Path))
                {
                    string? target = DiscoveryService.ResolveShortcutTarget(item.Path);
                    if (!string.IsNullOrEmpty(target) && File.Exists(target))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
                    else
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true });
                }
                else if (File.Exists(item.Path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true });
                }
                else
                {
                    string? folder = ResolveItemFolderPath(item);
                    if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
                    }
                }
            }
            catch { }
        }
    }

    private void EditItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is QuickItem item)
        {
            var dlg = new QuickItemDialog(item) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true)
            {
                item.Name = dlg.ResultItem.Name;
                item.Path = dlg.ResultItem.Path;
                item.Arguments = dlg.ResultItem.Arguments;
                item.IconPath = dlg.ResultItem.IconPath;
                item.BrowserPath = dlg.ResultItem.BrowserPath;
                item.BrowserName = dlg.ResultItem.BrowserName;
                item.SteamAccountName = dlg.ResultItem.SteamAccountName;
                item.SteamPersonaName = dlg.ResultItem.SteamPersonaName;
                item.SteamId64 = dlg.ResultItem.SteamId64;
                item.ItemType = dlg.ResultItem.ItemType;
                item.Icon = ShellIconService.GetIcon(item.Path, item.ItemType, item.IconPath);
                item.BrowserIcon = item.IsUrl && !string.IsNullOrWhiteSpace(item.BrowserPath)
                    ? ShellIconService.GetIcon(item.BrowserPath, QuickItemType.App, item.BrowserPath)
                    : null;
                _saveCallback();
                RefreshItemsView();
            }
        }
    }

    private void DeleteItem_Click(object sender, RoutedEventArgs e)
    {
        var list = SelectedList;
        if (list == null) return;

        if (sender is FrameworkElement fe && fe.Tag is QuickItem item)
        {
            list.Items.Remove(item);
            _saveCallback();
            RefreshItemsView();
        }
    }

    private void ItemsArea_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DragItemFormat) || e.Data.GetDataPresent(DragListFormat))
        {
            e.Effects = System.Windows.DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void ItemsArea_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DragItemFormat) || e.Data.GetDataPresent(DragListFormat))
            return;

        var list = SelectedList;
        if (list == null) return;

        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
            {
                foreach (var f in files)
                {
                    AddPathToList(list, f);
                }
            }
        }
    }
}
