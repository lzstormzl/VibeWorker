using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using VibeWorkers.Services;

namespace VibeWorkers.Views;

public partial class LockGmailDialog : Window
{
    private readonly string _recoveryEmailForTest;
    private bool _showingPlain;

    public string SenderEmail { get; private set; }
    public string SmtpAppPassword { get; private set; }

    public LockGmailDialog(string senderEmail, string appPassword, string recoveryEmail)
    {
        InitializeComponent();

        SenderEmail = string.IsNullOrWhiteSpace(senderEmail) ? "stormspirit0530@gmail.com" : senderEmail;
        SmtpAppPassword = appPassword ?? string.Empty;
        _recoveryEmailForTest = recoveryEmail ?? string.Empty;

        SenderBox.Text = SenderEmail;
        AppPassHiddenBox.Password = SmtpAppPassword;
        AppPassVisibleBox.Text = SmtpAppPassword;

        SourceInitialized += (_, _) => Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    private string CurrentAppPassword => _showingPlain ? AppPassVisibleBox.Text.Trim() : AppPassHiddenBox.Password.Trim();

    private void TogglePass_Click(object sender, RoutedEventArgs e)
    {
        if (_showingPlain)
        {
            AppPassHiddenBox.Password = AppPassVisibleBox.Text;
            AppPassVisibleBox.Visibility = Visibility.Collapsed;
            AppPassHiddenBox.Visibility = Visibility.Visible;
            TogglePassBtn.Content = "Show";
            _showingPlain = false;
        }
        else
        {
            AppPassVisibleBox.Text = AppPassHiddenBox.Password;
            AppPassHiddenBox.Visibility = Visibility.Collapsed;
            AppPassVisibleBox.Visibility = Visibility.Visible;
            TogglePassBtn.Content = "Hide";
            _showingPlain = true;
        }
    }

    private void OpenGoogle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://myaccount.google.com/apppasswords") { UseShellExecute = true });
        }
        catch { }
    }

    private async void TestEmail_Click(object sender, RoutedEventArgs e)
    {
        string senderAddr = SenderBox.Text.Trim();
        string appPw = CurrentAppPassword;
        string target = LockEmailService.IsValidEmail(_recoveryEmailForTest) ? _recoveryEmailForTest : senderAddr;

        if (!LockEmailService.IsValidEmail(senderAddr))
        {
            LockMessageDialog.ShowWarning(this, "Invalid Email", "Please enter a valid sender Gmail address.");
            return;
        }
        if (string.IsNullOrWhiteSpace(appPw))
        {
            LockMessageDialog.ShowWarning(this, "Missing App Password", "Please paste the 16-character Google App Password first.");
            return;
        }

        TestEmailBtn.IsEnabled = false;
        TestEmailBtn.Content = "Sending...";
        StatusText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#D99B26")!;
        StatusText.Text = $"Sending test email from {senderAddr} to {target}...";

        try
        {
            await LockEmailService.SendTestEmailAsync(senderAddr, appPw, target);
            StatusText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#5CE093")!;
            StatusText.Text = $"Test email delivered to {target}! Gmail SMTP is ready.";
        }
        catch (Exception ex)
        {
            StatusText.Foreground = (SolidColorBrush)new BrushConverter().ConvertFromString("#F08A8A")!;
            StatusText.Text = $"Connection failed: {ex.Message}";
        }
        finally
        {
            TestEmailBtn.IsEnabled = true;
            TestEmailBtn.Content = "Send Test Email";
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string senderAddr = SenderBox.Text.Trim();
        if (!LockEmailService.IsValidEmail(senderAddr))
        {
            LockMessageDialog.ShowWarning(this, "Invalid Email", "Please enter a valid sender Gmail address.");
            return;
        }

        SenderEmail = senderAddr;
        SmtpAppPassword = CurrentAppPassword;
        DialogResult = true;
        Close();
    }
}
