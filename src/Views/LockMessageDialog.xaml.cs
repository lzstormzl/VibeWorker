using System.Media;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using VibeWorkers.Services;

namespace VibeWorkers.Views;

public enum LockDialogKind
{
    Info,
    Success,
    Warning,
    Error
}

public enum LockDialogChoice
{
    Cancel,
    Primary,
    Secondary,
    Tertiary
}

public partial class LockMessageDialog : Window
{
    public LockDialogChoice Choice { get; private set; } = LockDialogChoice.Cancel;

    private LockMessageDialog(
        LockDialogKind kind,
        string title,
        string message,
        string primaryText,
        string? secondaryText = null,
        string? tertiaryText = null)
    {
        InitializeComponent();
        Title = title;
        HeaderText.Text = title.ToUpperInvariant();
        MessageText.Text = message;
        PrimaryBtn.Content = primaryText;

        if (!string.IsNullOrEmpty(secondaryText))
        {
            SecondaryBtn.Content = secondaryText;
            SecondaryBtn.Visibility = Visibility.Visible;
        }
        if (!string.IsNullOrEmpty(tertiaryText))
        {
            TertiaryBtn.Content = tertiaryText;
            TertiaryBtn.Visibility = Visibility.Visible;
        }

        ApplyKindStyle(kind);

        SourceInitialized += (_, _) => Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle);
        KeyDown += (_, ke) =>
        {
            if (ke.Key == System.Windows.Input.Key.Escape)
            {
                Choice = LockDialogChoice.Cancel;
                DialogResult = false;
                Close();
            }
        };
    }

    private void ApplyKindStyle(LockDialogKind kind)
    {
        switch (kind)
        {
            case LockDialogKind.Success:
                AccentBar.Background = BrushFromHex("#2D9E5B");
                IconCircle.Background = BrushFromHex("#142C1F");
                IconCircle.BorderBrush = BrushFromHex("#2D9E5B");
                IconGlyph.Text = "✓";
                IconGlyph.Foreground = BrushFromHex("#5CE093");
                PrimaryBtn.Style = (Style)FindResource("SuccessButton");
                break;
            case LockDialogKind.Warning:
                AccentBar.Background = BrushFromHex("#D99B26");
                IconCircle.Background = BrushFromHex("#2D2414");
                IconCircle.BorderBrush = BrushFromHex("#D99B26");
                IconGlyph.Text = "!";
                IconGlyph.Foreground = BrushFromHex("#F2BC4E");
                PrimaryBtn.Style = (Style)FindResource("PrimaryButton");
                break;
            case LockDialogKind.Error:
                AccentBar.Background = BrushFromHex("#C73E3E");
                IconCircle.Background = BrushFromHex("#2D1818");
                IconCircle.BorderBrush = BrushFromHex("#C73E3E");
                IconGlyph.Text = "✕";
                IconGlyph.Foreground = BrushFromHex("#F08A8A");
                PrimaryBtn.Style = (Style)FindResource("DangerButton");
                break;
            default:
                AccentBar.Background = BrushFromHex("#48D4DF");
                IconCircle.Background = BrushFromHex("#132D31");
                IconCircle.BorderBrush = BrushFromHex("#48D4DF");
                IconGlyph.Text = "i";
                IconGlyph.Foreground = BrushFromHex("#7CEAF2");
                PrimaryBtn.Style = (Style)FindResource("PrimaryButton");
                break;
        }
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    private void PrimaryBtn_Click(object sender, RoutedEventArgs e)
    {
        Choice = LockDialogChoice.Primary;
        DialogResult = true;
        Close();
    }

    private void SecondaryBtn_Click(object sender, RoutedEventArgs e)
    {
        Choice = LockDialogChoice.Secondary;
        DialogResult = true;
        Close();
    }

    private void TertiaryBtn_Click(object sender, RoutedEventArgs e)
    {
        Choice = LockDialogChoice.Tertiary;
        DialogResult = false;
        Close();
    }

    private static LockDialogChoice ShowCore(Window? owner, LockMessageDialog dlg, SystemSound? sound)
    {
        if (owner != null && owner.IsLoaded && owner.IsVisible)
            dlg.Owner = owner;
        else
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        try { sound?.Play(); } catch { }
        dlg.ShowDialog();
        return dlg.Choice;
    }

    public static void ShowSuccess(Window? owner, string title, string message, string okText = "Done") =>
        ShowCore(owner, new LockMessageDialog(LockDialogKind.Success, title, message, okText), SystemSounds.Asterisk);

    public static void ShowWarning(Window? owner, string title, string message, string okText = "Got It") =>
        ShowCore(owner, new LockMessageDialog(LockDialogKind.Warning, title, message, okText), SystemSounds.Exclamation);

    public static void ShowError(Window? owner, string title, string message, string okText = "Close") =>
        ShowCore(owner, new LockMessageDialog(LockDialogKind.Error, title, message, okText), SystemSounds.Hand);

    public static bool ShowConfirm(Window? owner, string title, string message, string confirmText = "Delete", string cancelText = "Cancel") =>
        ShowCore(owner, new LockMessageDialog(LockDialogKind.Error, title, message, confirmText, cancelText), SystemSounds.Exclamation) == LockDialogChoice.Primary;

    public static LockDialogChoice ShowThreeWay(
        Window? owner,
        string title,
        string message,
        string primaryText,
        string secondaryText,
        string cancelText) =>
        ShowCore(owner, new LockMessageDialog(LockDialogKind.Warning, title, message, primaryText, secondaryText, cancelText), SystemSounds.Question);
}
