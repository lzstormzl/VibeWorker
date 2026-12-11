using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using VibeWorkers.Models;

namespace VibeWorkers.Services;

public class LockEngineService
{
    public const string MainMutexName = "Global\\VibeWorkers_SingleInstance_Mutex_v1";
    public const string GuardMutexName = "Global\\VibeWorkers_LockGuard_Mutex_v1";
    public const string ScheduledTaskName = "VibeWorkers_LockSessionWatch";

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint WM_CLOSE = 0x0010;
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "VibeWorkers_LockActiveSession";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "csrss", "wininit", "winlogon", "services", "lsass",
        "svchost", "dwm", "smss", "system", "idle", "registry", "fontdrvhost",
        "sihost", "ctfmon", "runtimebroker", "searchhost", "shellexperiencehost",
        "startmenuexperiencehost", "textinputhost", "conhost",
        "vibeworkers", "vibeworkersguard", "locknapp", "locknappguard"
    };

    // Preserves ReadPermissions & ChangePermissions so unlocking ALWAYS succeeds without Administrator rights
    private static readonly FileSystemRights FolderDenyRights =
        FileSystemRights.ListDirectory |
        FileSystemRights.ReadData |
        FileSystemRights.ExecuteFile |
        FileSystemRights.Traverse |
        FileSystemRights.Write |
        FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    private readonly Dictionary<string, DateTime> _lastNotifyByItem = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastExplorerCheck = DateTime.MinValue;
    private int _blockedAttempts;

    public int BlockedAttempts => _blockedAttempts;
    public event Action<ActiveLockItem, string>? AttemptBlocked;

    public static string DataDir
    {
        get
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "data");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SessionFilePath => Path.Combine(DataDir, "lock_session.dat");
    public static string GuardExePath => Path.Combine(DataDir, "VibeWorkersGuard.exe");
    public static string MainExePath => Path.Combine(AppContext.BaseDirectory, "VibeWorkers.exe");

    public static void SaveSession(LockSession? session)
    {
        try
        {
            if (session == null)
            {
                DeleteSession();
                return;
            }
            string json = JsonSerializer.Serialize(session, JsonOptions);
            string encrypted = LockSecurityService.ProtectString(json);
            File.WriteAllText(SessionFilePath, encrypted, Encoding.UTF8);
        }
        catch { }
    }

    public static LockSession? LoadSession()
    {
        try
        {
            if (!File.Exists(SessionFilePath)) return null;
            string encrypted = File.ReadAllText(SessionFilePath, Encoding.UTF8);
            string json = LockSecurityService.UnprotectString(encrypted);
            if (string.IsNullOrEmpty(json)) return null;
            var session = JsonSerializer.Deserialize<LockSession>(json, JsonOptions);
            return session != null && session.Items.Count > 0 ? session : null;
        }
        catch
        {
            return null;
        }
    }

    public static void DeleteSession()
    {
        try
        {
            if (File.Exists(SessionFilePath))
                File.Delete(SessionFilePath);
        }
        catch { }
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            string trimmed = path.Trim().Trim('"');
            string full = Path.GetFullPath(trimmed);
            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }
        catch
        {
            return path.Trim().Trim('"');
        }
    }

    public static string ResolveShortcutOrUrl(string filePath, out LockTargetType detectedType, out string friendlyName)
    {
        detectedType = LockTargetType.App;
        friendlyName = string.Empty;

        if (string.IsNullOrWhiteSpace(filePath)) return string.Empty;
        string norm = NormalizePath(filePath);
        string ext = Path.GetExtension(norm).ToLowerInvariant();

        if (ext == ".lnk" && File.Exists(norm))
        {
            try
            {
                Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    object? shell = Activator.CreateInstance(shellType);
                    if (shell != null)
                    {
                        object? shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { norm });
                        if (shortcut != null)
                        {
                            string? target = shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
                            Marshal.ReleaseComObject(shortcut);
                            Marshal.ReleaseComObject(shell);

                            if (!string.IsNullOrWhiteSpace(target))
                            {
                                norm = NormalizePath(target);
                                friendlyName = Path.GetFileNameWithoutExtension(filePath);
                                detectedType = Directory.Exists(norm) ? LockTargetType.Folder : LockTargetType.App;
                                return norm;
                            }
                        }
                    }
                }
            }
            catch { }
        }
        else if (ext == ".url" && File.Exists(norm))
        {
            try
            {
                foreach (string line in File.ReadAllLines(norm))
                {
                    string t = line.Trim();
                    if (t.StartsWith("URL=steam://rungameid/", StringComparison.OrdinalIgnoreCase))
                    {
                        string steamUri = t["URL=".Length..].Trim();
                        string? gameDir = DiscoveryService.ResolveSteamGameFolder(steamUri);
                        if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
                        {
                            detectedType = LockTargetType.Folder;
                            friendlyName = Path.GetFileNameWithoutExtension(filePath);
                            return NormalizePath(gameDir);
                        }
                    }
                }
            }
            catch { }
        }

        if (Directory.Exists(norm))
        {
            detectedType = LockTargetType.Folder;
            friendlyName = Path.GetFileName(norm);
        }
        else
        {
            detectedType = LockTargetType.App;
            friendlyName = Path.GetFileName(norm);
        }
        return norm;
    }

    public static string? ValidateTargetPath(string path, LockTargetType type)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "Target path cannot be empty.";

        string norm = NormalizePath(path);

        if (type == LockTargetType.App)
        {
            if (!File.Exists(norm))
                return $"Executable not found: {norm}";
            if (!norm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return $"Please select an executable (.exe) for APP target: {norm}";
            string procName = Path.GetFileNameWithoutExtension(norm);
            if (ProtectedProcessNames.Contains(procName))
                return $"Cannot lock protected system process or VibeWorkers itself: {procName}";
        }
        else
        {
            if (!Directory.Exists(norm))
                return $"Folder not found: {norm}";
            if (norm.Length <= 3 && norm.EndsWith(":\\"))
                return $"Cannot lock an entire drive root: {norm}";

            string selfDir = NormalizePath(AppContext.BaseDirectory);
            if (string.Equals(norm, selfDir, StringComparison.OrdinalIgnoreCase) ||
                selfDir.StartsWith(norm + "\\", StringComparison.OrdinalIgnoreCase))
                return $"Cannot lock VibeWorkers's own directory: {norm}";

            string winDir = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            string sysDir = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.System));
            string progFiles = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            string progFiles86 = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            string userProfile = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            string usersRoot = Directory.GetParent(userProfile)?.FullName is string ur ? NormalizePath(ur) : string.Empty;

            string[] forbidden = { winDir, sysDir, progFiles, progFiles86, userProfile, usersRoot };
            foreach (string fb in forbidden)
            {
                if (string.IsNullOrEmpty(fb)) continue;
                if (string.Equals(norm, fb, StringComparison.OrdinalIgnoreCase) ||
                    norm.StartsWith(winDir + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return $"Cannot lock critical Windows system folder: {norm}";
                }
            }
        }

        return null;
    }

    public bool ApplyItemLock(ActiveLockItem item)
    {
        if (item == null || item.IsUnlocked) return false;

        if (item.Type == LockTargetType.Folder)
        {
            EnforceActiveLocks(new List<ActiveLockItem> { item });
            CloseExplorerWindowsForFolders(new List<ActiveLockItem> { item });
            if (ApplyFolderAcl(item.Path))
                item.AclApplied = true;
            return true;
        }
        else
        {
            EnforceActiveLocks(new List<ActiveLockItem> { item });
            return true;
        }
    }

    public void ReleaseItemLock(ActiveLockItem item)
    {
        if (item == null) return;
        if (item.Type == LockTargetType.Folder)
        {
            RemoveFolderAcl(item.Path);
            item.AclApplied = false;
        }
        item.IsUnlocked = true;
    }

    public void ReleaseAllLocks(IEnumerable<ActiveLockItem> items)
    {
        foreach (var item in items)
            ReleaseItemLock(item);

        SetResumeOnReboot(false);
        SetScheduledTaskWatchdog(false);
    }

    public bool ApplyFolderAcl(string folderPath)
    {
        try
        {
            if (!Directory.Exists(folderPath)) return false;
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser == null) return false;

            var dirInfo = new DirectoryInfo(folderPath);
            DirectorySecurity ds = dirInfo.GetAccessControl(AccessControlSections.Access);
            var denyRule = new FileSystemAccessRule(
                currentUser,
                FolderDenyRights,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Deny);

            ds.AddAccessRule(denyRule);
            dirInfo.SetAccessControl(ds);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool RemoveFolderAcl(string folderPath)
    {
        try
        {
            if (!Directory.Exists(folderPath)) return false;
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser == null) return false;

            var dirInfo = new DirectoryInfo(folderPath);
            DirectorySecurity ds = dirInfo.GetAccessControl(AccessControlSections.Access);
            AuthorizationRuleCollection rules = ds.GetAccessRules(true, false, typeof(SecurityIdentifier));
            bool modified = false;

            foreach (AuthorizationRule rule in rules)
            {
                if (rule is FileSystemAccessRule fsRule &&
                    fsRule.AccessControlType == AccessControlType.Deny &&
                    fsRule.IdentityReference.Equals(currentUser) &&
                    (fsRule.FileSystemRights & FileSystemRights.ListDirectory) != 0)
                {
                    ds.RemoveAccessRuleSpecific(fsRule);
                    modified = true;
                }
            }

            if (modified)
                dirInfo.SetAccessControl(ds);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void EnforceActiveLocks(List<ActiveLockItem> items)
    {
        if (items == null || items.Count == 0) return;

        var activeApps = new List<ActiveLockItem>();
        var activeFolders = new List<ActiveLockItem>();

        foreach (var item in items)
        {
            if (item.IsUnlocked) continue;
            if (item.Type == LockTargetType.App) activeApps.Add(item);
            else activeFolders.Add(item);
        }

        if (activeApps.Count == 0 && activeFolders.Count == 0) return;

        // VAC/anti-cheat courtesy: pre-filter by ProcessName when no folder targets are active
        HashSet<string>? expectedAppNames = null;
        if (activeFolders.Count == 0)
        {
            expectedAppNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in activeApps)
            {
                string pname = Path.GetFileNameWithoutExtension(app.Path);
                if (!string.IsNullOrEmpty(pname)) expectedAppNames.Add(pname);
            }
        }

        int myPid = Environment.ProcessId;
        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == myPid || proc.Id <= 4) continue;
                string procName = proc.ProcessName;
                if (ProtectedProcessNames.Contains(procName)) continue;

                if (expectedAppNames != null && !expectedAppNames.Contains(procName))
                    continue;

                string? exePath = TryGetProcessPath(proc.Id);
                ActiveLockItem? matched = FindMatchingLockedItem(procName, exePath, activeApps, activeFolders);
                if (matched != null)
                {
                    try
                    {
                        proc.Kill();
                        _blockedAttempts++;
                        RaiseBlockedEvent(matched, procName);
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        if (activeFolders.Count > 0 && (DateTime.UtcNow - _lastExplorerCheck).TotalMilliseconds >= 350)
        {
            _lastExplorerCheck = DateTime.UtcNow;
            CloseExplorerWindowsForFolders(activeFolders);
            DetectAndDismissExplorerDeniedDialogs(activeFolders);
        }
    }

    private ActiveLockItem? FindMatchingLockedItem(
        string procName,
        string? exePath,
        List<ActiveLockItem> activeApps,
        List<ActiveLockItem> activeFolders)
    {
        if (!string.IsNullOrEmpty(exePath))
        {
            string normExe = NormalizePath(exePath);
            foreach (var app in activeApps)
            {
                if (string.Equals(normExe, NormalizePath(app.Path), StringComparison.OrdinalIgnoreCase))
                    return app;
            }
            foreach (var folder in activeFolders)
            {
                string normFolder = NormalizePath(folder.Path);
                if (normExe.StartsWith(normFolder + "\\", StringComparison.OrdinalIgnoreCase))
                    return folder;
            }
        }
        else
        {
            foreach (var app in activeApps)
            {
                string expected = Path.GetFileNameWithoutExtension(app.Path);
                if (!string.IsNullOrEmpty(expected) &&
                    string.Equals(procName, expected, StringComparison.OrdinalIgnoreCase))
                    return app;
            }
        }
        return null;
    }

    private static string? TryGetProcessPath(int pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;

        try
        {
            var sb = new StringBuilder(1024);
            int capacity = sb.Capacity;
            if (QueryFullProcessImageName(hProc, 0, sb, ref capacity))
                return sb.ToString(0, capacity);
        }
        catch { }
        finally
        {
            CloseHandle(hProc);
        }
        return null;
    }

    private void CloseExplorerWindowsForFolders(List<ActiveLockItem> activeFolders)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return;
            object? shell = Activator.CreateInstance(shellType);
            if (shell == null) return;

            try
            {
                object? windows = shellType.InvokeMember("Windows", BindingFlags.InvokeMethod, null, shell, null);
                if (windows == null) return;

                try
                {
                    int count = Convert.ToInt32(windows.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, windows, null));
                    for (int i = count - 1; i >= 0; i--)
                    {
                        object? win = null;
                        try
                        {
                            win = windows.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, windows, new object[] { i });
                            if (win == null) continue;

                            string? locUrl = win.GetType().InvokeMember("LocationURL", BindingFlags.GetProperty, null, win, null) as string;
                            if (string.IsNullOrEmpty(locUrl) || !locUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string localPath = NormalizePath(new Uri(locUrl).LocalPath);
                            foreach (var folder in activeFolders)
                            {
                                string normFolder = NormalizePath(folder.Path);
                                if (string.Equals(localPath, normFolder, StringComparison.OrdinalIgnoreCase) ||
                                    localPath.StartsWith(normFolder + "\\", StringComparison.OrdinalIgnoreCase))
                                {
                                    win.GetType().InvokeMember("Quit", BindingFlags.InvokeMethod, null, win, null);
                                    _blockedAttempts++;
                                    RaiseBlockedEvent(folder, "File Explorer");
                                    break;
                                }
                            }
                        }
                        catch { }
                        finally
                        {
                            if (win != null && Marshal.IsComObject(win)) Marshal.ReleaseComObject(win);
                        }
                    }
                }
                finally
                {
                    if (Marshal.IsComObject(windows)) Marshal.ReleaseComObject(windows);
                }
            }
            finally
            {
                if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }
        catch { }
    }

    private void DetectAndDismissExplorerDeniedDialogs(List<ActiveLockItem> activeFolders)
    {
        try
        {
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;

                var cls = new StringBuilder(64);
                GetClassName(hWnd, cls, cls.Capacity);
                if (!string.Equals(cls.ToString(), "#32770", StringComparison.Ordinal)) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0) return true;

                bool isExplorer = false;
                try
                {
                    using var p = Process.GetProcessById((int)pid);
                    isExplorer = string.Equals(p.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
                }
                catch { return true; }
                if (!isExplorer) return true;

                var titleSb = new StringBuilder(256);
                GetWindowText(hWnd, titleSb, titleSb.Capacity);
                string title = titleSb.ToString();

                var allText = new StringBuilder();
                allText.AppendLine(title);
                EnumChildWindows(hWnd, (child, _) =>
                {
                    var sb = new StringBuilder(512);
                    if (GetWindowText(child, sb, sb.Capacity) > 0)
                        allText.AppendLine(sb.ToString());
                    return true;
                }, IntPtr.Zero);

                string dialogText = allText.ToString().Replace("&", "");
                bool titleIsLocationUnavailable =
                    title.Contains("Location is not available", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Vị trí không khả dụng", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Access Denied", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Folder Access Denied", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Truy cập", StringComparison.OrdinalIgnoreCase);

                bool looksLikeAccessDenied =
                    titleIsLocationUnavailable ||
                    dialogText.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                    dialogText.Contains("access", StringComparison.OrdinalIgnoreCase) ||
                    dialogText.Contains("quyền truy cập", StringComparison.OrdinalIgnoreCase) ||
                    dialogText.Contains("không thể truy cập", StringComparison.OrdinalIgnoreCase) ||
                    dialogText.Contains("continue", StringComparison.OrdinalIgnoreCase);

                ActiveLockItem? matchedFolder = null;
                foreach (var folder in activeFolders)
                {
                    string folderName = Path.GetFileName(NormalizePath(folder.Path));
                    if (string.IsNullOrEmpty(folderName)) continue;

                    if (string.Equals(title.Trim(), folderName, StringComparison.OrdinalIgnoreCase) ||
                        (looksLikeAccessDenied &&
                         (dialogText.Contains(folderName, StringComparison.OrdinalIgnoreCase) ||
                          dialogText.Contains(folder.Path, StringComparison.OrdinalIgnoreCase))))
                    {
                        matchedFolder = folder;
                        break;
                    }
                }

                if (matchedFolder == null && titleIsLocationUnavailable)
                {
                    matchedFolder = FindLockedFolderWithOpenParentInExplorer(activeFolders);
                    if (matchedFolder == null && activeFolders.Count == 1)
                        matchedFolder = activeFolders[0];
                }

                if (matchedFolder != null)
                {
                    PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    _blockedAttempts++;
                    RaiseBlockedEvent(matchedFolder, "Locked Folder (File Explorer)");
                }

                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    private ActiveLockItem? FindLockedFolderWithOpenParentInExplorer(List<ActiveLockItem> activeFolders)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return null;
            object? shell = Activator.CreateInstance(shellType);
            if (shell == null) return null;

            try
            {
                object? windows = shellType.InvokeMember("Windows", BindingFlags.InvokeMethod, null, shell, null);
                if (windows == null) return null;
                try
                {
                    int count = Convert.ToInt32(windows.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, windows, null));
                    for (int i = count - 1; i >= 0; i--)
                    {
                        object? win = null;
                        try
                        {
                            win = windows.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, windows, new object[] { i });
                            if (win == null) continue;
                            string? locUrl = win.GetType().InvokeMember("LocationURL", BindingFlags.GetProperty, null, win, null) as string;
                            if (string.IsNullOrEmpty(locUrl) || !locUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                                continue;
                            string openDir = NormalizePath(new Uri(locUrl).LocalPath);
                            foreach (var folder in activeFolders)
                            {
                                var parent = Directory.GetParent(NormalizePath(folder.Path));
                                if (parent != null && string.Equals(openDir, NormalizePath(parent.FullName), StringComparison.OrdinalIgnoreCase))
                                    return folder;
                            }
                        }
                        catch { }
                        finally
                        {
                            if (win != null && Marshal.IsComObject(win)) Marshal.ReleaseComObject(win);
                        }
                    }
                }
                finally
                {
                    if (Marshal.IsComObject(windows)) Marshal.ReleaseComObject(windows);
                }
            }
            finally
            {
                if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }
        catch { }
        return null;
    }

    private void RaiseBlockedEvent(ActiveLockItem item, string detail)
    {
        if (_lastNotifyByItem.TryGetValue(item.Id, out DateTime last) && (DateTime.UtcNow - last).TotalSeconds < 2.5)
            return;

        _lastNotifyByItem[item.Id] = DateTime.UtcNow;
        AttemptBlocked?.Invoke(item, detail);
    }

    public static bool IsMutexHeld(string mutexName)
    {
        try
        {
            if (Mutex.TryOpenExisting(mutexName, out Mutex? existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch { }
        return false;
    }

    public static void LaunchDetached(string exePath, string arguments)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;
        try
        {
            string argsPart = string.IsNullOrEmpty(arguments) ? string.Empty : " " + arguments;
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c start \"\" /B \"{exePath}\"{argsPart}",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch { }
    }

    public static void EnsureGuardRunning()
    {
        if (IsMutexHeld(GuardMutexName)) return;
        if (File.Exists(GuardExePath))
            LaunchDetached(GuardExePath, "--watch");
    }

    public static void SetResumeOnReboot(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true);
            if (key == null) return;
            if (enable)
            {
                key.SetValue(RunValueName, $"\"{MainExePath}\" --lock-resume");
            }
            else if (key.GetValue(RunValueName) != null)
            {
                key.DeleteValue(RunValueName, false);
            }
        }
        catch { }
    }

    public static void SetScheduledTaskWatchdog(bool enable)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            if (enable)
            {
                if (!File.Exists(GuardExePath)) return;
                psi.Arguments = $"/Create /F /SC MINUTE /MO 1 /TN \"{ScheduledTaskName}\" /TR \"\\\"{GuardExePath}\\\" --tick\"";
            }
            else
            {
                psi.Arguments = $"/Delete /F /TN \"{ScheduledTaskName}\"";
            }

            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }
}
