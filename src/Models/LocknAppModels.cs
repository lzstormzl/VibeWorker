using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace VibeWorkers.Models;

public enum LockTargetType
{
    App = 0,
    Folder = 1
}

public class LockItemConfig : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _path = string.Empty;
    private LockTargetType _type = LockTargetType.App;
    private int _durationMinutes = 60;
    private string _displayName = string.Empty;
    private string _iconPath = string.Empty;
    private ImageSource? _icon;

    public string Id
    {
        get => _id;
        set { _id = value; OnPropertyChanged(); }
    }

    public string Path
    {
        get => _path;
        set { _path = value; OnPropertyChanged(); }
    }

    public LockTargetType Type
    {
        get => _type;
        set
        {
            _type = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TypeBadge));
            OnPropertyChanged(nameof(IsFolder));
        }
    }

    public int DurationMinutes
    {
        get => _durationMinutes;
        set
        {
            int clamped = Math.Clamp(value, 1, 240);
            if (_durationMinutes != clamped)
            {
                _durationMinutes = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Hours));
                OnPropertyChanged(nameof(Minutes));
                OnPropertyChanged(nameof(HoursDisplay));
                OnPropertyChanged(nameof(MinutesDisplay));
            }
        }
    }

    public string DisplayName
    {
        get => _displayName;
        set { _displayName = value; OnPropertyChanged(); }
    }

    public string IconPath
    {
        get => _iconPath;
        set { _iconPath = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public int Hours => _durationMinutes / 60;

    [JsonIgnore]
    public int Minutes => _durationMinutes % 60;

    [JsonIgnore]
    public string HoursDisplay => $"{Hours}h";

    [JsonIgnore]
    public string MinutesDisplay => $"{Minutes:00}m";

    [JsonIgnore]
    public bool IsFolder => _type == LockTargetType.Folder;

    [JsonIgnore]
    public string TypeBadge => _type == LockTargetType.Folder ? "FOLDER" : "APP";

    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    public void AdjustHours(int delta)
    {
        int newH = Math.Clamp(Hours + delta, 0, 4);
        int newM = newH >= 4 ? 0 : Minutes;
        if (newH == 0 && newM == 0) newM = 1;
        DurationMinutes = newH * 60 + newM;
    }

    public void AdjustMinutes(int delta)
    {
        if (Hours >= 4 && delta > 0) return;
        int total = Math.Clamp(DurationMinutes + delta, 1, 240);
        DurationMinutes = total;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class LockListProfile : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N")[..8];
    private string _name = "List 1";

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

    public ObservableCollection<LockItemConfig> Items { get; set; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class LocknAppSettings
{
    public string SenderEmail { get; set; } = "stormspirit0530@gmail.com";
    public string EncryptedAppPassword { get; set; } = string.Empty;
    public string RecoveryEmail { get; set; } = string.Empty;
    public bool ResumeOnReboot { get; set; } = true;
    public string SelectedListId { get; set; } = string.Empty;
    public ObservableCollection<LockListProfile> Lists { get; set; } = new();
}

public class ActiveLockItem : INotifyPropertyChanged
{
    private bool _isUnlocked;
    private string _countdownText = "00:00:00";
    private string _statusText = "LOCKED";
    private double _progressPercent = 100.0;
    private bool _isLowTime;
    private ImageSource? _icon;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Path { get; set; } = string.Empty;
    public LockTargetType Type { get; set; } = LockTargetType.App;
    public string DisplayName { get; set; } = string.Empty;
    public string IconPath { get; set; } = string.Empty;
    public long LockedAtUtcTicks { get; set; }
    public long UnlockAtUtcTicks { get; set; }
    public bool AclApplied { get; set; }

    public bool IsUnlocked
    {
        get => _isUnlocked;
        set
        {
            if (_isUnlocked != value)
            {
                _isUnlocked = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public DateTime LockedAtUtc
    {
        get => new(LockedAtUtcTicks, DateTimeKind.Utc);
        set => LockedAtUtcTicks = value.Ticks;
    }

    [JsonIgnore]
    public DateTime UnlockAtUtc
    {
        get => new(UnlockAtUtcTicks, DateTimeKind.Utc);
        set => UnlockAtUtcTicks = value.Ticks;
    }

    [JsonIgnore]
    public TimeSpan TotalDuration
    {
        get
        {
            var ts = UnlockAtUtc - LockedAtUtc;
            return ts.TotalSeconds > 0 ? ts : TimeSpan.FromSeconds(1);
        }
    }

    [JsonIgnore]
    public TimeSpan Remaining
    {
        get
        {
            if (IsUnlocked) return TimeSpan.Zero;
            var rem = UnlockAtUtc - DateTime.UtcNow;
            return rem.TotalSeconds > 0 ? rem : TimeSpan.Zero;
        }
    }

    [JsonIgnore]
    public string TypeBadge => Type == LockTargetType.Folder ? "FOLDER" : "APP";

    [JsonIgnore]
    public string CountdownText
    {
        get => _countdownText;
        set { if (_countdownText != value) { _countdownText = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public string StatusText
    {
        get => _statusText;
        set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public double ProgressPercent
    {
        get => _progressPercent;
        set { if (Math.Abs(_progressPercent - value) > 0.1) { _progressPercent = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public bool IsLowTime
    {
        get => _isLowTime;
        set { if (_isLowTime != value) { _isLowTime = value; OnPropertyChanged(); } }
    }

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

public class LockSession
{
    public string ListName { get; set; } = string.Empty;
    public string SenderEmail { get; set; } = "stormspirit0530@gmail.com";
    public string RecoveryEmail { get; set; } = string.Empty;
    public bool ResumeOnReboot { get; set; } = true;
    public List<ActiveLockItem> Items { get; set; } = new();
}
