using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.App;

public partial class LeftoversWindow : Window
{
    private readonly ObservableCollection<LeftoverListItem> _items = new();

    public IReadOnlyList<LeftoverItem> SelectedLeftovers { get; private set; } = Array.Empty<LeftoverItem>();

    public LeftoversWindow(string appName, IReadOnlyList<LeftoverItem> leftovers)
    {
        InitializeComponent();

        HeaderText.Text = L.F(
            "{0} was uninstalled, but {1} remained on disk. Select the ones you want to remove:",
            appName,
            L.N(leftovers.Count, "{0} leftover item", "{0} leftover items"));

        foreach (var item in leftovers)
            _items.Add(new LeftoverListItem(item));

        LeftoversListView.ItemsSource = _items;
        LeftoversListView.SelectAll();
        UpdateButtons();
        LiveAnnouncer.Announce(StatusText, HeaderText.Text);
    }

    private void LeftoversListView_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        RemoveSelectedButton.IsEnabled = LeftoversListView.SelectedItems.Count > 0;
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        LeftoversListView.SelectAll();
    }

    private void RemoveSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedLeftovers = LeftoversListView.SelectedItems.Cast<LeftoverListItem>().Select(i => i.Item).ToList();
        DialogResult = true;
        Close();
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedLeftovers = Array.Empty<LeftoverItem>();
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SelectedLeftovers = Array.Empty<LeftoverItem>();
            DialogResult = false;
            Close();
        }
    }
}
