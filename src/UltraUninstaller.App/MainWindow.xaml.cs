using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;
using UltraUninstaller.Core.Services;

namespace UltraUninstaller.App;

public partial class MainWindow : Window
{
    private readonly InstalledAppScanner _scanner = new();
    private readonly ForceUninstallOrchestrator _orchestrator = new();
    private readonly ForceRemovalService _forceRemoval = new();
    private readonly ShellIntegrationService _shellIntegration = new();

    private List<InstalledAppListItem> _allApps = new();
    private CancellationTokenSource? _uninstallCts;
    private GridViewColumnHeader? _lastSortHeader;
    private ListSortDirection _lastSortDirection = ListSortDirection.Ascending;

    public MainWindow()
    {
        InitializeComponent();
        SyncShellIntegrationMenuState();
        SyncLanguageMenuState();

        // Right-click on an unselected row should select just that row (like Explorer),
        // so the context menu always acts on the item under the mouse pointer.
        AppListView.PreviewMouseRightButtonDown += AppListView_PreviewMouseRightButtonDown;
        Loaded += async (_, _) => await LoadAllAppsAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAllAppsAsync();

    private async void IncludeStoreAppsCheckBox_Click(object sender, RoutedEventArgs e) => await LoadAllAppsAsync();

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchBox.Focus();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = string.Empty;
            e.Handled = true;
        }
    }

    private void AppListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UninstallButton.IsEnabled = _uninstallCts is null && AppListView.SelectedItems.Count > 0;
    }

    private void AppListView_ColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader header || header.Column is null)
            return;

        if (header.Column.DisplayMemberBinding is not Binding binding || binding.Path is null)
            return;

        var property = binding.Path.Path;
        var direction = header == _lastSortHeader && _lastSortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;

        _lastSortHeader = header;
        _lastSortDirection = direction;

        var sorted = SortItems(GetFilteredApps(), property, direction);
        AppListView.ItemsSource = sorted;
    }

    private static List<InstalledAppListItem> SortItems(
        IEnumerable<InstalledAppListItem> items,
        string property,
        ListSortDirection direction)
    {
        IOrderedEnumerable<InstalledAppListItem> ordered = property switch
        {
            nameof(InstalledAppListItem.EstimatedSizeDisplay) => direction == ListSortDirection.Ascending
                ? items.OrderBy(i => i.App.EstimatedSizeKb ?? -1)
                : items.OrderByDescending(i => i.App.EstimatedSizeKb ?? -1),
            nameof(InstalledAppListItem.DisplayVersion) => direction == ListSortDirection.Ascending
                ? items.OrderBy(i => i.DisplayVersion ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(i => i.DisplayVersion ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            nameof(InstalledAppListItem.Publisher) => direction == ListSortDirection.Ascending
                ? items.OrderBy(i => i.Publisher ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(i => i.Publisher ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            nameof(InstalledAppListItem.InstallerTypeDisplay) => direction == ListSortDirection.Ascending
                ? items.OrderBy(i => i.InstallerTypeDisplay, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(i => i.InstallerTypeDisplay, StringComparer.OrdinalIgnoreCase),
            nameof(InstalledAppListItem.InstallLocation) => direction == ListSortDirection.Ascending
                ? items.OrderBy(i => i.InstallLocation ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(i => i.InstallLocation ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            _ => direction == ListSortDirection.Ascending
                ? items.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                : items.OrderByDescending(i => i.DisplayName, StringComparer.OrdinalIgnoreCase),
        };

        return ordered.ToList();
    }

    private void AppListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = (DependencyObject)e.OriginalSource;
        while (dep is not null && dep is not ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);

        if (dep is ListViewItem { IsSelected: false } item)
        {
            AppListView.SelectedItems.Clear();
            item.IsSelected = true;
        }
    }

    private List<InstalledAppListItem> GetFilteredApps()
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(query))
            return _allApps;

        return _allApps
            .Where(a => a.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || (a.Publisher?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();
    }

    private void ApplyFilter()
    {
        var filtered = GetFilteredApps();
        AppListView.ItemsSource = filtered;

        var query = SearchBox.Text?.Trim() ?? string.Empty;
        SetStatus(string.IsNullOrEmpty(query)
            ? L.N(filtered.Count, "{0} installed program loaded.", "{0} installed programs loaded.")
            : L.N(filtered.Count, "Found {0} program.", "Found {0} programs."));
    }

    private async Task LoadAllAppsAsync()
    {
        RefreshButton.IsEnabled = false;
        IncludeStoreAppsCheckBox.IsEnabled = false;
        SetStatus(L.T("Loading installed programs..."));

        try
        {
            var includeStore = IncludeStoreAppsCheckBox.IsChecked == true;
            var results = await _scanner.ScanAllAsync(includeStore);
            _allApps = results.Select(a => new InstalledAppListItem(a)).ToList();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not load installed programs: {0}", ex.Message));
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            IncludeStoreAppsCheckBox.IsEnabled = true;
        }
    }

    private List<InstalledAppListItem> GetSelectedApps() =>
        AppListView.SelectedItems.Cast<InstalledAppListItem>().ToList();

    private async void UninstallButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApps();
        if (selected.Count == 0)
            return;

        await UninstallItemsAsync(selected, forceAllowed: AllowForceRemovalCheckBox.IsChecked == true);
    }

    private void CancelUninstallButton_Click(object sender, RoutedEventArgs e)
    {
        _uninstallCts?.Cancel();
        CancelUninstallButton.IsEnabled = false;
        SetStatus(L.T("Cancelling uninstall..."));
    }

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (StepLogList.Items.Count == 0)
        {
            SetStatus(L.T("The step log is empty."));
            return;
        }

        var lines = StepLogList.Items.Cast<object>().Select(i => i.ToString() ?? string.Empty);
        Clipboard.SetText(string.Join(Environment.NewLine, lines));
        SetStatus(L.T("Copied step log to the clipboard."));
    }

    // --- Context menu handlers ---------------------------------------------------

    private async void ContextUninstallSilent_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApps();
        if (selected.Count == 0)
        {
            SetStatus(L.T("No program selected."));
            return;
        }

        await UninstallItemsAsync(selected, forceAllowed: AllowForceRemovalCheckBox.IsChecked == true);
    }

    private async void ContextForceUninstall_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApps();
        if (selected.Count == 0)
        {
            SetStatus(L.T("No program selected."));
            return;
        }

        await UninstallItemsAsync(selected, forceAllowed: true);
    }

    private void ContextOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApps();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one program to open its install folder."));
            return;
        }

        var folder = selected[0].InstallLocation;
        if (string.IsNullOrWhiteSpace(folder) || !System.IO.Directory.Exists(folder))
        {
            SetStatus(L.F("Install folder is not known or no longer exists for {0}.", selected[0].DisplayName));
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            SetStatus(L.F("Opened install folder for {0}.", selected[0].DisplayName));
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not open folder: {0}", ex.Message));
        }
    }

    private void ContextCopyUninstallString_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApps();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one program to copy its uninstall string."));
            return;
        }

        var app = selected[0].App;
        var value = app.UninstallString ?? app.QuietUninstallString;

        if (string.IsNullOrWhiteSpace(value))
        {
            SetStatus(L.F("{0} has no uninstall string in the registry.", app.DisplayName));
            return;
        }

        Clipboard.SetText(value);
        SetStatus(L.F("Copied uninstall string for {0} to the clipboard.", app.DisplayName));
    }

    private void ContextShowDetails_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedApps();
        if (selected.Count != 1)
        {
            SetStatus(L.T("Select exactly one program to show its details."));
            return;
        }

        var app = selected[0].App;
        var unknown = L.T("(unknown)");
        var none = L.T("(none)");
        var details = string.Join(Environment.NewLine, new[]
        {
            L.F("Name: {0}", app.DisplayName),
            L.F("Version: {0}", app.DisplayVersion ?? unknown),
            L.F("Publisher: {0}", app.Publisher ?? unknown),
            L.F("Installer: {0}", selected[0].InstallerTypeDisplay),
            L.F("Install location: {0}", app.InstallLocation ?? unknown),
            L.F("Estimated size: {0}", app.EstimatedSizeKb is long kb ? string.Format(L.Culture, "{0:0.#} MB", kb / 1024.0) : unknown),
            L.F("Install date: {0}", app.InstallDate ?? unknown),
            L.F("Uninstall string: {0}", app.UninstallString ?? none),
            L.F("Quiet uninstall string: {0}", app.QuietUninstallString ?? none),
            L.F("Registry path: {0}", app.FullRegistryPath),
        });

        MessageBox.Show(details, L.F("Details - {0}", app.DisplayName), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // --- File menu handlers ---------------------------------------------------------

    private void AboutMenuItem_Click(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void ExitMenuItem_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    // --- Tools menu handlers -------------------------------------------------------

    private void SystemHealthMenuItem_Click(object sender, RoutedEventArgs e) => new HealthDashboardWindow { Owner = this }.Show();

    private void DiskSpaceAnalyzerMenuItem_Click(object sender, RoutedEventArgs e) => new DiskAnalyzerWindow { Owner = this }.Show();

    private void RegistryCleanerMenuItem_Click(object sender, RoutedEventArgs e) => new RegistryCleanerWindow { Owner = this }.Show();

    private void RegistryBrowserMenuItem_Click(object sender, RoutedEventArgs e) => new RegistryBrowserWindow { Owner = this }.Show();

    private void StartupManagerMenuItem_Click(object sender, RoutedEventArgs e) => new StartupManagerWindow { Owner = this }.Show();

    private void JunkCleanerMenuItem_Click(object sender, RoutedEventArgs e) => new JunkCleanerWindow { Owner = this }.Show();

    private void BackupManagerMenuItem_Click(object sender, RoutedEventArgs e) => new BackupManagerWindow { Owner = this }.Show();

    private void ShellIntegrationMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_shellIntegration.IsRegistered())
            {
                _shellIntegration.Unregister();
                SetStatus(L.T("Removed 'Analyze size with UltraUninstaller' from the Explorer right-click menu."));
            }
            else
            {
                var exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(exePath))
                {
                    SetStatus(L.T("Could not determine UltraUninstaller's own path to register."));
                    return;
                }

                _shellIntegration.Register(exePath);
                SetStatus(L.T("Added 'Analyze size with UltraUninstaller' to the Explorer right-click menu on folders."));
            }
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not change Explorer integration: {0}", ex.Message));
        }

        SyncShellIntegrationMenuState();
    }

    private void SyncShellIntegrationMenuState()
    {
        try
        {
            ShellIntegrationMenuItem.IsChecked = _shellIntegration.IsRegistered();
        }
        catch
        {
            // Non-fatal
        }
    }

    // --- Shared uninstall pipeline --------------------------------------------------

    private async Task UninstallItemsAsync(List<InstalledAppListItem> selected, bool forceAllowed)
    {
        var names = string.Join(", ", selected.Select(s => s.DisplayName));
        var confirmMessage = selected.Count == 1
            ? L.F("Uninstall {0}?", names)
            : L.F("Uninstall {0} selected programs: {1}?", selected.Count, names);

        var confirm = MessageBox.Show(confirmMessage, L.T("Confirm uninstall"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
        {
            SetStatus(L.T("Uninstall cancelled."));
            return;
        }

        _uninstallCts = new CancellationTokenSource();
        UninstallButton.IsEnabled = false;
        CancelUninstallButton.IsEnabled = true;
        RefreshButton.IsEnabled = false;
        IncludeStoreAppsCheckBox.IsEnabled = false;
        StepLogList.Items.Clear();

        var options = new ForceUninstallOptions { AllowForceRemoval = forceAllowed };
        var scanLeftovers = ScanLeftoversCheckBox.IsChecked == true;
        var summaries = new List<string>();

        try
        {
            foreach (var item in selected)
            {
                if (_uninstallCts.IsCancellationRequested)
                    break;

                SetStatus(L.F("Starting uninstall of {0}.", item.DisplayName));

                UninstallResult result;
                try
                {
                    result = await _orchestrator.UninstallAsync(item.App, options, step =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            var line = string.IsNullOrEmpty(step.Detail) ? step.Description : $"{step.Description} ({step.Detail})";
                            AddLogLine(line);
                            SetStatus(step.Description);
                        });
                    }, _uninstallCts.Token);
                }
                catch (OperationCanceledException)
                {
                    var cancelledMsg = L.F("{0}: uninstall cancelled.", item.DisplayName);
                    summaries.Add(cancelledMsg);
                    AddLogLine(cancelledMsg);
                    break;
                }

                var summary = result.Success
                    ? L.F("{0} was uninstalled successfully using {1}.", item.DisplayName, DescribeLayer(result.LayerUsed))
                    : L.F("{0} could not be fully uninstalled. {1}", item.DisplayName, result.FailureReason);
                summaries.Add(summary);
                AddLogLine(summary);
                SetStatus(summary);

                if (result.Success && scanLeftovers && result.LayerUsed != UninstallLayer.ForceRemoval)
                {
                    await OfferLeftoverCleanupAsync(item.App);
                }
            }
        }
        finally
        {
            _uninstallCts.Dispose();
            _uninstallCts = null;
            CancelUninstallButton.IsEnabled = false;
            RefreshButton.IsEnabled = true;
            IncludeStoreAppsCheckBox.IsEnabled = true;
        }

        await LoadAllAppsAsync();

        // Announce the outcome LAST so reloading the list does not overwrite the result.
        if (summaries.Count > 0)
            SetStatus(string.Join(" ", summaries));
    }

    private async Task OfferLeftoverCleanupAsync(InstalledApp app)
    {
        if (app.DetectedInstallerKind == InstallerKind.Msix)
            return; // Windows manages WindowsApps packages directly.

        SetStatus(L.F("Scanning for leftover files from {0}...", app.DisplayName));
        var leftovers = await Task.Run(() => _forceRemoval.FindLeftovers(app));
        if (leftovers.Count == 0)
            return;

        var dialog = new LeftoversWindow(app.DisplayName, leftovers) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedLeftovers.Count == 0)
        {
            AddLogLine(L.F("{0}: leftover cleanup skipped.", app.DisplayName));
            return;
        }

        var outcomes = await Task.Run(() => _forceRemoval.RemoveLeftovers(dialog.SelectedLeftovers));
        var removed = outcomes.Count(o => o.Success);
        var failed = outcomes.Count(o => !o.Success);

        var msg = failed == 0
            ? L.F("Removed {0}.", L.N(removed, "{0} leftover item", "{0} leftover items"))
            : L.F("Removed {0}, {1} failed.", L.N(removed, "{0} leftover item", "{0} leftover items"), failed);

        AddLogLine($"{app.DisplayName}: {msg}");
        SetStatus(msg);
    }

    private void AddLogLine(string line)
    {
        StepLogList.Items.Add(line);
        StepLogList.ScrollIntoView(line);
    }

    private static string DescribeLayer(UninstallLayer layer) => layer switch
    {
        UninstallLayer.NativeSilent => L.T("its own silent uninstaller"),
        UninstallLayer.MsiQuiet => L.T("a quiet Windows Installer removal"),
        UninstallLayer.NativeWithInferredSilentSwitch => L.T("a silent switch UltraUninstaller added"),
        UninstallLayer.ForceRemoval => L.T("force removal"),
        _ => L.T("an unknown method"),
    };

    // --- Language menu ---------------------------------------------------------------

    private void SyncLanguageMenuState()
    {
        EnglishLanguageMenuItem.IsChecked = L.Current == AppLanguage.English;
        SerbianLanguageMenuItem.IsChecked = L.Current == AppLanguage.Serbian;
    }

    private void EnglishLanguageMenuItem_Click(object sender, RoutedEventArgs e) => ChangeLanguage(AppLanguage.English);

    private void SerbianLanguageMenuItem_Click(object sender, RoutedEventArgs e) => ChangeLanguage(AppLanguage.Serbian);

    private void ChangeLanguage(AppLanguage language)
    {
        SyncLanguageMenuState();

        if (language == L.Current)
            return;

        try
        {
            LanguageSettings.Save(language);
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not save the language choice: {0}", ex.Message));
            return;
        }

        var previous = L.Current;
        L.SetLanguage(language);
        var question = L.T("The language will change the next time UltraUninstaller starts. Restart now?");
        var title = L.T("Language");
        L.SetLanguage(previous);

        var answer = MessageBox.Show(question, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            SetStatus(L.F("Could not restart automatically: {0}. Please close and open UltraUninstaller again.", ex.Message));
        }
    }

    private void SetStatus(string message) => LiveAnnouncer.Announce(StatusText, message);
}
