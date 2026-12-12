using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace VibeWorkers.Models;

public enum QuickItemType
{
    Folder = 0,
    App = 1,
    File = 2,
    Url = 3
}

public class QuickItem : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = string.Empty;
    private string _path = string.Empty;
    private string _arguments = string.Empty;
    private string _iconPath = string.Empty;
    private string _browserPath = string.Empty;
    private string _browserName = string.Empty;
    private string _steamAccountName = string.Empty;
    private string _steamPersonaName = string.Empty;
    private string _steamId64 = string.Empty;
    private QuickItemType _itemType = QuickItemType.Folder;
    private ImageSource? _icon;
    private ImageSource? _browserIcon;

    public string Id
    {
        get => _id;
        set { _id = value; OnPropertyChanged(); }
    }

    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public string Path
    {
        get => _path;
        set
        {
            _path = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TypeBadge));
            OnPropertyChanged(nameof(IsSteamGame));
        }
    }

    public string Arguments
    {
        get => _arguments;
        set { _arguments = value; OnPropertyChanged(); }
    }

    public string IconPath
    {
        get => _iconPath;
        set { _iconPath = value; OnPropertyChanged(); }
    }

    public string BrowserPath
    {
        get => _browserPath;
        set { _browserPath = value; OnPropertyChanged(); OnPropertyChanged(nameof(TypeBadge)); }
    }

    public string BrowserName
    {
        get => _browserName;
        set { _browserName = value; OnPropertyChanged(); OnPropertyChanged(nameof(TypeBadge)); }
    }

    public string SteamAccountName
    {
        get => _steamAccountName;
        set
        {
            _steamAccountName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSteamAccount));
            OnPropertyChanged(nameof(SteamAccountShortName));
            OnPropertyChanged(nameof(SteamAccountDisplay));
        }
    }

    public string SteamPersonaName
    {
        get => _steamPersonaName;
        set
        {
            _steamPersonaName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SteamAccountShortName));
            OnPropertyChanged(nameof(SteamAccountDisplay));
        }
    }

    public string SteamId64
    {
        get => _steamId64;
        set { _steamId64 = value; OnPropertyChanged(); }
    }

    public QuickItemType ItemType
    {
        get => _itemType;
        set
        {
            _itemType = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TypeBadge));
            OnPropertyChanged(nameof(IsSteamGame));
            OnPropertyChanged(nameof(IsUrl));
            OnPropertyChanged(nameof(HasBrowserIcon));
        }
    }

    [JsonIgnore]
    public bool IsUrl => ItemType == QuickItemType.Url;

    [JsonIgnore]
    public bool HasBrowserIcon => IsUrl && _browserIcon != null;

    [JsonIgnore]
    public bool IsSteamGame => ItemType == QuickItemType.App &&
                               Path.StartsWith("steam://", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool HasSteamAccount => !string.IsNullOrWhiteSpace(SteamAccountName);

    [JsonIgnore]
    public string SteamAccountShortName => string.IsNullOrWhiteSpace(SteamAccountName)
        ? "Current Acc"
        : (!string.IsNullOrWhiteSpace(SteamPersonaName) ? SteamPersonaName : SteamAccountName);

    [JsonIgnore]
    public string SteamAccountDisplay => string.IsNullOrWhiteSpace(SteamAccountName)
        ? "Current Steam Account (Default)"
        : (!string.IsNullOrWhiteSpace(SteamPersonaName) &&
           !string.Equals(SteamPersonaName, SteamAccountName, StringComparison.OrdinalIgnoreCase)
            ? $"{SteamPersonaName} ({SteamAccountName})"
            : SteamAccountName);

    [JsonIgnore]
    public string TypeBadge => ItemType switch
    {
        QuickItemType.Folder => "FOLDER",
        QuickItemType.App => Path.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) ? "STEAM GAME" : "APP / GAME",
        QuickItemType.Url => string.IsNullOrWhiteSpace(BrowserName) ? "URL" : $"URL  •  {BrowserName.ToUpperInvariant()}",
        _ => "FILE"
    };

    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public ImageSource? BrowserIcon
    {
        get => _browserIcon;
        set
        {
            _browserIcon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasBrowserIcon));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class QuickList : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "New List";
    private string _description = string.Empty;

    public string Id
    {
        get => _id;
        set { _id = value; OnPropertyChanged(); }
    }

    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public string Description
    {
        get => _description;
        set { _description = value; OnPropertyChanged(); }
    }

    public ObservableCollection<QuickItem> Items { get; set; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
