using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace UltraUninstaller.App;

/// <summary>
/// Makes every GridView-based ListView in the app size its columns to their content,
/// so long program names, publishers and paths are never cut off.
/// Registered once in App.OnStartup; works for every window without per-window code.
/// Widths are measured directly from the bound text of every row (not only the rows
/// that happen to be on screen), so the result does not depend on timing or scrolling.
/// The XAML widths stay as the starting size for an empty list.
/// </summary>
internal static class GridViewAutoFit
{
    private const double CellPadding = 28; // cell margins + a little breathing room

    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(ListView), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) => Attach((ListView)s)));
        // Belt and braces: also scan each window once it has loaded.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) => AttachAll((DependencyObject)s)));
    }

    private static void AttachAll(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ListView lv) Attach(lv);
            AttachAll(child);
        }
    }

    private static readonly DependencyProperty AttachedProperty =
        DependencyProperty.RegisterAttached("AutoFitAttached", typeof(bool), typeof(GridViewAutoFit));

    private static void Attach(ListView list)
    {
        if (list.View is not GridView) return;
        if (!(bool)list.GetValue(AttachedProperty))
        {
            list.SetValue(AttachedProperty, true);
            // Fires when ItemsSource is (re)assigned or items are added/removed.
            ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, __) => Schedule(list);
            list.SizeChanged += (_, __) => FillLastWrappingColumn(list);
        }
        Schedule(list);
    }

    private static void Schedule(ListView list) =>
        list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => Fit(list)));

    private static void Fit(ListView list)
    {
        if (list.View is not GridView grid || list.Items.Count == 0) return;

        var typeface = new Typeface(list.FontFamily, list.FontStyle, list.FontWeight, list.FontStretch);
        var dpi = VisualTreeHelper.GetDpi(list).PixelsPerDip;

        foreach (var column in grid.Columns)
        {
            if (column.DisplayMemberBinding is not Binding binding || binding.Path is null) continue;
            var path = binding.Path.Path;

            double widest = Measure(column.Header?.ToString() ?? "", typeface, list.FontSize, dpi);
            foreach (var item in list.Items)
            {
                var text = item?.GetType().GetProperty(path)?.GetValue(item)?.ToString();
                if (!string.IsNullOrEmpty(text))
                    widest = Math.Max(widest, Measure(text, typeface, list.FontSize, dpi));
            }
            column.Width = Math.Ceiling(widest + CellPadding);
        }
        FillLastWrappingColumn(list);
    }

    /// <summary>
    /// A last column that uses a CellTemplate (e.g. long, wrapping descriptions) takes
    /// whatever width is left, so its text wraps inside the window instead of running
    /// off the right edge.
    /// </summary>
    private static void FillLastWrappingColumn(ListView list)
    {
        if (list.View is not GridView grid || grid.Columns.Count == 0) return;
        var last = grid.Columns[grid.Columns.Count - 1];
        if (last.DisplayMemberBinding is not null || last.CellTemplate is null) return;

        double used = 0;
        for (int i = 0; i < grid.Columns.Count - 1; i++) { var c = grid.Columns[i]; used += double.IsNaN(c.Width) ? c.ActualWidth : c.Width; }
        const double ScrollBarAndBorder = 36;
        last.Width = Math.Max(250, list.ActualWidth - used - ScrollBarAndBorder);
    }

    private static double Measure(string text, Typeface typeface, double size, double dpi) =>
        new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                          typeface, size, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;
}
