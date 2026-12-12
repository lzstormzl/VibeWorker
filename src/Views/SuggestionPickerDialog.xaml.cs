using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using VibeWorkers.Services;

namespace VibeWorkers.Views;

public enum SuggestionMode
{
    SteamGames,
    InstalledApps
}

public partial class SuggestionPickerDialog : Window
{
    private readonly SuggestionMode _mode;
    private readonly HashSet<string> _existingKeys;
    private List<SuggestedEntry> _allEntries = new();

    public List<SuggestedEntry> SelectedEntries { get; private set; } = new();
    public SteamAccountOption? SelectedSteamAccount =>
        _mode == SuggestionMode.SteamGames ? SteamAccountCombo.SelectedItem as SteamAccountOption : null;

    public SuggestionPickerDialog(SuggestionMode mode, IEnumerable<string> existingPathsInList)
        : this(mode, existingPathsInList.Select(p => (p, string.Empty)), allowSteamAccountSelection: false)
    {
    }

    public SuggestionPickerDialog(
        SuggestionMode mode,
        IEnumerable<(string Path, string SteamAccountName)> existingItemsInList,
        bool allowSteamAccountSelection = true)
    {
        InitializeComponent();
        _mode = mode;
        _existingKeys = new HashSet<string>(
            existingItemsInList.Select(x => MakeDuplicateKey(x.Path, x.SteamAccountName)),
            StringComparer.OrdinalIgnoreCase);

        if (_mode == SuggestionMode.SteamGames)
        {
            Title = "Suggest Steam Games";
            HeaderTitleText.Text = "STEAM GAMES LIBRARY";
            HeaderSubtitleText.Text = allowSteamAccountSelection
                ? "Pick installed Steam games and choose which remembered Steam account launches them."
                : "Installed games detected across all Steam libraries on your PC.";
            SteamAccountBar.Visibility = allowSteamAccountSelection ? Visibility.Visible : Visibility.Collapsed;
            if (allowSteamAccountSelection)
                LoadSteamAccounts();
        }
        else
        {
            Title = "Suggest Installed Apps";
            HeaderTitleText.Text = "INSTALLED APPLICATIONS";
            HeaderSubtitleText.Text = "Software & shortcuts detected on your PC (Start Menu, Desktop, Installed Programs).";
            SteamAccountBar.Visibility = Visibility.Collapsed;
        }

        SourceInitialized += (_, _) => Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle);
        Loaded += OnLoaded;
    }

    private static string MakeDuplicateKey(string path, string? accountName) =>
        $"{path?.Trim() ?? string.Empty}|{(accountName ?? string.Empty).Trim()}";

    private void LoadSteamAccounts()
    {
        string? prevAcc = (SteamAccountCombo.SelectedItem as SteamAccountOption)?.AccountName;
        var accounts = SteamAccountService.DiscoverRememberedAccounts(includeDefaultOption: true);
        SteamAccountCombo.ItemsSource = accounts;
        var match = !string.IsNullOrWhiteSpace(prevAcc)
            ? accounts.FirstOrDefault(a => string.Equals(a.AccountName, prevAcc, StringComparison.OrdinalIgnoreCase))
            : accounts[0];
        SteamAccountCombo.SelectedItem = match ?? accounts[0];
    }

    private void RefreshAlreadyInListFlags()
    {
        string acc = SelectedSteamAccount?.AccountName ?? string.Empty;
        foreach (var entry in _allEntries)
        {
            entry.AlreadyInList = _existingKeys.Contains(MakeDuplicateKey(entry.LaunchPath, acc));
        }
        SuggestionsListBox.Items.Refresh();
    }

    private void SteamAccountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshAlreadyInListFlags();
    }

    private void RefreshSteamAccounts_Click(object sender, RoutedEventArgs e)
    {
        LoadSteamAccounts();
        RefreshAlreadyInListFlags();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SearchBox.Focus();

        var discovered = await Task.Run(() =>
            _mode == SuggestionMode.SteamGames
                ? DiscoveryService.DiscoverSteamGames()
                : DiscoveryService.DiscoverInstalledApps());

        _allEntries = discovered;
        RefreshAlreadyInListFlags();
        ApplyFilter();

        // Extract icons off the UI thread (BitmapSource is Frozen so safe cross-thread)
        _ = Task.Run(() =>
        {
            foreach (var entry in discovered)
            {
                var icon = ShellIconService.GetIcon(entry.LaunchPath, entry.ItemType, entry.IconPath);
                if (icon != null)
                {
                    Dispatcher.BeginInvoke(() => entry.Icon = icon);
                }
            }
        });
    }

    private void ApplyFilter()
    {
        string q = SearchBox.Text.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allEntries
            : _allEntries.Where(x =>
                x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        SuggestionsListBox.ItemsSource = filtered;
        CountBadgeText.Text = $"{filtered.Count} / {_allEntries.Count} found";

        if (_allEntries.Count == 0)
        {
            EmptyStateText.Text = _mode == SuggestionMode.SteamGames
                ? "No installed Steam games found on this PC."
                : "No installed applications detected.";
            EmptyStateText.Visibility = Visibility.Visible;
        }
        else if (filtered.Count == 0)
        {
            EmptyStateText.Text = "No items match your search.";
            EmptyStateText.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyStateText.Visibility = Visibility.Collapsed;
        }

        UpdateSelectedCount();
    }

    private void UpdateSelectedCount()
    {
        int count = _allEntries.Count(x => x.IsSelected);
        AddSelectedBtn.Content = $"+ Add Selected ({count})";
        AddSelectedBtn.IsEnabled = count > 0;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ItemCheck_Changed(object sender, RoutedEventArgs e) => UpdateSelectedCount();

    private void RowBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && sender is FrameworkElement fe && fe.DataContext is SuggestedEntry entry)
        {
            // Ignore clicks directly on the CheckBox itself (it toggles on its own)
            if (e.OriginalSource is DependencyObject d && IsDescendantOfCheckBox(d))
                return;

            entry.IsSelected = !entry.IsSelected;
            UpdateSelectedCount();
        }
    }

    private static bool IsDescendantOfCheckBox(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.CheckBox) return true;
            d = System.Windows.Media.VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void SuggestionsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SuggestionsListBox.SelectedItem is SuggestedEntry entry)
        {
            entry.IsSelected = true;
            SelectedEntries = _allEntries.Where(x => x.IsSelected).ToList();
            DialogResult = true;
            Close();
        }
    }

    private void AddSelected_Click(object sender, RoutedEventArgs e)
    {
        SelectedEntries = _allEntries.Where(x => x.IsSelected).ToList();
        if (SelectedEntries.Count == 0) return;
        DialogResult = true;
        Close();
    }
}
