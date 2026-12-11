using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using VibeWorkers.Models;
using VibeWorkers.Services;

namespace VibeWorkers.Views;

public partial class SwapScreensDialog : Window
{
    private readonly List<DisplayScreenInfo> _monitors;

    public DisplayScreenInfo? SelectedScreenA => ScreenACombo.SelectedIndex >= 0 ? _monitors[ScreenACombo.SelectedIndex] : null;
    public DisplayScreenInfo? SelectedScreenB => ScreenBCombo.SelectedIndex >= 0 ? _monitors[ScreenBCombo.SelectedIndex] : null;
    public bool ScaleProportionally => ScaleProportionalCheck.IsChecked == true;
    public bool MoveLinkedWindows => MoveLinkedWindowsCheck.IsChecked == true;

    public SwapScreensDialog(string layoutName, List<DisplayScreenInfo> monitors, IReadOnlyList<ZoneRect> zones, DisplayScreenInfo? initialScreenA)
    {
        InitializeComponent();
        _monitors = monitors;
        TitleHeaderText.Text = $"SWAP SCREENS  —  {layoutName.ToUpperInvariant()}";

        SourceInitialized += (_, _) => Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle);

        foreach (var mon in _monitors)
        {
            int count = zones.Count(z =>
            {
                var target = MonitorService.FindMonitorForZone(z, _monitors);
                return target != null && string.Equals(target.DeviceName, mon.DeviceName, StringComparison.OrdinalIgnoreCase);
            });
            string label = $"{mon.ShortLabel} ({mon.ResolutionLabel})  •  {count} zone(s)";
            ScreenACombo.Items.Add(label);
            ScreenBCombo.Items.Add(label);
        }

        int idxA = initialScreenA != null
            ? Math.Max(0, _monitors.FindIndex(m => string.Equals(m.DeviceName, initialScreenA.DeviceName, StringComparison.OrdinalIgnoreCase)))
            : 0;
        int idxB = (idxA + 1) % _monitors.Count;

        ScreenACombo.SelectedIndex = idxA;
        ScreenBCombo.SelectedIndex = idxB;

        FlipOuterBtn.Visibility = _monitors.Count >= 3 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtonState();
    }

    private void Combo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtonState();

    private void UpdateButtonState()
    {
        if (SwapNowBtn == null) return;
        SwapNowBtn.IsEnabled = ScreenACombo.SelectedIndex >= 0 &&
                               ScreenBCombo.SelectedIndex >= 0 &&
                               ScreenACombo.SelectedIndex != ScreenBCombo.SelectedIndex;
    }

    private void FlipOuter_Click(object sender, RoutedEventArgs e)
    {
        if (_monitors.Count < 2) return;
        ScreenACombo.SelectedIndex = 0;
        ScreenBCombo.SelectedIndex = _monitors.Count - 1;
        DialogResult = true;
        Close();
    }

    private void SwapNow_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedScreenA == null || SelectedScreenB == null || ScreenACombo.SelectedIndex == ScreenBCombo.SelectedIndex)
            return;

        DialogResult = true;
        Close();
    }
}
