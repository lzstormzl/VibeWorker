using System.Media;
using System.Windows;
using System.Windows.Threading;

namespace VibeWorkers.Views;

public partial class LockBlockedPopupWindow : Window
{
    private static readonly string[] Quotes =
    {
        "Stay focused — you locked this target to keep yourself on track.",
        "Don't let distractions win right now. Back to deep work!",
        "Every minute you resist builds stronger self-control.",
        "Hang in there — it unlocks automatically once the timer hits 00:00:00."
    };

    private static int _quoteIdx;

    private readonly DispatcherTimer _autoCloseTimer;
    private readonly Action? _onOpenMain;
    private int _secondsLeft = 6;

    public LockBlockedPopupWindow(Action? onOpenMain)
    {
        InitializeComponent();
        _onOpenMain = onOpenMain;

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _secondsLeft--;
            if (_secondsLeft <= 0)
            {
                _autoCloseTimer.Stop();
                Hide();
            }
            else
            {
                DismissBtn.Content = $"Got It ({_secondsLeft}s)";
            }
        };
    }

    public void ShowAlert(string headline, string targetName, string detail, TimeSpan remaining)
    {
        HeadlineText.Text = headline.ToUpperInvariant();
        TargetText.Text = targetName;
        DetailText.Text = detail;
        RemainingText.Text = remaining > TimeSpan.Zero
            ? $"TIME REMAINING: {(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}"
            : "LOCK SESSION ACTIVE";

        QuoteText.Text = Quotes[_quoteIdx++ % Quotes.Length];
        _secondsLeft = 6;
        DismissBtn.Content = "Got It (6s)";

        try { SystemSounds.Exclamation.Play(); } catch { }

        if (!IsVisible) Show();
        Topmost = true;
        Activate();

        // Center cleanly on primary work area
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = wa.Top + (wa.Height - ActualHeight) / 2;

        _autoCloseTimer.Stop();
        _autoCloseTimer.Start();
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Hide();
        _onOpenMain?.Invoke();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Hide();
    }

    public void ForceShutdown()
    {
        _autoCloseTimer.Stop();
        Close();
    }
}
