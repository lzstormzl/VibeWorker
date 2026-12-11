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
    private QuickItemType _itemType = QuickItemType.Folder;
    private ImageSource? _icon;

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
        set { _path = value; OnPropertyChanged(); }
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

    public QuickItemType ItemType
    {
        get => _itemType;
        set { _itemType = value; OnPropertyChanged(); OnPropertyChanged(nameof(TypeBadge)); }
    }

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
