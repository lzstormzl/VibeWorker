using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VibeWorkers.Models;

namespace VibeWorkers.Services;

public static class ShellIconService
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? GetIcon(string path, QuickItemType type, string? iconPathOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(iconPathOverride) && File.Exists(iconPathOverride))
        {
            string ext = Path.GetExtension(iconPathOverride).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
            {
                return Cache.GetOrAdd($"IMG::{iconPathOverride}", _ => LoadImageFile(iconPathOverride));
            }
            return Cache.GetOrAdd($"OVR::{iconPathOverride}", _ => ExtractIcon(iconPathOverride, QuickItemType.App));
        }

        if (string.IsNullOrWhiteSpace(path))
            return null;

        string key = type == QuickItemType.Folder
            ? "__FOLDER__"
            : type == QuickItemType.Url
                ? "__URL__"
                : path;

        return Cache.GetOrAdd(key, _ => ExtractIcon(path, type));
    }

    private static ImageSource? LoadImageFile(string imagePath)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 32;
            bmp.UriSource = new Uri(imagePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? ExtractIcon(string path, QuickItemType type)
    {
        try
        {
            // 1. For .exe / .ico / .dll or .lnk shortcuts, read the embedded PE/ICO resource directly via ExtractIconEx.
            //    This bypasses stale Windows Shell Icon Cache entries (e.g. CocCoc browser.exe returning a blank page in SHGetFileInfo).
            if (type != QuickItemType.Folder && type != QuickItemType.Url && File.Exists(path))
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".exe" or ".ico" or ".dll")
                {
                    var direct = ExtractFromPeResource(path, 0);
                    if (direct != null) return direct;
                }
                else if (ext == ".lnk")
                {
                    if (TryResolveShortcutIconSource(path, out string iconFile, out int iconIndex) && File.Exists(iconFile))
                    {
                        string targetExt = Path.GetExtension(iconFile).ToLowerInvariant();
                        if (targetExt is ".png" or ".jpg" or ".jpeg" or ".bmp")
                        {
                            var img = LoadImageFile(iconFile);
                            if (img != null) return img;
                        }
                        else
                        {
                            var direct = ExtractFromPeResource(iconFile, iconIndex);
                            if (direct != null) return direct;
                        }
                    }
                }
            }

            // 2. Fallback to standard Windows Shell icon extraction (folders, generic file types, default URLs)
            var shinfo = new Win32Native.SHFILEINFO();
            uint flags = Win32Native.SHGFI_ICON | Win32Native.SHGFI_LARGEICON;
            uint attrs = Win32Native.FILE_ATTRIBUTE_NORMAL;
            string queryPath = path;

            if (type == QuickItemType.Folder || Directory.Exists(path))
            {
                attrs = Win32Native.FILE_ATTRIBUTE_DIRECTORY;
                if (!Directory.Exists(path))
                {
                    flags |= Win32Native.SHGFI_USEFILEATTRIBUTES;
                    queryPath = "folder";
                }
            }
            else if (type == QuickItemType.Url || path.Contains("://"))
            {
                flags |= Win32Native.SHGFI_USEFILEATTRIBUTES;
                queryPath = ".url";
            }
            else if (!File.Exists(path))
            {
                flags |= Win32Native.SHGFI_USEFILEATTRIBUTES;
                queryPath = Path.GetExtension(path);
                if (string.IsNullOrEmpty(queryPath)) queryPath = ".exe";
            }

            IntPtr res = Win32Native.SHGetFileInfo(queryPath, attrs, ref shinfo, (uint)Marshal.SizeOf(shinfo), flags);
            if (res == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
                return null;

            return CreateFrozenBitmapFromHIcon(shinfo.hIcon);
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? ExtractFromPeResource(string filePath, int iconIndex)
    {
        IntPtr[] large = new IntPtr[1];
        IntPtr[] small = new IntPtr[1];
        try
        {
            uint count = Win32Native.ExtractIconEx(filePath, iconIndex, large, small, 1);
            if (count == 0 || large[0] == IntPtr.Zero)
            {
                // Retry index 0 if custom index failed
                if (iconIndex != 0)
                {
                    if (small[0] != IntPtr.Zero) { Win32Native.DestroyIcon(small[0]); small[0] = IntPtr.Zero; }
                    count = Win32Native.ExtractIconEx(filePath, 0, large, small, 1);
                }
            }

            if (small[0] != IntPtr.Zero)
            {
                Win32Native.DestroyIcon(small[0]);
                small[0] = IntPtr.Zero;
            }

            if (count > 0 && large[0] != IntPtr.Zero)
            {
                return CreateFrozenBitmapFromHIcon(large[0]);
            }
        }
        catch { }
        return null;
    }

    private static ImageSource? CreateFrozenBitmapFromHIcon(IntPtr hIcon)
    {
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            Win32Native.DestroyIcon(hIcon);
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [In, MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([In, MarshalAs(UnmanagedType.LPWStr)] string ppszFileName);
    }

    private static readonly System.Text.RegularExpressions.Regex LnkExePathRegex = new(
        @"[A-Za-z]:\\[^<>:""/|?*\x00-\x1F]{3,260}\.(?:exe|ico)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool TryResolveShortcutIconSource(string lnkPath, out string iconFile, out int iconIndex)
    {
        iconFile = string.Empty;
        iconIndex = 0;

        // 1. Unicode-safe COM IShellLinkW + IPersistFile (works on Vietnamese / CJK filenames like "Cốc Cốc.lnk")
        try
        {
            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                ((IPersistFile)link).Load(lnkPath, 0);

                var iconSb = new System.Text.StringBuilder(520);
                link.GetIconLocation(iconSb, iconSb.Capacity, out int idx);
                string rawIcon = Environment.ExpandEnvironmentVariables(iconSb.ToString().Trim().Trim('"'));
                if (!string.IsNullOrWhiteSpace(rawIcon) && File.Exists(rawIcon))
                {
                    iconFile = rawIcon;
                    iconIndex = idx;
                    return true;
                }

                var pathSb = new System.Text.StringBuilder(520);
                link.GetPath(pathSb, pathSb.Capacity, IntPtr.Zero, 0);
                string rawTarget = Environment.ExpandEnvironmentVariables(pathSb.ToString().Trim().Trim('"'));
                if (!string.IsNullOrWhiteSpace(rawTarget) && File.Exists(rawTarget))
                {
                    iconFile = rawTarget;
                    iconIndex = 0;
                    return true;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }
        catch { }

        // 2. Pure managed binary fallback (scans ASCII & UTF-16LE strings inside .lnk for target .exe/.ico)
        try
        {
            byte[] bytes = File.ReadAllBytes(lnkPath);
            string[] decoded =
            {
                System.Text.Encoding.Unicode.GetString(bytes),
                System.Text.Encoding.ASCII.GetString(bytes)
            };
            foreach (string text in decoded)
            {
                foreach (System.Text.RegularExpressions.Match m in LnkExePathRegex.Matches(text))
                {
                    string candidate = m.Value.Trim();
                    if (File.Exists(candidate))
                    {
                        iconFile = candidate;
                        iconIndex = 0;
                        return true;
                    }
                }
            }
        }
        catch { }

        return false;
    }
}
