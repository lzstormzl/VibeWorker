using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using VibeWorkers.Models;
using VibeWorkers.Services;
using Forms = System.Windows.Forms;
using Win32 = Microsoft.Win32;

namespace VibeWorkers.Views;

public partial class QuickItemDialog : Window
{
    private readonly bool _urlOnlyMode;
    private readonly List<DiscoveryService.BrowserOption> _browsers;
    private List<SteamAccountOption> _steamAccounts = new();

    public QuickItem ResultItem { get; private set; }

    public QuickItemDialog(QuickItem? existing = null, bool urlOnlyMode = false)
    {
        InitializeComponent();

        _urlOnlyMode = urlOnlyMode || (existing != null && existing.ItemType == QuickItemType.Url);
        Title = _urlOnlyMode
            ? (existing == null ? "Add URL" : "Edit URL")
            : (existing == null ? "Add Item to List" : "Edit Item");

        SourceInitialized += (_, _) => Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle);

        ResultItem = existing != null
            ? new QuickItem
            {
                Id = existing.Id,
                Name = existing.Name,
                Path = existing.Path,
                Arguments = existing.Arguments,
                IconPath = existing.IconPath,
                BrowserPath = existing.BrowserPath,
                BrowserName = existing.BrowserName,
                SteamAccountName = existing.SteamAccountName,
                SteamPersonaName = existing.SteamPersonaName,
                SteamId64 = existing.SteamId64,
                ItemType = existing.ItemType
            }
            : new QuickItem { ItemType = _urlOnlyMode ? QuickItemType.Url : QuickItemType.Folder };

        _browsers = DiscoveryService.DiscoverInstalledBrowsers();
        if (!string.IsNullOrWhiteSpace(ResultItem.BrowserPath) &&
            !_browsers.Any(b => string.Equals(b.ExecutablePath, ResultItem.BrowserPath, StringComparison.OrdinalIgnoreCase)))
        {
            string label = !string.IsNullOrWhiteSpace(ResultItem.BrowserName)
                ? ResultItem.BrowserName
                : Path.GetFileNameWithoutExtension(ResultItem.BrowserPath);
            _browsers.Add(new DiscoveryService.BrowserOption
            {
                Name = label,
                ExecutablePath = ResultItem.BrowserPath
            });
        }

        BrowserCombo.ItemsSource = _browsers;
        var matchedBrowser = _browsers.FirstOrDefault(b =>
            string.Equals(b.ExecutablePath, ResultItem.BrowserPath, StringComparison.OrdinalIgnoreCase))
            ?? _browsers[0];
        BrowserCombo.SelectedItem = matchedBrowser;

        LoadSteamAccounts(ResultItem.SteamAccountName, ResultItem.SteamPersonaName, ResultItem.SteamId64);

        NameBox.Text = ResultItem.Name;
        PathBox.Text = ResultItem.Path;
        ArgsBox.Text = ResultItem.Arguments;
        TypeCombo.SelectedIndex = (int)ResultItem.ItemType;

        ApplyModeVisibility();

        Loaded += (_, _) =>
        {
            if (_urlOnlyMode && existing == null) PathBox.Focus();
            else NameBox.Focus();
        };
    }

    private void LoadSteamAccounts(string? selectedAccountName, string? selectedPersonaName, string? selectedSteamId64)
    {
        _steamAccounts = SteamAccountService.DiscoverRememberedAccounts(includeDefaultOption: true);
        if (!string.IsNullOrWhiteSpace(selectedAccountName) &&
            !_steamAccounts.Any(a => string.Equals(a.AccountName, selectedAccountName, StringComparison.OrdinalIgnoreCase)))
        {
            _steamAccounts.Add(new SteamAccountOption
            {
                AccountName = selectedAccountName,
                PersonaName = string.IsNullOrWhiteSpace(selectedPersonaName) ? selectedAccountName : selectedPersonaName,
                SteamId64 = selectedSteamId64 ?? string.Empty,
                RememberPassword = true
            });
        }

        SteamAccountCombo.ItemsSource = _steamAccounts;
        var matched = !string.IsNullOrWhiteSpace(selectedAccountName)
            ? _steamAccounts.FirstOrDefault(a => string.Equals(a.AccountName, selectedAccountName, StringComparison.OrdinalIgnoreCase))
            : _steamAccounts[0];
        SteamAccountCombo.SelectedItem = matched ?? _steamAccounts[0];
    }

    private void ApplyModeVisibility()
    {
        if (_urlOnlyMode)
        {
            PathLabel.Text = "URL (e.g. https://youtube.com, https://docs.google.com...)";
            BrowseButtonsPanel.Visibility = Visibility.Collapsed;
            TypeAndArgsGrid.Visibility = Visibility.Collapsed;
            BrowserPanel.Visibility = Visibility.Visible;
            SteamAccountPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            bool isUrlSelected = TypeCombo.SelectedIndex == (int)QuickItemType.Url;
            bool isSteamUri = PathBox.Text.Trim().StartsWith("steam://", StringComparison.OrdinalIgnoreCase);
            PathLabel.Text = isUrlSelected
                ? "URL (https://...)"
                : "Path (Folder, .exe, .lnk, steam://...)";
            BrowseButtonsPanel.Visibility = isUrlSelected ? Visibility.Collapsed : Visibility.Visible;
            TypeAndArgsGrid.Visibility = Visibility.Visible;
            BrowserPanel.Visibility = isUrlSelected ? Visibility.Visible : Visibility.Collapsed;
            SteamAccountPanel.Visibility = !isUrlSelected && isSteamUri ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void PathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyModeVisibility();
    }

    private void RefreshSteamAccounts_Click(object sender, RoutedEventArgs e)
    {
        var cur = SteamAccountCombo.SelectedItem as SteamAccountOption;
        LoadSteamAccounts(cur?.AccountName, cur?.PersonaName, cur?.SteamId64);
    }

    private void TypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyModeVisibility();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "Select a folder",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            PathBox.Text = dlg.SelectedPath;
            TypeCombo.SelectedIndex = (int)QuickItemType.Folder;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                NameBox.Text = Path.GetFileName(dlg.SelectedPath.TrimEnd('\\')) is { Length: > 0 } n
                    ? n
                    : dlg.SelectedPath;
            }
        }
    }

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Win32.OpenFileDialog
        {
            Title = "Select App, Game, Shortcut, or File",
            Filter = "Apps & Shortcuts (*.exe;*.lnk;*.bat;*.cmd;*.url)|*.exe;*.lnk;*.bat;*.cmd;*.url|All Files (*.*)|*.*",
            DereferenceLinks = false
        };
        if (dlg.ShowDialog() == true)
        {
            PathBox.Text = dlg.FileName;
            string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            TypeCombo.SelectedIndex = ext is ".exe" or ".lnk" or ".bat" or ".cmd" or ".url"
                ? (int)QuickItemType.App
                : (int)QuickItemType.File;

            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                NameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
            }
        }
    }

    private void BrowseBrowser_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Win32.OpenFileDialog
        {
            Title = "Select Browser Executable (.exe)",
            Filter = "Browser Executable (*.exe)|*.exe|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true && File.Exists(dlg.FileName))
        {
            var existing = _browsers.FirstOrDefault(b =>
                string.Equals(b.ExecutablePath, dlg.FileName, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new DiscoveryService.BrowserOption
                {
                    Name = Path.GetFileNameWithoutExtension(dlg.FileName),
                    ExecutablePath = dlg.FileName
                };
                _browsers.Add(existing);
                BrowserCombo.Items.Refresh();
            }
            BrowserCombo.SelectedItem = existing;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string path = PathBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
        {
            LockMessageDialog.ShowWarning(this, "Missing Input", _urlOnlyMode ? "Please enter a URL." : "Please enter a path or URL.");
            PathBox.Focus();
            return;
        }

        QuickItemType finalType = _urlOnlyMode
            ? QuickItemType.Url
            : (QuickItemType)Math.Max(0, TypeCombo.SelectedIndex);

        if (finalType == QuickItemType.Url)
        {
            if (!path.Contains("://"))
            {
                path = "https://" + path;
            }
        }

        string name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            if (finalType == QuickItemType.Url && Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                name = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            }
            else
            {
                name = Path.GetFileNameWithoutExtension(path.TrimEnd('\\'));
                if (string.IsNullOrWhiteSpace(name)) name = path;
            }
        }

        ResultItem.Name = name;
        ResultItem.Path = path;
        ResultItem.ItemType = finalType;

        if (finalType == QuickItemType.Url)
        {
            ResultItem.Arguments = string.Empty;
            ResultItem.SteamAccountName = string.Empty;
            ResultItem.SteamPersonaName = string.Empty;
            ResultItem.SteamId64 = string.Empty;
            var chosen = BrowserCombo.SelectedItem as DiscoveryService.BrowserOption;
            if (chosen != null && !string.IsNullOrWhiteSpace(chosen.ExecutablePath))
            {
                ResultItem.BrowserPath = chosen.ExecutablePath;
                ResultItem.BrowserName = chosen.Name;
                ResultItem.IconPath = chosen.ExecutablePath;
            }
            else
            {
                ResultItem.BrowserPath = string.Empty;
                ResultItem.BrowserName = string.Empty;
                ResultItem.IconPath = string.Empty;
            }
        }
        else
        {
            ResultItem.Arguments = ArgsBox.Text.Trim();
            ResultItem.BrowserPath = string.Empty;
            ResultItem.BrowserName = string.Empty;

            if (path.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) &&
                SteamAccountCombo.SelectedItem is SteamAccountOption chosenAcc &&
                !chosenAcc.IsDefaultCurrent)
            {
                ResultItem.SteamAccountName = chosenAcc.AccountName;
                ResultItem.SteamPersonaName = chosenAcc.PersonaName;
                ResultItem.SteamId64 = chosenAcc.SteamId64;
            }
            else
            {
                ResultItem.SteamAccountName = string.Empty;
                ResultItem.SteamPersonaName = string.Empty;
                ResultItem.SteamId64 = string.Empty;
            }
        }

        DialogResult = true;
        Close();
    }
}
