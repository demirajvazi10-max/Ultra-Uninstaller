using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;
using UltraUninstaller.Core.Services;

namespace UltraUninstaller.App;

public partial class RegistryBrowserWindow : Window
{
    private readonly RegistryBrowserService _browser = new();
    private readonly ObservableCollection<RegistryNodeListItem> _items = new();
    private string? _currentPath;

    public RegistryBrowserWindow()
    {
        InitializeComponent();
        NodesListView.ItemsSource = _items;
        NodesListView.PreviewMouseRightButtonDown += NodesListView_PreviewMouseRightButtonDown;
        ShowRootHives();
    }

    private void NodesListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = (DependencyObject)e.OriginalSource;
        while (dep is not null && dep is not ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is ListViewItem { IsSelected: false } item)
        {
            NodesListView.SelectedItems.Clear();
            item.IsSelected = true;
        }
    }

    private void GoButton_Click(object sender, RoutedEventArgs e) => NavigateTo(PathBox.Text.Trim());

    private void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            NavigateTo(PathBox.Text.Trim());
    }

    private void RootsButton_Click(object sender, RoutedEventArgs e) => ShowRootHives();

    private void UpButton_Click(object sender, RoutedEventArgs e) => NavigateUp();

    private void NodesListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = NodesListView.SelectedItems.Cast<RegistryNodeListItem>().ToList();
        var atRootList = _currentPath is null;
        DeleteSelectedButton.IsEnabled = !atRootList && selected.Count > 0;
        ForceDeleteButton.IsEnabled = !atRootList && selected.Count > 0 && selected.All(s => s.IsSubKey);
    }

    private void NodesListView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DrillIntoSelected();
        }
        else if (e.Key == Key.Back)
        {
            NavigateUp();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && DeleteSelectedButton.IsEnabled)
        {
            _ = DeleteSelectedAsync(forceKeys: false);
        }
    }

    private void NodesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e) => DrillIntoSelected();

    private void ContextOpenKey_Click(object sender, RoutedEventArgs e) => DrillIntoSelected();

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync(forceKeys: false);

    private async void ContextDeleteSelected_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync(forceKeys: false);

    private async void ForceDeleteButton_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync(forceKeys: true);

    private async void ContextForceDelete_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync(forceKeys: true);

    private void ShowRootHives()
    {
        _currentPath = null;
        PathBox.Text = string.Empty;
        _items.Clear();

        foreach (var hive in RegistryBrowserService.RootHiveNames)
        {
            _items.Add(new RegistryNodeListItem(new RegistryNode
            {
                Kind = RegistryNodeKind.SubKey,
                Name = hive,
                FullPath = hive,
            }));
        }

        DeleteSelectedButton.IsEnabled = false;
        ForceDeleteButton.IsEnabled = false;
        SetStatus(L.T("Showing root registry hives. Press Enter on a hive to open it."));
    }

    private void NavigateUp()
    {
        if (string.IsNullOrWhiteSpace(_currentPath))
        {
            SetStatus(L.T("Already at the root hives."));
            return;
        }

        var idx = _currentPath.LastIndexOf('\\');
        if (idx < 0)
        {
            ShowRootHives();
            return;
        }

        NavigateTo(_currentPath[..idx]);
    }

    private void DrillIntoSelected()
    {
        if (NodesListView.SelectedItems.Count != 1)
            return;

        if (NodesListView.SelectedItems[0] is not RegistryNodeListItem item || !item.IsSubKey)
            return;

        NavigateTo(item.Node.FullPath);
    }

    private void NavigateTo(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            ShowRootHives();
            return;
        }

        try
        {
            var (subKeys, values) = _browser.ListChildren(path);
            _currentPath = path;
            PathBox.Text = path;

            _items.Clear();
            foreach (var k in subKeys)
                _items.Add(new RegistryNodeListItem(k));
            foreach (var v in values)
                _items.Add(new RegistryNodeListItem(v));

            SetStatus(L.F("Opened {0}: {1}, {2}.",
                path,
                L.N(subKeys.Count, "{0} subkey", "{0} subkeys"),
                L.N(values.Count, "{0} value", "{0} values")));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not open registry path: {0}", ex.Message));
        }
    }

    private void ContextCopyPath_Click(object sender, RoutedEventArgs e)
    {
        var selected = NodesListView.SelectedItems.Cast<RegistryNodeListItem>().ToList();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one item to copy its path."));
            return;
        }

        Clipboard.SetText(selected[0].Node.FullPath);
        SetStatus(L.F("Copied path: {0}", selected[0].Node.FullPath));
    }

    private void ContextShowDetails_Click(object sender, RoutedEventArgs e)
    {
        var selected = NodesListView.SelectedItems.Cast<RegistryNodeListItem>().ToList();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one item to show its details."));
            return;
        }

        var item = selected[0];
        var details = string.Join(Environment.NewLine, new[]
        {
            L.F("Name: {0}", item.Name),
            L.F("Type: {0}", item.KindDisplay),
            L.F("Registry path: {0}", item.Node.FullPath),
            L.F("Details: {0}", item.DetailsDisplay),
        });

        MessageBox.Show(details, L.F("Details - {0}", item.Name), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task DeleteSelectedAsync(bool forceKeys)
    {
        if (_currentPath is null)
            return;

        var selected = NodesListView.SelectedItems.Cast<RegistryNodeListItem>().ToList();
        if (selected.Count == 0)
        {
            SetStatus(L.T("Nothing is selected. Select one or more items first."));
            return;
        }

        if (forceKeys && selected.Any(s => !s.IsSubKey))
        {
            SetStatus(L.T("Force delete works on registry keys only, not individual values."));
            return;
        }

        var names = string.Join(", ", selected.Select(s => s.Name));
        var countText = L.N(selected.Count, "{0} registry item", "{0} registry items");
        var question = forceKeys
            ? L.F("Force delete {0} (grant permissions and delete)?", countText)
            : L.F("Delete {0}?", countText);

        var confirm = MessageBox.Show(
            question + "\n\n" + names + "\n\n" +
            L.T("Each one is backed up as a .reg file first, so it can always be restored by double-clicking the backup file."),
            L.T("Confirm removal"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Cancelled."));
            return;
        }

        DeleteSelectedButton.IsEnabled = false;
        ForceDeleteButton.IsEnabled = false;
        StepLogList.Items.Clear();

        var succeeded = 0;

        foreach (var item in selected)
        {
            SetStatus(L.F("Removing {0}...", item.Name));

            RegistryDeleteOutcome outcome;
            if (item.IsSubKey)
            {
                outcome = forceKeys
                    ? await _browser.ForceDeleteSubKeyAsync(_currentPath, item.Name)
                    : await _browser.DeleteSubKeyAsync(_currentPath, item.Name);
            }
            else
            {
                outcome = await _browser.DeleteValueAsync(_currentPath, item.Name);
            }

            var line = outcome.Success
                ? $"{item.Name}: {L.T("removed")}" + (outcome.BackupPath is not null ? " " + L.F("(backed up to {0})", outcome.BackupPath) : "")
                : L.F("{0}: FAILED - {1}", item.Name, outcome.Error);

            StepLogList.Items.Add(line);

            if (outcome.Success)
                succeeded++;
        }

        NavigateTo(_currentPath);
        SetStatus(L.F("Done. {0} of {1} changed.", succeeded, L.N(selected.Count, "{0} item", "{0} items")));
    }

    private void SetStatus(string message) => LiveAnnouncer.Announce(StatusText, message);
}
