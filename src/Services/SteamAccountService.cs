using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VibeWorkers.Services;

public sealed class SteamAccountOption
{
    public string SteamId64 { get; init; } = string.Empty;
    public string AccountName { get; init; } = string.Empty;
    public string PersonaName { get; init; } = string.Empty;
    public bool RememberPassword { get; init; }
    public bool AutoLogin { get; init; }
    public bool MostRecent { get; init; }
    public long Timestamp { get; init; }
    public bool IsCurrentlyActive { get; set; }

    public bool IsDefaultCurrent => string.IsNullOrWhiteSpace(AccountName);

    public string ShortDisplayName => IsDefaultCurrent
        ? "Current"
        : (!string.IsNullOrWhiteSpace(PersonaName) ? PersonaName : AccountName);

    public string DisplayLabel
    {
        get
        {
            if (IsDefaultCurrent)
                return "Current Steam Account (Default)";

            string baseText = !string.IsNullOrWhiteSpace(PersonaName) &&
                              !string.Equals(PersonaName, AccountName, StringComparison.OrdinalIgnoreCase)
                ? $"{PersonaName}  ({AccountName})"
                : AccountName;

            if (IsCurrentlyActive)
                baseText += "  •  Active";
            else if (!RememberPassword)
                baseText += "  (Not saved)";

            return baseText;
        }
    }

    public override string ToString() => DisplayLabel;
}

public static class SteamAccountService
{
    private const ulong SteamId64Base = 76561197960265728UL;
    private static readonly Regex KeyValueLineRegex = new(@"^(\s*)""([^""]+)""(\s+)""((?:\\.|[^""])*)""(.*)$", RegexOptions.Compiled);
    private static readonly Regex QuotedTokenRegex = new(@"^\s*""([^""]+)""\s*$", RegexOptions.Compiled);
    private static readonly Regex RunGameIdRegex = new(@"^steam://rungameid/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly SemaphoreSlim SwitchLock = new(1, 1);

    /// <summary>
    /// Discovers all Steam accounts stored in Steam's config\loginusers.vdf, prepending a default
    /// "Current Steam Account" option at index 0.
    /// </summary>
    public static List<SteamAccountOption> DiscoverRememberedAccounts(bool includeDefaultOption = true)
    {
        var accounts = new List<SteamAccountOption>();
        string? steamRoot = DiscoveryService.FindSteamRoot();
        uint activeUserId32 = GetActiveSteamUserId32();

        if (!string.IsNullOrEmpty(steamRoot))
        {
            string vdfPath = Path.Combine(steamRoot, "config", "loginusers.vdf");
            if (File.Exists(vdfPath))
            {
                try
                {
                    accounts = ParseLoginUsersVdf(File.ReadAllText(vdfPath, Encoding.UTF8));
                }
                catch { }
            }
        }

        foreach (var acc in accounts)
        {
            if (activeUserId32 > 0 && TryToAccountId32(acc.SteamId64, out uint id32) && id32 == activeUserId32)
            {
                acc.IsCurrentlyActive = true;
            }
        }

        var ordered = accounts
            .Where(a => !string.IsNullOrWhiteSpace(a.AccountName))
            .OrderByDescending(a => a.RememberPassword)
            .ThenByDescending(a => a.IsCurrentlyActive)
            .ThenByDescending(a => a.AutoLogin || a.MostRecent)
            .ThenByDescending(a => a.Timestamp)
            .ThenBy(a => a.PersonaName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (includeDefaultOption)
        {
            ordered.Insert(0, new SteamAccountOption
            {
                AccountName = string.Empty,
                PersonaName = string.Empty
            });
        }

        return ordered;
    }

    public static async Task<(bool Success, string Message)> LaunchSteamGameForAccountAsync(
        string steamUri,
        string? extraArguments,
        string targetAccountName,
        string? targetSteamId64,
        string? targetPersonaName,
        string gameDisplayName,
        Action<string>? reportStatus = null)
    {
        // Default mode: no specific account requested -> launch directly with current Steam session
        if (string.IsNullOrWhiteSpace(targetAccountName))
        {
            StartDirectSteamUri(steamUri, extraArguments);
            return (true, $"Opened \"{gameDisplayName}\"");
        }

        if (!await SwitchLock.WaitAsync(0))
        {
            return (false, "Steam account switch is already in progress — please wait a moment.");
        }

        try
        {
            string? steamRoot = DiscoveryService.FindSteamRoot();
            string? steamExe = !string.IsNullOrEmpty(steamRoot) ? Path.Combine(steamRoot, "steam.exe") : null;
            if (string.IsNullOrEmpty(steamRoot) || string.IsNullOrEmpty(steamExe) || !File.Exists(steamExe))
            {
                return (false, "Could not locate steam.exe installation folder.");
            }

            string displayAcc = !string.IsNullOrWhiteSpace(targetPersonaName) ? targetPersonaName : targetAccountName;

            // Resolve SteamId64 from loginusers.vdf if missing or refreshed
            var remembered = DiscoverRememberedAccounts(includeDefaultOption: false);
            var matched = remembered.FirstOrDefault(a =>
                (!string.IsNullOrWhiteSpace(targetSteamId64) &&
                 string.Equals(a.SteamId64, targetSteamId64, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(a.AccountName, targetAccountName, StringComparison.OrdinalIgnoreCase));

            string resolvedAccountName = matched?.AccountName ?? targetAccountName.Trim();
            string resolvedSteamId64 = matched?.SteamId64 ?? (targetSteamId64 ?? string.Empty);

            // Check if Steam is ALREADY running AND logged into this exact target account
            bool steamRunning = IsSteamProcessRunning();
            if (steamRunning && IsSteamLoggedIntoAccount(resolvedAccountName, resolvedSteamId64))
            {
                StartDirectSteamUri(steamUri, extraArguments);
                return (true, $"Opened \"{gameDisplayName}\" ({displayAcc})");
            }

            // If Steam is running on a different account (or logged out), shut it down cleanly FIRST
            // so Steam doesn't overwrite loginusers.vdf / AutoLoginUser on exit!
            if (steamRunning)
            {
                reportStatus?.Invoke($"Switching Steam to {displayAcc} (closing current Steam)...");
                await ShutdownSteamCleanlyAsync(steamExe);
            }

            // Configure Steam's built-in remembered auto-login for target account
            reportStatus?.Invoke($"Selecting remembered Steam account \"{displayAcc}\"...");
            ApplySteamAutoLoginSelection(steamRoot, resolvedAccountName, resolvedSteamId64);

            // Launch Steam with -applaunch <appId> (or URI) so Steam auto-logs into target account and starts the game
            reportStatus?.Invoke($"Launching \"{gameDisplayName}\" as {displayAcc}...");
            string launchArgs = BuildSteamExeLaunchArguments(steamUri, extraArguments);

            Process.Start(new ProcessStartInfo
            {
                FileName = steamExe,
                Arguments = launchArgs,
                WorkingDirectory = steamRoot,
                UseShellExecute = true
            });

            return (true, $"Switched Steam → {displayAcc} & launching \"{gameDisplayName}\"");
        }
        catch (Exception ex)
        {
            return (false, $"Could not switch Steam account: {ex.Message}");
        }
        finally
        {
            SwitchLock.Release();
        }
    }

    private static void StartDirectSteamUri(string steamUri, string? extraArguments)
    {
        var match = RunGameIdRegex.Match(steamUri.Trim());
        string? steamRoot = DiscoveryService.FindSteamRoot();
        string? steamExe = !string.IsNullOrEmpty(steamRoot) ? Path.Combine(steamRoot, "steam.exe") : null;

        if (match.Success && !string.IsNullOrWhiteSpace(extraArguments) && !string.IsNullOrEmpty(steamExe) && File.Exists(steamExe))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = steamExe,
                Arguments = $"-applaunch {match.Groups[1].Value} {extraArguments.Trim()}",
                WorkingDirectory = steamRoot!,
                UseShellExecute = true
            });
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = steamUri,
            Arguments = extraArguments ?? string.Empty,
            UseShellExecute = true
        });
    }

    private static string BuildSteamExeLaunchArguments(string steamUri, string? extraArguments)
    {
        var match = RunGameIdRegex.Match(steamUri.Trim());
        if (match.Success)
        {
            string appId = match.Groups[1].Value;
            return string.IsNullOrWhiteSpace(extraArguments)
                ? $"-applaunch {appId}"
                : $"-applaunch {appId} {extraArguments.Trim()}";
        }

        return string.IsNullOrWhiteSpace(extraArguments)
            ? $"\"{steamUri.Trim()}\""
            : $"\"{steamUri.Trim()}\" {extraArguments.Trim()}";
    }

    private static bool IsSteamProcessRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("steam");
            bool any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static uint GetActiveSteamUserId32()
    {
        try
        {
            using var apKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (apKey == null) return 0;

            int pid = apKey.GetValue("pid") is int p ? p : 0;
            int activeUser = apKey.GetValue("ActiveUser") is int u ? u : 0;
            if (pid <= 0 || activeUser <= 0) return 0;

            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited || !proc.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase))
                return 0;

            return unchecked((uint)activeUser);
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsSteamLoggedIntoAccount(string targetAccountName, string targetSteamId64)
    {
        uint activeUserId32 = GetActiveSteamUserId32();
        if (activeUserId32 == 0)
            return false;

        if (TryToAccountId32(targetSteamId64, out uint targetId32))
        {
            return activeUserId32 == targetId32;
        }

        try
        {
            using var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            string? regUser = steamKey?.GetValue("AutoLoginUser") as string;
            return !string.IsNullOrWhiteSpace(regUser) &&
                   string.Equals(regUser, targetAccountName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static async Task ShutdownSteamCleanlyAsync(string steamExe)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = steamExe,
                Arguments = "-shutdown",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch { }

        // Wait up to 9 seconds for graceful Steam shutdown (allows Steam to flush cloud saves & config)
        var deadline = DateTime.UtcNow.AddSeconds(9);
        while (DateTime.UtcNow < deadline)
        {
            if (!IsSteamProcessRunning())
                break;
            await Task.Delay(250);
        }

        // Fallback terminate if steam.exe hung during shutdown
        if (IsSteamProcessRunning())
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("steam"))
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        // Give Windows a brief moment to release locks on config\loginusers.vdf
        await Task.Delay(450);
    }

    private static void ApplySteamAutoLoginSelection(string steamRoot, string targetAccountName, string targetSteamId64)
    {
        // 1. Update HKCU\Software\Valve\Steam\AutoLoginUser & RememberPassword
        using (var steamKey = Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam"))
        {
            steamKey.SetValue("AutoLoginUser", targetAccountName, RegistryValueKind.String);
            steamKey.SetValue("RememberPassword", 1, RegistryValueKind.DWord);
        }

        // 2. Update config\loginusers.vdf: set AutoLogin=1 (and MostRecent/AllowAutoLogin=1 if present) + newest timestamp
        //    on the target account, and AutoLogin=0 / MostRecent=0 on all other accounts.
        string vdfPath = Path.Combine(steamRoot, "config", "loginusers.vdf");
        if (File.Exists(vdfPath))
        {
            UpdateLoginUsersVdf(vdfPath, targetAccountName, targetSteamId64);
        }
    }

    private static List<SteamAccountOption> ParseLoginUsersVdf(string content)
    {
        var results = new List<SteamAccountOption>();
        var lines = content.Replace("\r\n", "\n").Split('\n');

        int depth = 0;
        string? pendingSection = null;
        bool insideUsers = false;
        string? currentSteamId = null;

        string accName = string.Empty;
        string persona = string.Empty;
        bool rememberPw = false;
        bool autoLogin = false;
        bool mostRecent = false;
        long timestamp = 0;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//"))
                continue;

            if (trimmed == "{")
            {
                depth++;
                if (depth == 1 && string.Equals(pendingSection, "users", StringComparison.OrdinalIgnoreCase))
                {
                    insideUsers = true;
                }
                else if (depth == 2 && insideUsers && !string.IsNullOrEmpty(pendingSection))
                {
                    currentSteamId = pendingSection;
                    accName = string.Empty;
                    persona = string.Empty;
                    rememberPw = false;
                    autoLogin = false;
                    mostRecent = false;
                    timestamp = 0;
                }
                pendingSection = null;
                continue;
            }

            if (trimmed == "}")
            {
                if (depth == 2 && insideUsers && !string.IsNullOrEmpty(currentSteamId))
                {
                    if (!string.IsNullOrWhiteSpace(accName))
                    {
                        results.Add(new SteamAccountOption
                        {
                            SteamId64 = currentSteamId,
                            AccountName = accName,
                            PersonaName = string.IsNullOrWhiteSpace(persona) ? accName : persona,
                            RememberPassword = rememberPw,
                            AutoLogin = autoLogin,
                            MostRecent = mostRecent,
                            Timestamp = timestamp
                        });
                    }
                    currentSteamId = null;
                }
                else if (depth == 1)
                {
                    insideUsers = false;
                }
                depth = Math.Max(0, depth - 1);
                pendingSection = null;
                continue;
            }

            var kvMatch = KeyValueLineRegex.Match(rawLine);
            if (kvMatch.Success && depth == 2 && insideUsers && !string.IsNullOrEmpty(currentSteamId))
            {
                string key = kvMatch.Groups[2].Value;
                string val = UnescapeVdf(kvMatch.Groups[4].Value);

                if (key.Equals("AccountName", StringComparison.OrdinalIgnoreCase)) accName = val;
                else if (key.Equals("PersonaName", StringComparison.OrdinalIgnoreCase)) persona = val;
                else if (key.Equals("RememberPassword", StringComparison.OrdinalIgnoreCase)) rememberPw = val == "1";
                else if (key.Equals("AutoLogin", StringComparison.OrdinalIgnoreCase)) autoLogin = val == "1";
                else if (key.Equals("MostRecent", StringComparison.OrdinalIgnoreCase)) mostRecent = val == "1";
                else if (key.Equals("timestamp", StringComparison.OrdinalIgnoreCase)) long.TryParse(val, out timestamp);
                continue;
            }

            var sectionMatch = QuotedTokenRegex.Match(rawLine);
            if (sectionMatch.Success)
            {
                pendingSection = sectionMatch.Groups[1].Value;
            }
        }

        return results;
    }

    private static void UpdateLoginUsersVdf(string vdfPath, string targetAccountName, string targetSteamId64)
    {
        string raw = File.ReadAllText(vdfPath, Encoding.UTF8);
        string newline = raw.Contains("\r\n") ? "\r\n" : "\n";
        var lines = raw.Replace("\r\n", "\n").Split('\n');

        // First pass: find the exact target SteamId64 block and the max timestamp across all entries
        string? resolvedTargetId = null;
        long maxTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var parsed = ParseLoginUsersVdf(raw);
        foreach (var a in parsed)
        {
            if (a.Timestamp > maxTimestamp)
                maxTimestamp = a.Timestamp;

            if (!string.IsNullOrWhiteSpace(targetSteamId64) &&
                string.Equals(a.SteamId64, targetSteamId64, StringComparison.OrdinalIgnoreCase))
            {
                resolvedTargetId = a.SteamId64;
            }
            else if (resolvedTargetId == null &&
                     string.Equals(a.AccountName, targetAccountName, StringComparison.OrdinalIgnoreCase))
            {
                resolvedTargetId = a.SteamId64;
            }
        }

        if (string.IsNullOrEmpty(resolvedTargetId))
            return;

        string newTimestampStr = (maxTimestamp + 10).ToString();

        // Second pass: rewrite ONLY AutoLogin / MostRecent / AllowAutoLogin / timestamp inside user blocks
        var output = new List<string>(lines.Length + 4);
        int depth = 0;
        string? pendingSection = null;
        bool insideUsers = false;
        bool inTargetBlock = false;
        bool targetSawAutoLogin = false;

        foreach (string line in lines)
        {
            string trimmed = line.Trim();

            if (trimmed == "{")
            {
                depth++;
                if (depth == 1 && string.Equals(pendingSection, "users", StringComparison.OrdinalIgnoreCase))
                {
                    insideUsers = true;
                }
                else if (depth == 2 && insideUsers && !string.IsNullOrEmpty(pendingSection))
                {
                    inTargetBlock = string.Equals(pendingSection, resolvedTargetId, StringComparison.OrdinalIgnoreCase);
                    targetSawAutoLogin = false;
                }
                pendingSection = null;
                output.Add(line);
                continue;
            }

            if (trimmed == "}")
            {
                if (depth == 2 && insideUsers)
                {
                    if (inTargetBlock && !targetSawAutoLogin)
                    {
                        output.Add("\t\t\"AutoLogin\"\t\t\"1\"");
                    }
                    inTargetBlock = false;
                }
                else if (depth == 1)
                {
                    insideUsers = false;
                }
                depth = Math.Max(0, depth - 1);
                pendingSection = null;
                output.Add(line);
                continue;
            }

            if (depth == 2 && insideUsers)
            {
                var kv = KeyValueLineRegex.Match(line);
                if (kv.Success)
                {
                    string indent = kv.Groups[1].Value;
                    string key = kv.Groups[2].Value;
                    string sep = kv.Groups[3].Value;
                    string tail = kv.Groups[5].Value;

                    if (key.Equals("AutoLogin", StringComparison.OrdinalIgnoreCase))
                    {
                        if (inTargetBlock) targetSawAutoLogin = true;
                        string nextVal = inTargetBlock ? "1" : "0";
                        output.Add($"{indent}\"{key}\"{sep}\"{nextVal}\"{tail}");
                        continue;
                    }
                    if (key.Equals("MostRecent", StringComparison.OrdinalIgnoreCase))
                    {
                        string nextVal = inTargetBlock ? "1" : "0";
                        output.Add($"{indent}\"{key}\"{sep}\"{nextVal}\"{tail}");
                        continue;
                    }
                    if (key.Equals("AllowAutoLogin", StringComparison.OrdinalIgnoreCase) && inTargetBlock)
                    {
                        output.Add($"{indent}\"{key}\"{sep}\"1\"{tail}");
                        continue;
                    }
                    if (key.Equals("timestamp", StringComparison.OrdinalIgnoreCase) && inTargetBlock)
                    {
                        output.Add($"{indent}\"{key}\"{sep}\"{newTimestampStr}\"{tail}");
                        continue;
                    }
                }
            }

            var sec = QuotedTokenRegex.Match(line);
            if (sec.Success)
            {
                pendingSection = sec.Groups[1].Value;
            }

            output.Add(line);
        }

        string updatedContent = string.Join(newline, output);
        string tmpPath = vdfPath + ".vibeworkers.tmp";
        File.WriteAllText(tmpPath, updatedContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, vdfPath, overwrite: true);
    }

    private static bool TryToAccountId32(string? steamId64Str, out uint accountId32)
    {
        accountId32 = 0;
        if (string.IsNullOrWhiteSpace(steamId64Str)) return false;
        if (!ulong.TryParse(steamId64Str.Trim(), out ulong id64) || id64 < SteamId64Base) return false;
        accountId32 = (uint)(id64 - SteamId64Base);
        return true;
    }

    private static string UnescapeVdf(string s) => s.Replace(@"\\", @"\").Replace(@"\""", "\"");
}
