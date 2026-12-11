using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace VibeWorkersGuard
{
    [DataContract]
    public class GuardLockItem
    {
        [DataMember] public string Path { get; set; }
        [DataMember] public int Type { get; set; }
        [DataMember] public long UnlockAtUtcTicks { get; set; }
        [DataMember] public bool IsUnlocked { get; set; }

        public bool IsStillLocked
        {
            get { return !IsUnlocked && new DateTime(UnlockAtUtcTicks, DateTimeKind.Utc) > DateTime.UtcNow; }
        }
    }

    [DataContract]
    public class GuardLockSession
    {
        [DataMember] public List<GuardLockItem> Items { get; set; }
    }

    static class Program
    {
        private const string MainMutexName = "Global\\VibeWorkers_SingleInstance_Mutex_v1";
        private const string GuardMutexName = "Global\\VibeWorkers_LockGuard_Mutex_v1";
        private const string ScheduledTaskName = "VibeWorkers_LockSessionWatch";
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "VibeWorkers_LockActiveSession";
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LocknApp_SelfControl_DPAPI_v1");

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static string DataDir
        {
            get
            {
                string loc = Path.GetDirectoryName(typeof(Program).Assembly.Location);
                return string.IsNullOrEmpty(loc) ? AppDomain.CurrentDomain.BaseDirectory : loc;
            }
        }

        private static string RootDir
        {
            get
            {
                DirectoryInfo parent = Directory.GetParent(DataDir.TrimEnd('\\', '/'));
                return parent != null ? parent.FullName : DataDir;
            }
        }

        private static string SessionPath { get { return Path.Combine(DataDir, "lock_session.dat"); } }
        private static string MainExePath { get { return Path.Combine(RootDir, "VibeWorkers.exe"); } }
        private static string GuardExePath { get { return Path.Combine(DataDir, "VibeWorkersGuard.exe"); } }

        [STAThread]
        static void Main(string[] args)
        {
            bool isTick = args != null && args.Length > 0 &&
                          string.Equals(args[0], "--tick", StringComparison.OrdinalIgnoreCase);

            if (isTick)
            {
                GuardLockSession tickSession = LoadSession();
                if (!HasActiveItems(tickSession))
                {
                    CleanupExpired(tickSession);
                    return;
                }
                if (!IsMutexHeld(MainMutexName)) LaunchDetached(MainExePath, "--lock-revived");
                if (!IsMutexHeld(GuardMutexName)) LaunchDetached(GuardExePath, "--watch");
                return;
            }

            bool createdNew;
            using (Mutex guardMutex = new Mutex(true, GuardMutexName, out createdNew))
            {
                if (!createdNew) return;

                DateTime lastRevive = DateTime.MinValue;
                while (true)
                {
                    Thread.Sleep(300);

                    GuardLockSession session = LoadSession();
                    if (!HasActiveItems(session))
                    {
                        CleanupExpired(session);
                        return;
                    }

                    // Only enforce & revive if VibeWorkers.exe was killed (so VibeWorkers itself displays popups normally)
                    if (!IsMutexHeld(MainMutexName))
                    {
                        EnforceProcesses(session.Items);

                        if ((DateTime.UtcNow - lastRevive).TotalMilliseconds >= 700)
                        {
                            lastRevive = DateTime.UtcNow;
                            LaunchDetached(MainExePath, "--lock-revived");
                        }
                    }
                }
            }
        }

        private static bool HasActiveItems(GuardLockSession s)
        {
            if (s == null || s.Items == null || s.Items.Count == 0) return false;
            foreach (GuardLockItem item in s.Items)
            {
                if (item.IsStillLocked) return true;
            }
            return false;
        }

        private static GuardLockSession LoadSession()
        {
            try
            {
                if (!File.Exists(SessionPath)) return null;
                string cipher = File.ReadAllText(SessionPath, Encoding.UTF8);
                if (string.IsNullOrEmpty(cipher)) return null;
                byte[] cipherBytes = Convert.FromBase64String(cipher);
                byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, Entropy, DataProtectionScope.CurrentUser);
                DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(GuardLockSession));
                using (MemoryStream ms = new MemoryStream(plainBytes))
                {
                    return ser.ReadObject(ms) as GuardLockSession;
                }
            }
            catch
            {
                return null;
            }
        }

        private static void CleanupExpired(GuardLockSession session)
        {
            try
            {
                if (session != null && session.Items != null)
                {
                    foreach (GuardLockItem it in session.Items)
                    {
                        if (it.Type == 1 && !string.IsNullOrEmpty(it.Path))
                        {
                            RemoveFolderAcl(it.Path);
                        }
                    }
                }
                if (File.Exists(SessionPath)) File.Delete(SessionPath);

                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true))
                {
                    if (key != null && key.GetValue(RunValueName) != null)
                        key.DeleteValue(RunValueName, false);
                }

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "schtasks.exe";
                psi.Arguments = string.Format("/Delete /F /TN \"{0}\"", ScheduledTaskName);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(2000);
                }
            }
            catch { }
        }

        private static void RemoveFolderAcl(string folderPath)
        {
            try
            {
                if (!Directory.Exists(folderPath)) return;
                SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User;
                if (currentUser == null) return;

                DirectorySecurity ds = Directory.GetAccessControl(folderPath, AccessControlSections.Access);
                AuthorizationRuleCollection rules = ds.GetAccessRules(true, false, typeof(SecurityIdentifier));
                bool modified = false;
                foreach (AuthorizationRule rule in rules)
                {
                    FileSystemAccessRule fsRule = rule as FileSystemAccessRule;
                    if (fsRule != null &&
                        fsRule.AccessControlType == AccessControlType.Deny &&
                        fsRule.IdentityReference.Equals(currentUser) &&
                        (fsRule.FileSystemRights & FileSystemRights.ListDirectory) != 0)
                    {
                        ds.RemoveAccessRuleSpecific(fsRule);
                        modified = true;
                    }
                }
                if (modified) Directory.SetAccessControl(folderPath, ds);
            }
            catch { }
        }

        private static void EnforceProcesses(List<GuardLockItem> items)
        {
            int myPid = Process.GetCurrentProcess().Id;
            foreach (Process proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == myPid || proc.Id <= 4) continue;
                    string exePath = TryGetProcessPath(proc.Id);
                    if (string.IsNullOrEmpty(exePath)) continue;
                    string normExe = Path.GetFullPath(exePath).TrimEnd('\\');

                    foreach (GuardLockItem item in items)
                    {
                        if (!item.IsStillLocked || string.IsNullOrEmpty(item.Path)) continue;
                        string normTarget = Path.GetFullPath(item.Path).TrimEnd('\\');
                        bool hit = (item.Type == 0 && string.Equals(normExe, normTarget, StringComparison.OrdinalIgnoreCase)) ||
                                   (item.Type == 1 && normExe.StartsWith(normTarget + "\\", StringComparison.OrdinalIgnoreCase));
                        if (hit)
                        {
                            try { proc.Kill(); } catch { }
                            break;
                        }
                    }
                }
                catch { }
                finally { try { proc.Dispose(); } catch { } }
            }
        }

        private static string TryGetProcessPath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int cap = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref cap))
                    return sb.ToString(0, cap);
            }
            catch { }
            finally { CloseHandle(h); }
            return null;
        }

        private static bool IsMutexHeld(string name)
        {
            try
            {
                Mutex m;
                if (Mutex.TryOpenExisting(name, out m))
                {
                    m.Dispose();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void LaunchDetached(string exePath, string args)
        {
            if (!File.Exists(exePath)) return;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "cmd.exe";
                psi.Arguments = string.Format("/c start \"\" /B \"{0}\" {1}", exePath, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }
        }
    }
}
