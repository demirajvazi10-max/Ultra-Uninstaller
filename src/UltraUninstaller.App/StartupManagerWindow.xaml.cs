using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Services;

namespace UltraUninstaller.App;

public partial class StartupManagerWindow : Window
{
    private readonly StartupManagerService _startupManager = new();
    private readonly ObservableCollection<StartupItemListItem> _items = new();

    public StartupManagerWindow()
    {
        InitializeComponent();
        ResultsListView.ItemsSource = _items;
        ResultsListView.PreviewMouseRightButtonDown += ResultsListView_PreviewMouseRightButtonDown;
    }

    private void ResultsListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = (DependencyObject)e.OriginalSource;
        while (dep is not null && dep is not ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is ListViewItem { IsSelected: false } item)
        {
            ResultsListView.SelectedItems.Clear();
            item.IsSelected = true;
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    private void ResultsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var hasSelection = ResultsListView.SelectedItems.Count > 0;
        DisableSelectedButton.IsEnabled = hasSelection;
        EnableSelectedButton.IsEnabled = hasSelection;
        DeleteSelectedButton.IsEnabled = hasSelection;
    }

    private async Task ScanAsync()
    {
        ScanButton.IsEnabled = false;
        _items.Clear();
        StepLogList.Items.Clear();

        try
        {
            var results = await ScanProgressWindow.RunWithTextProgressAsync(
                this,
                L.T("Starting scan..."),
                (progress, ct) => _startupManager.ScanAsync(progress, ct));

            foreach (var item in results)
                _items.Add(new StartupItemListItem(item));

            var enabledCount = results.Count(r => r.IsEnabled);
            SetStatus(L.F("Found {0} ({1} enabled, {2} disabled).",
                L.N(results.Count, "{0} startup item", "{0} startup items"), enabledCount, results.Count - enabledCount));
        }
        catch (OperationCanceledException)
        {
            SetStatus(L.T("Scan cancelled."));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Scan failed: {0}", ex.Message));
        }
        finally
        {
            ScanButton.IsEnabled = true;
        }
    }

    private async void ContextDisableSelected_Click(object sender, RoutedEventArgs e) => await SetSelectedEnabledAsync(false);

    private async void ContextEnableSelected_Click(object sender, RoutedEventArgs e) => await SetSelectedEnabledAsync(true);

    private async void DisableSelectedButton_Click(object sender, RoutedEventArgs e) => await SetSelectedEnabledAsync(false);

    private async void EnableSelectedButton_Click(object sender, RoutedEventArgs e) => await SetSelectedEnabledAsync(true);

    private async void ContextDeleteSelected_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private void ContextOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        var selected = ResultsListView.SelectedItems.Cast<StartupItemListItem>().ToList();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one item to open its file location."));
            return;
        }

        var path = selected[0].Item.FilePath;
        if (!string.IsNullOrWhiteSpace(path))
            path = Environment.ExpandEnvironmentVariables(path);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            SetStatus(L.F("File path is not known or no longer exists for {0}.", selected[0].Name));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            SetStatus(L.F("Opened file location for {0}.", selected[0].Name));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not open folder: {0}", ex.Message));
        }
    }

    private void ContextShowDetails_Click(object sender, RoutedEventArgs e)
    {
        var selected = ResultsListView.SelectedItems.Cast<StartupItemListItem>().ToList();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one item to show its details."));
            return;
        }

        var item = selected[0].Item;
        var details = string.Join(Environment.NewLine, new[]
        {
            L.F("Name: {0}", item.Name),
            L.F("Source: {0}", selected[0].SourceDisplay),
            L.F("Status: {0}", selected[0].StatusDisplay),
            L.F("Trust: {0}", selected[0].TrustDisplay),
            L.F("Description: {0}", item.Description ?? L.T("(none)")),
            L.F("Publisher: {0}", item.Publisher ?? L.T("(unknown)")),
            L.F("File path: {0}", item.FilePath ?? L.T("(unknown)")),
        });

        MessageBox.Show(details, L.F("Details - {0}", item.Name), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ContextSearchOnline_Click(object sender, RoutedEventArgs e)
    {
        var selected = ResultsListView.SelectedItems.Cast<StartupItemListItem>().ToList();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one item to search online for information about it."));
            return;
        }

        var item = selected[0].Item;
        var searchTerms = string.Join(" ", new[] { item.Name, item.Publisher, "windows startup" }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var url = "https://www.bing.com/search?q=" + Uri.EscapeDataString(searchTerms);

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", url) { UseShellExecute = true });
            SetStatus(L.F("Opened a web search for {0} in your browser.", item.Name));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not open your browser: {0}", ex.Message));
        }
    }

    private async Task SetSelectedEnabledAsync(bool enable)
    {
        var selected = ResultsListView.SelectedItems.Cast<StartupItemListItem>()
            .Where(i => i.IsEnabled != enable)
            .ToList();

        if (selected.Count == 0)
        {
            SetStatus(enable ? L.T("Nothing selected needs to be enabled.") : L.T("Nothing selected needs to be disabled."));
            return;
        }

        var names = string.Join(", ", selected.Select(i => i.Name));
        var confirm = MessageBox.Show(
            (enable
                ? L.F("Enable {0}?", L.N(selected.Count, "{0} item", "{0} items"))
                : L.F("Disable {0}?", L.N(selected.Count, "{0} item", "{0} items"))) + "\n\n" + names + "\n\n" +
            L.T("This can always be reversed the same way."),
            enable ? L.T("Confirm enable") : L.T("Confirm disable"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Cancelled."));
            return;
        }

        DisableSelectedButton.IsEnabled = false;
        EnableSelectedButton.IsEnabled = false;
        DeleteSelectedButton.IsEnabled = false;
        StepLogList.Items.Clear();

        var succeeded = 0;
        var failures = new List<string>();

        foreach (var item in selected)
        {
            SetStatus(enable ? L.F("Enabling {0}...", item.Name) : L.F("Disabling {0}...", item.Name));

            var outcome = await _startupManager.SetEnabledAsync(item.Item, enable);

            if (outcome.Success)
            {
                succeeded++;
                StepLogList.Items.Add($"{item.Name}: {(enable ? L.T("enabled") : L.T("disabled"))}");
            }
            else
            {
                var line = L.F("{0}: FAILED - {1}", item.Name, outcome.Error);
                failures.Add(line);
                StepLogList.Items.Add(line);
            }
        }

        await ScanAsync();

        var summary = enable
            ? L.F("Done. {0} enabled.", L.N(succeeded, "{0} item", "{0} items"))
            : L.F("Done. {0} disabled.", L.N(succeeded, "{0} item", "{0} items"));
        if (failures.Count > 0)
            summary += " " + string.Join(" ", failures);
        if (succeeded > 0)
            summary += " " + L.T("The change takes effect the next time you sign in or restart Windows; programs that are already running keep running until then.");

        SetStatus(summary);
    }

    private async Task DeleteSelectedAsync()
    {
        var selected = ResultsListView.SelectedItems.Cast<StartupItemListItem>().ToList();
        if (selected.Count == 0)
        {
            SetStatus(L.T("Nothing is selected. Select one or more items first."));
            return;
        }

        var names = string.Join(", ", selected.Select(i => i.Name));
        var confirm = MessageBox.Show(
            L.F("Delete {0} from startup?", L.N(selected.Count, "{0} item", "{0} items")) + "\n\n" + names + "\n\n" +
            L.T("Registry Run entries are backed up as a .reg file first, and Startup shortcuts are sent to the Recycle Bin."),
            L.T("Confirm removal"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Cancelled."));
            return;
        }

        DisableSelectedButton.IsEnabled = false;
        EnableSelectedButton.IsEnabled = false;
        DeleteSelectedButton.IsEnabled = false;
        StepLogList.Items.Clear();

        var succeeded = 0;
        var failures = new List<string>();

        foreach (var item in selected)
        {
            SetStatus(L.F("Removing {0}...", item.Name));

            var outcome = await _startupManager.DeleteAsync(item.Item);
            if (outcome.Success)
            {
                succeeded++;
                var line = $"{item.Name}: {L.T("removed")}" +
                           (outcome.BackupPath is not null ? " " + L.F("(backed up to {0})", outcome.BackupPath) : string.Empty);
                StepLogList.Items.Add(line);
            }
            else
            {
                var line = L.F("{0}: FAILED - {1}", item.Name, outcome.Error);
                failures.Add(line);
                StepLogList.Items.Add(line);
            }
        }

        await ScanAsync();

        var summary = L.F("Done. {0} of {1} removed.", succeeded, L.N(selected.Count, "{0} item", "{0} items"));
        if (failures.Count > 0)
            summary += " " + string.Join(" ", failures);

        SetStatus(summary);
    }

    private void SetStatus(string message) => LiveAnnouncer.Announce(StatusText, message);
}
