using System.Windows;
using System.Windows.Interop;
using VibeWorkers.Models;
using VibeWorkers.Services;

namespace VibeWorkers.Views;

public partial class LockMultiListDialog : Window
{
    private class SelectableListRow
    {
        public LockListProfile Profile { get; init; } = null!;
        public string Name => Profile.Name;
        public int ValidCount { get; init; }
        public bool HasItems => ValidCount > 0;
        public string Subtitle => HasItems ? $"{ValidCount} target(s) ready to lock" : "Empty list";
        public string CountBadge => $"{ValidCount} item(s)";
        public bool IsSelected { get; set; }
    }

    private readonly List<SelectableListRow> _rows = new();
    public List<LockListProfile> SelectedLists { get; } = new();

    public LockMultiListDialog(IEnumerable<LockListProfile> lists, string defaultSelectedId)
    {
        InitializeComponent();

        foreach (var list in lists)
        {
            int count = list.Items.Count(i => !string.IsNullOrWhiteSpace(i.Path));
            _rows.Add(new SelectableListRow
            {
                Profile = list,
                ValidCount = count,
                IsSelected = count > 0 && list.Id == defaultSelectedId
            });
        }

        ListsItemsControl.ItemsSource = _rows;
        SourceInitialized += (_, _) => Win32Native.ApplyUnrealDarkTitleBar(new WindowInteropHelper(this).Handle);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        SelectedLists.Clear();
        foreach (var r in _rows.Where(x => x.IsSelected && x.HasItems))
            SelectedLists.Add(r.Profile);

        if (SelectedLists.Count == 0)
        {
            LockMessageDialog.ShowWarning(this, "No Lists Selected", "Please select at least one non-empty list to lock.");
            return;
        }

        DialogResult = true;
        Close();
    }
}
