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

public partial class BackupManagerWindow : Window
{
    private readonly BackupService _backupService = new();
    private readonly ObservableCollection<BackupEntryListItem> _items = new();

    public BackupManagerWindow()
    {
        InitializeComponent();
        BackupsListView.ItemsSource = _items;
        BackupsListView.PreviewMouseRightButtonDown += BackupsListView_PreviewMouseRightButtonDown;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private void BackupsListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = (DependencyObject)e.OriginalSource;
        while (dep is not null && dep is not ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is ListViewItem { IsSelected: false } item)
        {
            BackupsListView.SelectedItems.Clear();
            item.IsSelected = true;
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_backupService.BackupRootFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_backupService.BackupRootFolder}\"") { UseShellExecute = true });
            SetStatus(L.F("Opened backup folder: {0}", _backupService.BackupRootFolder));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not open folder: {0}", ex.Message));
        }
    }

    private void BackupsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = BackupsListView.SelectedItems.Cast<BackupEntryListItem>().ToList();
        DeleteButton.IsEnabled = selected.Count > 0;
        RestoreButton.IsEnabled = selected.Count == 1 && selected[0].IsRegistryFile;
    }

    private async void ContextRestore_Click(object sender, RoutedEventArgs e) => await RestoreSelectedAsync();

    private async void RestoreButton_Click(object sender, RoutedEventArgs e) => await RestoreSelectedAsync();

    private async void ContextDelete_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async void DeleteButton_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync();

    private async Task RefreshAsync()
    {
        RefreshButton.IsEnabled = false;
        SetStatus(L.T("Loading saved backups..."));

        var entries = await Task.Run(() => _backupService.ListBackups());
        _items.Clear();
        foreach (var entry in entries)
            _items.Add(new BackupEntryListItem(entry));

        RefreshButton.IsEnabled = true;
        SetStatus(_items.Count == 0
            ? L.T("No backups saved yet.")
            : L.N(_items.Count, "{0} backup found.", "{0} backups found."));
    }

    private async Task RestoreSelectedAsync()
    {
        var selected = BackupsListView.SelectedItems.Cast<BackupEntryListItem>().ToList();
        if (selected.Count != 1 || !selected[0].IsRegistryFile)
        {
            SetStatus(L.T("Select exactly one .reg backup file to restore."));
            return;
        }

        var item = selected[0];
        var confirm = MessageBox.Show(
            L.F("Restore registry backup \"{0}\"?", item.Name) + "\n\n" +
            L.T("This merges the saved registry entries back into Windows."),
            L.T("Confirm restore"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Cancelled."));
            return;
        }

        RestoreButton.IsEnabled = false;
        SetStatus(L.F("Restoring {0}...", item.Name));

        var outcome = await _backupService.RestoreRegistryBackupAsync(item.Entry.FullPath);
        var line = outcome.Success
            ? L.F("{0}: restored.", item.Name)
            : L.F("{0}: FAILED - {1}", item.Name, outcome.Message);

        StepLogList.Items.Add(line);
        SetStatus(line);
        RestoreButton.IsEnabled = true;
    }

    private async Task DeleteSelectedAsync()
    {
        var selected = BackupsListView.SelectedItems.Cast<BackupEntryListItem>().ToList();
        if (selected.Count == 0)
        {
            SetStatus(L.T("Nothing is selected. Select one or more items first."));
            return;
        }

        var confirm = MessageBox.Show(
            L.F("Permanently delete {0}?", L.N(selected.Count, "{0} backup", "{0} backups")) + "\n\n" +
            string.Join(", ", selected.Select(s => s.Name)),
            L.T("Confirm delete"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Delete cancelled."));
            return;
        }

        DeleteButton.IsEnabled = false;
        RestoreButton.IsEnabled = false;
        StepLogList.Items.Clear();

        var deleted = 0;
        foreach (var item in selected)
        {
            var ok = await Task.Run(() => _backupService.DeleteBackup(item.Entry.FullPath, out var err) ? (true, null) : (false, err));
            if (ok.Item1)
            {
                deleted++;
                StepLogList.Items.Add(L.F("{0}: deleted.", item.Name));
            }
            else
            {
                StepLogList.Items.Add(L.F("{0}: FAILED - {1}", item.Name, ok.Item2));
            }
        }

        await RefreshAsync();
        SetStatus(L.F("Done. {0} of {1} deleted.", deleted, L.N(selected.Count, "{0} backup", "{0} backups")));
    }

    private void SetStatus(string message) => LiveAnnouncer.Announce(StatusText, message);
}
