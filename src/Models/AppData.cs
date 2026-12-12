using System.Collections.ObjectModel;

namespace VibeWorkers.Models;

public class AppOverlayButtonSettings
{
    public bool Enabled { get; set; } = true;
    public double Opacity { get; set; } = 0.60;
    public string MonitorDeviceName { get; set; } = string.Empty;
    public OverlayButtonPosition? Position { get; set; }
}

public class AppData
{
    public WorkspaceSettings WorkspaceSettings { get; set; } = new();
    public AppOverlayButtonSettings AppOverlayButton { get; set; } = new();
    public ObservableCollection<ZoneLayoutPreset> ZonePresets { get; set; } = new();
    public ObservableCollection<QuickList> QuickLists { get; set; } = new();
    public LocknAppSettings LocknApp { get; set; } = new();
    public List<string> ModuleOrder { get; set; } = new();
}
