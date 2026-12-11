using System.IO;
using System.Text.Json;
using VibeWorkers.Models;
using Forms = System.Windows.Forms;

namespace VibeWorkers.Services;

public class DataService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string DataFilePath { get; }

    public DataService()
    {
        var baseDir = AppContext.BaseDirectory;
        var dataDir = Path.Combine(baseDir, "data");
        Directory.CreateDirectory(dataDir);
        DataFilePath = Path.Combine(dataDir, "vibeworkers_data.json");

        // Auto-migrate legacy vibework_data.json if present
        var legacyPath = Path.Combine(dataDir, "vibework_data.json");
        if (!File.Exists(DataFilePath) && File.Exists(legacyPath))
        {
            try { File.Copy(legacyPath, DataFilePath, false); } catch { }
        }
    }

    public AppData Load()
    {
        try
        {
            if (File.Exists(DataFilePath))
            {
                var json = File.ReadAllText(DataFilePath);
                var data = JsonSerializer.Deserialize<AppData>(json, JsonOptions);
                if (data != null)
                {
                    EnsureDefaults(data);
                    return data;
                }
            }
        }
        catch
        {
            // Fall through to default initialization
        }

        var fresh = CreateDefaultData();
        Save(fresh);
        return fresh;
    }

    public void Save(AppData data)
    {
        try
        {
            var dir = Path.GetDirectoryName(DataFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(DataFilePath, json);
        }
        catch
        {
            // Ignore transient IO failures
        }
    }

    private static void EnsureDefaults(AppData data)
    {
        if (data.ZonePresets.Count == 0)
        {
            foreach (var preset in CreateDefaultPresets())
                data.ZonePresets.Add(preset);
        }

        if (string.IsNullOrEmpty(data.WorkspaceSettings.ActivePresetId) ||
            !data.ZonePresets.Any(p => p.Id == data.WorkspaceSettings.ActivePresetId))
        {
            data.WorkspaceSettings.ActivePresetId = data.ZonePresets[0].Id;
        }

        // Enforce single global pin invariant: only zones inside PinnedPresetId can be pinned
        string? pinnedId = data.WorkspaceSettings.PinnedPresetId;
        bool validPinnedPresetHasZones = false;
        foreach (var preset in data.ZonePresets)
        {
            bool isTarget = !string.IsNullOrEmpty(pinnedId) &&
                            string.Equals(preset.Id, pinnedId, StringComparison.OrdinalIgnoreCase);
            if (!isTarget)
            {
                foreach (var z in preset.Zones)
                    z.IsPinned = false;
            }
            else if (preset.Zones.Any(z => z.IsPinned))
            {
                validPinnedPresetHasZones = true;
            }
        }
        if (!validPinnedPresetHasZones)
        {
            data.WorkspaceSettings.PinnedPresetId = null;
        }

        if (data.QuickLists.Count == 0)
        {
            foreach (var list in CreateDefaultLists())
                data.QuickLists.Add(list);
        }

        EnsureLocknAppDefaults(data);
        EnsureModuleOrderDefaults(data);
    }

    private static void EnsureModuleOrderDefaults(AppData data)
    {
        string[] defaultOrder = { "WorkspaceZones", "QuickLists", "LockApps" };
        data.ModuleOrder ??= new List<string>();
        var cleaned = new List<string>();
        foreach (var id in data.ModuleOrder)
        {
            if (defaultOrder.Contains(id, StringComparer.OrdinalIgnoreCase) &&
                !cleaned.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                cleaned.Add(defaultOrder.First(d => d.Equals(id, StringComparison.OrdinalIgnoreCase)));
            }
        }
        foreach (var id in defaultOrder)
        {
            if (!cleaned.Contains(id, StringComparer.OrdinalIgnoreCase))
                cleaned.Add(id);
        }
        data.ModuleOrder = cleaned;
    }

    private static void EnsureLocknAppDefaults(AppData data)
    {
        data.LocknApp ??= new LocknAppSettings();

        // Seamless 1-time migration from standalone D:\_Tool\LocknApp\data\config.json if present
        if (data.LocknApp.Lists.Count == 0 && string.IsNullOrEmpty(data.LocknApp.RecoveryEmail))
        {
            TryMigrateLegacyLocknAppConfig(data.LocknApp);
        }

        if (string.IsNullOrWhiteSpace(data.LocknApp.SenderEmail))
        {
            data.LocknApp.SenderEmail = "stormspirit0530@gmail.com";
        }

        if (data.LocknApp.Lists.Count == 0)
        {
            data.LocknApp.Lists.Add(new LockListProfile { Name = "List 1" });
            data.LocknApp.Lists.Add(new LockListProfile { Name = "List 2" });
        }

        if (string.IsNullOrEmpty(data.LocknApp.SelectedListId) ||
            !data.LocknApp.Lists.Any(l => l.Id == data.LocknApp.SelectedListId))
        {
            data.LocknApp.SelectedListId = data.LocknApp.Lists[0].Id;
        }
    }

    private static void TryMigrateLegacyLocknAppConfig(LocknAppSettings target)
    {
        try
        {
            string legacyPath = @"D:\_Tool\LocknApp\data\config.json";
            if (!File.Exists(legacyPath)) return;

            string json = File.ReadAllText(legacyPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("SenderEmail", out var se) && !string.IsNullOrWhiteSpace(se.GetString()))
                target.SenderEmail = se.GetString()!;
            if (root.TryGetProperty("EncryptedAppPassword", out var ep) && !string.IsNullOrWhiteSpace(ep.GetString()))
                target.EncryptedAppPassword = ep.GetString()!;
            if (root.TryGetProperty("RecoveryEmail", out var re) && !string.IsNullOrWhiteSpace(re.GetString()))
                target.RecoveryEmail = re.GetString()!;
            if (root.TryGetProperty("ResumeOnReboot", out var rr) && rr.ValueKind is JsonValueKind.True or JsonValueKind.False)
                target.ResumeOnReboot = rr.GetBoolean();

            if (root.TryGetProperty("Lists", out var listsEl) && listsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var lEl in listsEl.EnumerateArray())
                {
                    var profile = new LockListProfile
                    {
                        Name = lEl.TryGetProperty("Name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString())
                            ? nEl.GetString()!
                            : "List"
                    };

                    if (lEl.TryGetProperty("Items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var it in itemsEl.EnumerateArray())
                        {
                            string p = it.TryGetProperty("Path", out var pEl) ? (pEl.GetString() ?? "") : "";
                            if (string.IsNullOrWhiteSpace(p)) continue;

                            int typeInt = it.TryGetProperty("Type", out var tEl) && tEl.TryGetInt32(out int ti) ? ti : 0;
                            int dur = it.TryGetProperty("DurationMinutes", out var dEl) && dEl.TryGetInt32(out int dm) ? dm : 60;
                            string disp = it.TryGetProperty("DisplayName", out var dnEl) ? (dnEl.GetString() ?? "") : "";

                            profile.Items.Add(new LockItemConfig
                            {
                                Path = p,
                                Type = typeInt == 1 ? LockTargetType.Folder : LockTargetType.App,
                                DurationMinutes = Math.Clamp(dur, 1, 240),
                                DisplayName = string.IsNullOrWhiteSpace(disp) ? Path.GetFileName(p) : disp
                            });
                        }
                    }

                    target.Lists.Add(profile);
                }
            }
            else if (root.TryGetProperty("SavedItems", out var savedEl) && savedEl.ValueKind == JsonValueKind.Array)
            {
                var list1 = new LockListProfile { Name = "List 1" };
                foreach (var it in savedEl.EnumerateArray())
                {
                    string p = it.TryGetProperty("Path", out var pEl) ? (pEl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    int typeInt = it.TryGetProperty("Type", out var tEl) && tEl.TryGetInt32(out int ti) ? ti : 0;
                    int dur = it.TryGetProperty("DurationMinutes", out var dEl) && dEl.TryGetInt32(out int dm) ? dm : 60;
                    string disp = it.TryGetProperty("DisplayName", out var dnEl) ? (dnEl.GetString() ?? "") : "";

                    list1.Items.Add(new LockItemConfig
                    {
                        Path = p,
                        Type = typeInt == 1 ? LockTargetType.Folder : LockTargetType.App,
                        DurationMinutes = Math.Clamp(dur, 1, 240),
                        DisplayName = string.IsNullOrWhiteSpace(disp) ? Path.GetFileName(p) : disp
                    });
                }
                if (list1.Items.Count > 0)
                {
                    target.Lists.Add(list1);
                    target.Lists.Add(new LockListProfile { Name = "List 2" });
                }
            }
        }
        catch { }
    }

    private static AppData CreateDefaultData()
    {
        var data = new AppData();
        foreach (var preset in CreateDefaultPresets())
            data.ZonePresets.Add(preset);
        data.WorkspaceSettings.ActivePresetId = data.ZonePresets[0].Id;

        foreach (var list in CreateDefaultLists())
            data.QuickLists.Add(list);

        EnsureLocknAppDefaults(data);
        EnsureModuleOrderDefaults(data);
        return data;
    }

    public static List<ZoneLayoutPreset> CreateDefaultPresets()
    {
        var monitors = MonitorService.GetMonitors();
        var primary = monitors.FirstOrDefault(m => m.IsPrimary)
                      ?? monitors.FirstOrDefault()
                      ?? new DisplayScreenInfo
                      {
                          DisplayNumber = 1,
                          DeviceName = @"\\.\DISPLAY1",
                          IsPrimary = true,
                          Bounds = new System.Drawing.Rectangle(0, 0, 1920, 1080),
                          WorkingArea = new System.Drawing.Rectangle(0, 0, 1920, 1040)
                      };

        var studio = new ZoneLayoutPreset { Name = "3-Zone Studio" };
        foreach (var z in MonitorService.CreateTemplateForMonitor(1, primary))
            studio.Zones.Add(z);

        var split2 = new ZoneLayoutPreset { Name = "2-Column Split" };
        foreach (var z in MonitorService.CreateTemplateForMonitor(2, primary))
            split2.Zones.Add(z);

        var dev3 = new ZoneLayoutPreset { Name = "Main + 2 Side" };
        foreach (var z in MonitorService.CreateTemplateForMonitor(5, primary))
            dev3.Zones.Add(z);

        return new List<ZoneLayoutPreset> { studio, split2, dev3 };
    }

    private static List<QuickList> CreateDefaultLists()
    {
        var work = new QuickList
        {
            Name = "Work & Tools",
            Description = "Frequently used work folders and apps"
        };
        work.Items.Add(new QuickItem
        {
            Name = "Desktop",
            Path = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            ItemType = QuickItemType.Folder
        });
        work.Items.Add(new QuickItem
        {
            Name = "Documents",
            Path = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ItemType = QuickItemType.Folder
        });

        var games = new QuickList
        {
            Name = "Games & Media",
            Description = "Quick launch games and entertainment"
        };

        return new List<QuickList> { work, games };
    }
}
