using System.Runtime.InteropServices;
using System.Windows;
using VibeWorkers.Services;

namespace VibeWorkers;

public partial class App : System.Windows.Application
{
    private const int HWND_BROADCAST = 0xFFFF;
    public static readonly int ShowWindowMessage = RegisterWindowMessage("VibeWorkers_ShowExistingWindow_Message");
    public static bool LaunchedAsLockRevived { get; private set; }

    private Mutex? _singleInstanceMutex;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern int RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => string.Equals(a, "--lock-revived", StringComparison.OrdinalIgnoreCase)))
        {
            LaunchedAsLockRevived = true;
        }

        _singleInstanceMutex = new Mutex(true, LockEngineService.MainMutexName, out bool createdNew);
        if (!createdNew)
        {
            PostMessage((IntPtr)HWND_BROADCAST, ShowWindowMessage, IntPtr.Zero, IntPtr.Zero);
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
