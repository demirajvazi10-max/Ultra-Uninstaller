using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;
using UltraUninstaller.Core.Services;

namespace UltraUninstaller.App;

public partial class DiskAnalyzerWindow : Window
{
    private readonly DiskSpaceAnalyzerService _analyzer = new();
    private readonly ForceDeleteService _forceDelete = new();
    private readonly ObservableCollection<FolderSizeItem> _items = new();
    private bool _scanInProgress;

    public DiskAnalyzerWindow(string? initialPath = null)
    {
        InitializeComponent();
        ResultsListView.ItemsSource = _items;
        ResultsListView.PreviewMouseRightButtonDown += ResultsListView_PreviewMouseRightButtonDown;

        PathBox.Text = initialPath ?? Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        if (initialPath is not null)
        {
            Loaded += async (_, _) => await ScanCurrentPathAsync();
        }
        else
        {
            SetStatus(L.F("Ready. Path is set to {0}. Press Scan or Enter to begin.", PathBox.Text));
        }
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

    private async void ScanButton_Click(object sender, RoutedEventArgs e) => await ScanCurrentPathAsync();

    private async void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = L.T("Select folder to analyze"),
        };

        var current = PathBox.Text.Trim();
        if (Directory.Exists(current))
            dialog.InitialDirectory = current;

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            PathBox.Text = dialog.FolderName;
            await ScanCurrentPathAsync();
        }
    }

    private async void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await ScanCurrentPathAsync();
    }

    private async void UpButton_Click(object sender, RoutedEventArgs e) => await GoUpOneLevelAsync();

    private async Task GoUpOneLevelAsync()
    {
        var current = PathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(current))
        {
            SetStatus(L.T("Already at the top of the drive."));
            return;
        }

        DirectoryInfo? parent;
        try
        {
            parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(current));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not go up from this path: {0}", ex.Message));
            return;
        }

        if (parent is null)
        {
            SetStatus(L.T("Already at the top of the drive."));
            return;
        }

        PathBox.Text = parent.FullName;
        await ScanCurrentPathAsync();
    }

    private void ResultsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var hasSelection = ResultsListView.SelectedItems.Count > 0;
        DeleteSelectedButton.IsEnabled = hasSelection;
        ForceDeleteSelectedButton.IsEnabled = hasSelection;
    }

    private async void ResultsListView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await DrillIntoCurrentRowAsync();
        }
        else if (e.Key == Key.Back)
        {
            e.Handled = true;
            await GoUpOneLevelAsync();
        }
        else if (e.Key == Key.Delete && DeleteSelectedButton.IsEnabled)
        {
            await DeleteSelectedAsync();
        }
    }

    private async void ResultsListView_MouseDoubleClick(object sender, MouseButtonEventArgs e) => await DrillIntoCurrentRowAsync();

    private async void ContextOpenFolder_Click(object sender, RoutedEventArgs e) => await DrillIntoCurrentRowAsync();

    private void ContextOpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        var selected = ResultsListView.SelectedItems.Cast<FolderSizeItem>().ToList();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one folder to open in File Explorer."));
            return;
        }

        var folder = selected[0].FullPath;
        if (!Directory.Exists(folder))
        {
            SetStatus(L.F("Folder not found: {0}", folder));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            SetStatus(L.F("Opened {0} in File Explorer.", selected[0].Name));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not open folder: {0}", ex.Message));
        }
    }

    private async void ContextDeleteSelected_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async void DeleteSelectedButton_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async void ContextForceDeleteSelected_Click(object sender, RoutedEventArgs e) => await ForceDeleteSelectedAsync();

    private async void ForceDeleteSelectedButton_Click(object sender, RoutedEventArgs e) => await ForceDeleteSelectedAsync();

    private async Task DrillIntoCurrentRowAsync()
    {
        if (ResultsListView.SelectedItems.Count != 1)
            return;

        if (ResultsListView.SelectedItems[0] is not FolderSizeItem item || !item.IsDrillable)
            return;

        PathBox.Text = item.FullPath;
        await ScanCurrentPathAsync();
    }

    private async Task ScanCurrentPathAsync()
    {
        if (_scanInProgress)
            return;

        var path = PathBox.Text.Trim();

        if (!Directory.Exists(path))
        {
            SetStatus(L.F("Folder not found: {0}", path));
            return;
        }

        _scanInProgress = true;
        ScanButton.IsEnabled = false;
        BrowseButton.IsEnabled = false;
        UpButton.IsEnabled = false;
        _items.Clear();
        SetStatus(L.F("Scanning {0}...", path));

        try
        {
            var results = await ScanProgressWindow.RunWithScanProgressAsync(
                this,
                (progress, ct) => _analyzer.ScanAsync(path, progress, ct));

            foreach (var entry in results)
                _items.Add(new FolderSizeItem(entry));

            SetStatus(results.Count == 0
                ? L.F("No subfolders found in {0}.", path)
                : L.F("Scan complete. {0} found in {1}, largest first.", L.N(results.Count, "{0} item", "{0} items"), path));
        }
        catch (OperationCanceledException)
        {
            SetStatus(L.T("Scan cancelled."));
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus(L.F("Access denied while scanning {0}. Try running UltraUninstaller as administrator.", path));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Scan failed: {0}", ex.Message));
        }
        finally
        {
            ScanButton.IsEnabled = true;
            BrowseButton.IsEnabled = true;
            UpButton.IsEnabled = true;
            _scanInProgress = false;
        }
    }

    private async Task DeleteSelectedAsync()
    {
        var selected = ResultsListView.SelectedItems.Cast<FolderSizeItem>().ToList();
        if (selected.Count == 0)
        {
            SetStatus(L.T("Nothing is selected. Select one or more rows first."));
            return;
        }

        var totalGb = selected.Sum(i => i.SizeGb);
        var names = string.Join(", ", selected.Select(i => i.Name));
        var confirm = MessageBox.Show(
            L.F("Send {0} to the Recycle Bin, totaling about {1:0.##} GB?", L.N(selected.Count, "{0} item", "{0} items"), totalGb) + "\n\n" + names,
            L.T("Confirm delete"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Delete cancelled."));
            return;
        }

        DeleteSelectedButton.IsEnabled = false;
        ForceDeleteSelectedButton.IsEnabled = false;
        SetStatus(L.F("Deleting {0} to the Recycle Bin.", L.N(selected.Count, "{0} item", "{0} items")));

        var outcomes = new List<DeleteOutcome>();
        var folderRows = selected.Where(i => i.IsDrillable).Select(i => i.FullPath).ToList();
        if (folderRows.Count > 0)
            outcomes.AddRange(await _analyzer.DeleteToRecycleBinAsync(folderRows));

        foreach (var looseRow in selected.Where(i => !i.IsDrillable))
            outcomes.AddRange(await _analyzer.DeleteLooseFilesToRecycleBinAsync(looseRow.FullPath));

        var succeeded = outcomes.Count(o => o.Success);
        var failed = outcomes.Where(o => !o.Success).ToList();

        var summary = failed.Count == 0
            ? L.F("{0} sent to the Recycle Bin.", L.N(succeeded, "{0} item", "{0} items"))
            : L.F("{0} deleted, {1} failed: {2}", L.N(succeeded, "{0} item", "{0} items"), failed.Count, string.Join("; ", failed.Select(f => $"{Path.GetFileName(f.Path)} - {f.Error}")));

        await ScanCurrentPathAsync();
        SetStatus(summary);
    }

    private async Task ForceDeleteSelectedAsync()
    {
        var selected = ResultsListView.SelectedItems.Cast<FolderSizeItem>().ToList();
        if (selected.Count == 0)
        {
            SetStatus(L.T("Nothing is selected. Select one or more rows first."));
            return;
        }

        if (selected.Any(i => !i.IsDrillable))
        {
            SetStatus(L.T("Force delete works on folders only. Use normal delete for the files directly in this folder."));
            return;
        }

        var protectedRows = selected.Where(i => PathSafety.IsProtected(i.FullPath)).ToList();
        if (protectedRows.Count > 0)
        {
            SetStatus(L.F("Not allowed: {0} is a Windows system folder or a main user folder, so UltraUninstaller will not force delete it.",
                string.Join(", ", protectedRows.Select(i => i.Name))));
            return;
        }

        var names = string.Join(", ", selected.Select(i => i.Name));
        var confirm = MessageBox.Show(
            L.F("Force delete {0}?", L.N(selected.Count, "{0} item", "{0} items")) + "\n\n" + names + "\n\n" +
            L.T("This tries progressively stronger methods for folders that a normal " +
                "delete can't remove - including detaching orphaned Windows image mounts " +
                "(WinPE/WIM/VHD), resetting ownership and permissions, a permanent delete " +
                "that bypasses the Recycle Bin, and as a last resort, scheduling deletion " +
                "for your next restart. This can take a while and some steps need " +
                "administrator rights."),
            L.T("Confirm force delete"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Force delete cancelled."));
            return;
        }

        DeleteSelectedButton.IsEnabled = false;
        ForceDeleteSelectedButton.IsEnabled = false;
        StepLogList.Items.Clear();

        var summaries = new List<string>();

        foreach (var item in selected)
        {
            SetStatus(L.F("Force deleting {0}...", item.Name));

            var result = await _forceDelete.ForceDeleteAsync(item.FullPath, step =>
            {
                Dispatcher.Invoke(() =>
                {
                    var line = string.IsNullOrEmpty(step.Detail) ? step.Description : $"{step.Description} ({step.Detail})";
                    StepLogList.Items.Add($"{item.Name}: {line}");
                    SetStatus(step.Description);
                });
            });

            var summary = result.Success
                ? L.F("{0} was removed ({1}).", item.Name, DescribeForceLayer(result.LayerUsed))
                : L.F("{0} could not be removed. {1}", item.Name, result.FailureReason);
            summaries.Add(summary);
            SetStatus(summary);
        }

        await ScanCurrentPathAsync();
        SetStatus(string.Join(" ", summaries));
    }

    private static string DescribeForceLayer(ForceDeleteLayer layer) => layer switch
    {
        ForceDeleteLayer.RecycleBin => L.T("normal delete"),
        ForceDeleteLayer.ImageMountCleanup => L.T("after clearing an orphaned image mount"),
        ForceDeleteLayer.OwnershipReset => L.T("after resetting ownership and permissions"),
        ForceDeleteLayer.PermanentDelete => L.T("permanent delete"),
        ForceDeleteLayer.ScheduledOnReboot => L.T("scheduled for deletion on your next restart"),
        _ => L.T("an unknown method"),
    };

    private void SetStatus(string message) => LiveAnnouncer.Announce(StatusText, message);
}
