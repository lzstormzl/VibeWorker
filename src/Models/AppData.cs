using System.Collections.ObjectModel;

namespace VibeWorkers.Models;

public class AppData
{
    public WorkspaceSettings WorkspaceSettings { get; set; } = new();
    public ObservableCollection<ZoneLayoutPreset> ZonePresets { get; set; } = new();
    public ObservableCollection<QuickList> QuickLists { get; set; } = new();
    public LocknAppSettings LocknApp { get; set; } = new();
    public List<string> ModuleOrder { get; set; } = new();
}
