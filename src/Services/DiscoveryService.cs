using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Microsoft.Win32;
using VibeWorkers.Models;

namespace VibeWorkers.Services;

public class SuggestedEntry : INotifyPropertyChanged
{
    private bool _isSelected;
    private ImageSource? _icon;

    public string Name { get; init; } = string.Empty;
    public string LaunchPath { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string IconPath { get; init; } = string.Empty;
    public QuickItemType ItemType { get; init; } = QuickItemType.App;
    public bool AlreadyInList { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    public ImageSource? Icon
    {
        get => _icon;
        set { _icon = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class DiscoveryService
{
    private static readonly Regex VdfPathRegex = new("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AcfKeyValRegex = new("\"([^\"]+)\"\\s+\"([^\"]*)\"", RegexOptions.Compiled);

    private static readonly string[] IgnoredAppKeywords =
    {
        "uninstall", "unins000", "readme", "release notes", "documentation", "manual",
        "license", "help", "website", "visit ", "check for updates", "redistributable",
        "repair", "setup", "updater", "crash", "sdk ", "runtime"
    };

    private static readonly string[] IgnoredSteamNames =
    {
        "Steamworks Common Redistributables",
        "Proton ",
        "Steam Linux Runtime"
    };

    public static List<SuggestedEntry> DiscoverSteamGames()
    {
        var results = new List<SuggestedEntry>();
        var seenAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? steamRoot = FindSteamRoot();
        var libraryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(steamRoot) && Directory.Exists(steamRoot))
        {
            libraryRoots.Add(steamRoot);

            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                try
                {
                    string content = File.ReadAllText(vdfPath);
                    foreach (Match m in VdfPathRegex.Matches(content))
                    {
                        string libPath = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
                        if (Directory.Exists(libPath))
                            libraryRoots.Add(libPath);
                    }
                }
                catch { }
            }
        }

        // Also scan common Steam library locations on every fixed drive as extra fallback
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
            string[] candidates =
            {
                Path.Combine(drive.Name, "SteamLibrary"),
                Path.Combine(drive.Name, "Steam"),
                Path.Combine(drive.Name, "Software", "Steam"),
                Path.Combine(drive.Name, "Games", "Steam"),
                Path.Combine(drive.Name, "Program Files (x86)", "Steam")
            };
            foreach (var c in candidates)
            {
                if (Directory.Exists(Path.Combine(c, "steamapps")))
                    libraryRoots.Add(c);
            }
        }

        string steamExeFallback = !string.IsNullOrEmpty(steamRoot)
            ? Path.Combine(steamRoot, "steam.exe")
            : string.Empty;

        foreach (var lib in libraryRoots)
        {
            string steamAppsDir = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(steamAppsDir)) continue;

            IEnumerable<string> manifests;
            try
            {
                manifests = Directory.EnumerateFiles(steamAppsDir, "appmanifest_*.acf");
            }
            catch
            {
                continue;
            }

            foreach (var acf in manifests)
            {
                try
                {
                    string text = File.ReadAllText(acf);
                    string appId = string.Empty, name = string.Empty, installDir = string.Empty;

                    foreach (Match m in AcfKeyValRegex.Matches(text))
                    {
                        string key = m.Groups[1].Value;
                        string val = m.Groups[2].Value;
                        if (key.Equals("appid", StringComparison.OrdinalIgnoreCase)) appId = val;
                        else if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) name = val;
                        else if (key.Equals("installdir", StringComparison.OrdinalIgnoreCase)) installDir = val;
                    }

                    if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(name))
                        continue;

                    if (appId == "228980" || IgnoredSteamNames.Any(ig => name.Contains(ig, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (!seenAppIds.Add(appId))
                        continue;

                    string gameDir = Path.Combine(steamAppsDir, "common", installDir);
                    string iconPath = FindSteamGameIcon(steamRoot, appId, gameDir, steamExeFallback);

                    results.Add(new SuggestedEntry
                    {
                        Name = name,
                        LaunchPath = $"steam://rungameid/{appId}",
                        Subtitle = Directory.Exists(gameDir) ? $"Steam AppID {appId}  •  {gameDir}" : $"Steam AppID {appId}",
                        IconPath = iconPath,
                        ItemType = QuickItemType.App
                    });
                }
                catch { }
            }
        }

        return results.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string? ResolveSteamGameFolder(string steamUri)
    {
        if (string.IsNullOrWhiteSpace(steamUri)) return null;
        var match = Regex.Match(steamUri, @"steam://rungameid/(\d+)", RegexOptions.IgnoreCase);
        if (!match.Success) return null;

        string appId = match.Groups[1].Value;
        string? steamRoot = FindSteamRoot();
        var libraryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(steamRoot) && Directory.Exists(steamRoot))
        {
            libraryRoots.Add(steamRoot);
            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                try
                {
                    foreach (Match m in VdfPathRegex.Matches(File.ReadAllText(vdfPath)))
                    {
                        string libPath = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
                        if (Directory.Exists(libPath)) libraryRoots.Add(libPath);
                    }
                }
                catch { }
            }
        }

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
            string[] candidates =
            {
                Path.Combine(drive.Name, "SteamLibrary"),
                Path.Combine(drive.Name, "Steam"),
                Path.Combine(drive.Name, "Software", "Steam"),
                Path.Combine(drive.Name, "Games", "Steam"),
                Path.Combine(drive.Name, "Program Files (x86)", "Steam")
            };
            foreach (var c in candidates)
            {
                if (Directory.Exists(Path.Combine(c, "steamapps"))) libraryRoots.Add(c);
            }
        }

        foreach (var lib in libraryRoots)
        {
            string acfPath = Path.Combine(lib, "steamapps", $"appmanifest_{appId}.acf");
            if (!File.Exists(acfPath)) continue;

            try
            {
                foreach (Match m in AcfKeyValRegex.Matches(File.ReadAllText(acfPath)))
                {
                    if (m.Groups[1].Value.Equals("installdir", StringComparison.OrdinalIgnoreCase))
                    {
                        string gameDir = Path.Combine(lib, "steamapps", "common", m.Groups[2].Value);
                        if (Directory.Exists(gameDir)) return gameDir;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public static string? ResolveShortcutTarget(string lnkPath)
    {
        if (string.IsNullOrWhiteSpace(lnkPath) || !lnkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(lnkPath))
            return null;

        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return null;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            string? target = shortcut.TargetPath as string;
            return !string.IsNullOrWhiteSpace(target) ? target : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindSteamRoot()
    {
        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var p = hkcu?.GetValue("SteamPath") as string;
            if (!string.IsNullOrWhiteSpace(p))
            {
                p = p.Replace('/', '\\');
                if (Directory.Exists(p)) return p;
            }
        }
        catch { }

        string[] regKeys =
        {
            @"SOFTWARE\WOW6432Node\Valve\Steam",
            @"SOFTWARE\Valve\Steam"
        };
        foreach (var keyPath in regKeys)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(keyPath);
                var p = k?.GetValue("InstallPath") as string;
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                    return p;
            }
            catch { }
        }

        string[] fallbacks =
        {
            @"C:\Program Files (x86)\Steam",
            @"D:\Software\Steam",
            @"D:\Steam"
        };
        return fallbacks.FirstOrDefault(Directory.Exists);
    }

    private static string FindSteamGameIcon(string? steamRoot, string appId, string gameDir, string steamExeFallback)
    {
        // 1. Try Steam librarycache icon jpg (exact Steam game icon)
        if (!string.IsNullOrEmpty(steamRoot))
        {
            string cacheIcon = Path.Combine(steamRoot, "appcache", "librarycache", $"{appId}_icon.jpg");
            if (File.Exists(cacheIcon)) return cacheIcon;

            string subCacheDir = Path.Combine(steamRoot, "appcache", "librarycache", appId);
            if (Directory.Exists(subCacheDir))
            {
                try
                {
                    var jpg = Directory.EnumerateFiles(subCacheDir, "*icon*.jpg").FirstOrDefault()
                              ?? Directory.EnumerateFiles(subCacheDir, "*.jpg")
                                  .FirstOrDefault(f => new FileInfo(f).Length is > 500 and < 60000);
                    if (!string.IsNullOrEmpty(jpg)) return jpg;
                }
                catch { }
            }
        }

        // 2. Try largest main .exe in the game install folder
        if (Directory.Exists(gameDir))
        {
            try
            {
                var bestExe = Directory.EnumerateFiles(gameDir, "*.exe", SearchOption.TopDirectoryOnly)
                    .Where(f =>
                    {
                        string fn = Path.GetFileName(f);
                        return !fn.Contains("crash", StringComparison.OrdinalIgnoreCase) &&
                               !fn.Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                               !fn.Contains("redist", StringComparison.OrdinalIgnoreCase) &&
                               !fn.Contains("prereq", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .FirstOrDefault();

                if (!string.IsNullOrEmpty(bestExe))
                    return bestExe;
            }
            catch { }
        }

        return File.Exists(steamExeFallback) ? steamExeFallback : string.Empty;
    }

    public static List<SuggestedEntry> DiscoverInstalledApps()
    {
        var byName = new Dictionary<string, SuggestedEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Scan Start Menu shortcuts (highest quality — preserves launch args & exact app icons)
        string[] shortcutRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        };

        foreach (var root in shortcutRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            IEnumerable<string> lnks;
            try
            {
                lnks = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var lnk in lnks)
            {
                string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (IsIgnoredName(name)) continue;
                if (byName.ContainsKey(name)) continue;

                byName[name] = new SuggestedEntry
                {
                    Name = name,
                    LaunchPath = lnk,
                    Subtitle = lnk,
                    IconPath = lnk,
                    ItemType = QuickItemType.App
                };
            }
        }

        // 2. Scan Windows Uninstall Registry for installed programs with direct .exe paths
        ScanUninstallRegistry(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", byName);
        ScanUninstallRegistry(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", byName);
        ScanUninstallRegistry(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", byName);

        return byName.Values
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanUninstallRegistry(RegistryKey hive, string subKeyPath, Dictionary<string, SuggestedEntry> byName)
    {
        try
        {
            using var root = hive.OpenSubKey(subKeyPath);
            if (root == null) return;

            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var appKey = root.OpenSubKey(subName);
                    if (appKey == null) continue;

                    if (appKey.GetValue("SystemComponent") is int sc && sc == 1)
                        continue;

                    string? displayName = appKey.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName)) continue;
                    displayName = displayName.Trim();

                    if (IsIgnoredName(displayName) || byName.ContainsKey(displayName))
                        continue;

                    string? exePath = ExtractExeFromDisplayIcon(appKey.GetValue("DisplayIcon") as string);
                    if (string.IsNullOrEmpty(exePath))
                        continue;

                    byName[displayName] = new SuggestedEntry
                    {
                        Name = displayName,
                        LaunchPath = exePath,
                        Subtitle = exePath,
                        IconPath = exePath,
                        ItemType = QuickItemType.App
                    };
                }
                catch { }
            }
        }
        catch { }
    }

    private static string? ExtractExeFromDisplayIcon(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string cleaned = raw.Trim();
        int commaIdx = cleaned.LastIndexOf(',');
        if (commaIdx > 0)
            cleaned = cleaned[..commaIdx];
        cleaned = cleaned.Trim().Trim('"');

        if (!cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!File.Exists(cleaned))
            return null;

        string fileName = Path.GetFileName(cleaned);
        if (fileName.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("msiexec", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("update", StringComparison.OrdinalIgnoreCase))
            return null;

        return cleaned;
    }

    private static bool IsIgnoredName(string name)
    {
        return IgnoredAppKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class BrowserOption
    {
        public string Name { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public override string ToString() => Name;
    }

    public static List<BrowserOption> DiscoverInstalledBrowsers()
    {
        var byPath = new Dictionary<string, BrowserOption>(StringComparer.OrdinalIgnoreCase);

        // 1. Read standard Windows StartMenuInternet browser registrations
        ScanStartMenuInternet(Registry.LocalMachine, @"SOFTWARE\Clients\StartMenuInternet", byPath);
        ScanStartMenuInternet(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet", byPath);
        ScanStartMenuInternet(Registry.CurrentUser, @"SOFTWARE\Clients\StartMenuInternet", byPath);

        // 2. Fallback common paths (for browsers installed per-user without StartMenuInternet entry)
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string prog86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        (string Name, string Path)[] known =
        {
            ("Google Chrome", Path.Combine(prog, @"Google\Chrome\Application\chrome.exe")),
            ("Google Chrome", Path.Combine(prog86, @"Google\Chrome\Application\chrome.exe")),
            ("Google Chrome", Path.Combine(localApp, @"Google\Chrome\Application\chrome.exe")),
            ("Microsoft Edge", Path.Combine(prog86, @"Microsoft\Edge\Application\msedge.exe")),
            ("Microsoft Edge", Path.Combine(prog, @"Microsoft\Edge\Application\msedge.exe")),
            ("Mozilla Firefox", Path.Combine(prog, @"Mozilla Firefox\firefox.exe")),
            ("Mozilla Firefox", Path.Combine(prog86, @"Mozilla Firefox\firefox.exe")),
            ("Brave", Path.Combine(prog, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
            ("Brave", Path.Combine(localApp, @"BraveSoftware\Brave-Browser\Application\brave.exe")),
            ("Cốc Cốc", Path.Combine(localApp, @"CocCoc\Browser\Application\browser.exe")),
            ("Cốc Cốc", Path.Combine(prog, @"CocCoc\Browser\Application\browser.exe")),
            ("Opera", Path.Combine(localApp, @"Programs\Opera\opera.exe")),
            ("Opera GX", Path.Combine(localApp, @"Programs\Opera GX\opera.exe")),
            ("Vivaldi", Path.Combine(localApp, @"Vivaldi\Application\vivaldi.exe")),
            ("Zen Browser", Path.Combine(prog, @"Zen Browser\zen.exe")),
            ("Zen Browser", Path.Combine(localApp, @"Zen Browser\zen.exe"))
        };

        foreach (var (name, exe) in known)
        {
            if (File.Exists(exe) && !byPath.ContainsKey(exe))
            {
                byPath[exe] = new BrowserOption { Name = name, ExecutablePath = exe };
            }
        }

        var result = new List<BrowserOption>
        {
            new() { Name = "System Default Browser", ExecutablePath = string.Empty }
        };
        result.AddRange(byPath.Values.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase));
        return result;
    }

    private static void ScanStartMenuInternet(RegistryKey root, string subKeyPath, Dictionary<string, BrowserOption> byPath)
    {
        try
        {
            using var baseKey = root.OpenSubKey(subKeyPath);
            if (baseKey == null) return;

            foreach (string subName in baseKey.GetSubKeyNames())
            {
                try
                {
                    using var browserKey = baseKey.OpenSubKey(subName);
                    if (browserKey == null) continue;

                    string? displayName = browserKey.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(displayName))
                        displayName = subName;

                    using var cmdKey = browserKey.OpenSubKey(@"shell\open\command");
                    string? rawCmd = cmdKey?.GetValue(null) as string;
                    string? exe = ExtractBrowserExe(rawCmd);
                    if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) continue;

                    // Ignore legacy Internet Explorer
                    if (Path.GetFileName(exe).Equals("iexplore.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!byPath.ContainsKey(exe))
                    {
                        byPath[exe] = new BrowserOption { Name = displayName.Trim(), ExecutablePath = exe };
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static string? ExtractBrowserExe(string? rawCmd)
    {
        if (string.IsNullOrWhiteSpace(rawCmd)) return null;
        string s = rawCmd.Trim();
        if (s.StartsWith('"'))
        {
            int endQuote = s.IndexOf('"', 1);
            if (endQuote > 1) return s[1..endQuote];
        }
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0) return s[..(exeIdx + 4)].Trim('"');
        return null;
    }
}
