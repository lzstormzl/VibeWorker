using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace VibeWorkers.Models;

public enum SnapTriggerMode
{
    AutoOnDrag = 0,
    HoldShiftOnDrag = 1,
    AlwaysShowOverlay = 2
}

public enum GroupRaiseScope
{
    AllZonesInLayout = 0,
    SameScreenOnly = 1
}

public class ZoneRect : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "Zone";
    private string _monitorDeviceName = string.Empty;
    private int _x = 100;
    private int _y = 100;
    private int _width = 800;
    private int _height = 600;
    private bool _isPinned = false;
    private string _linkedWindowTitle = string.Empty;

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

    public string MonitorDeviceName
    {
        get => _monitorDeviceName;
        set { _monitorDeviceName = value; OnPropertyChanged(); OnPropertyChanged(nameof(MonitorBadge)); }
    }

    public int X
    {
        get => _x;
        set { _x = value; OnPropertyChanged(); OnPropertyChanged(nameof(BoundsSummary)); }
    }

    public int Y
    {
        get => _y;
        set { _y = value; OnPropertyChanged(); OnPropertyChanged(nameof(BoundsSummary)); }
    }

    public int Width
    {
        get => _width;
        set { _width = Math.Max(120, value); OnPropertyChanged(); OnPropertyChanged(nameof(BoundsSummary)); }
    }

    public int Height
    {
        get => _height;
        set { _height = Math.Max(100, value); OnPropertyChanged(); OnPropertyChanged(nameof(BoundsSummary)); }
    }

    public bool IsPinned
    {
        get => _isPinned;
        set { _isPinned = value; OnPropertyChanged(); }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string BoundsSummary => $"{X}, {Y}  •  {Width} × {Height}";

    [System.Text.Json.Serialization.JsonIgnore]
    public string LinkedWindowTitle
    {
        get => _linkedWindowTitle;
        set
        {
            if (_linkedWindowTitle == value) return;
            _linkedWindowTitle = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLinkedWindow));
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLinkedWindow => !string.IsNullOrWhiteSpace(_linkedWindowTitle);

    [System.Text.Json.Serialization.JsonIgnore]
    public string MonitorBadge
    {
        get
        {
            var monitors = Services.MonitorService.GetMonitors();
            var m = Services.MonitorService.FindMonitorForZone(this, monitors);
            return m != null ? $"SCREEN {m.DisplayNumber}" : "SCREEN 1";
        }
    }

    public bool Contains(int px, int py)
    {
        return px >= X && px <= X + Width && py >= Y && py <= Y + Height;
    }

    public ZoneRect Clone()
    {
        return new ZoneRect
        {
            Id = Id,
            Name = Name,
            MonitorDeviceName = MonitorDeviceName,
            X = X,
            Y = Y,
            Width = Width,
            Height = Height,
            IsPinned = IsPinned
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class ZoneLayoutPreset : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "New Layout";
    private bool _isPinnedLayout;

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

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPinnedLayout
    {
        get => _isPinnedLayout;
        set { _isPinnedLayout = value; OnPropertyChanged(); }
    }

    public ObservableCollection<ZoneRect> Zones { get; set; } = new();

    public ZoneLayoutPreset Clone(string? newName = null)
    {
        var copy = new ZoneLayoutPreset
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = newName ?? $"{Name} (Copy)"
        };
        foreach (var z in Zones)
        {
            var zc = z.Clone();
            zc.Id = Guid.NewGuid().ToString("N")[..8];
            zc.IsPinned = false;
            copy.Zones.Add(zc);
        }
        return copy;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class WorkspaceSettings
{
    public bool SnapEnabled { get; set; } = true;
    public SnapTriggerMode TriggerMode { get; set; } = SnapTriggerMode.AutoOnDrag;
    public bool GroupRaiseOnFocus { get; set; } = true;
    public GroupRaiseScope GroupScope { get; set; } = GroupRaiseScope.AllZonesInLayout;
    public string? ActivePresetId { get; set; }
    public string? PinnedPresetId { get; set; }
    public double OverlayOpacity { get; set; } = 0.55;
    public bool MinimizeToTray { get; set; } = true;
}
