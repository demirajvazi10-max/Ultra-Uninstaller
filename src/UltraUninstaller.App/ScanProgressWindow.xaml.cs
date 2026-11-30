using System.Windows;
using System.Windows.Input;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.App;

/// <summary>
/// Modal "Scanning..." dialog: a determinate progress bar, a live-announced status
/// line, and a Cancel button/Escape key. Deliberately does NOT close itself when
/// Cancel is pressed — it only requests cancellation and waits until the underlying
/// scan Task finishes, so the dialog never disappears out of sync with reality.
/// </summary>
public partial class ScanProgressWindow : Window
{
    public CancellationTokenSource Cts { get; } = new();

    /// <summary>True once the user has asked to cancel, so the caller can avoid re-cancelling or double-reporting.</summary>
    public bool CancelWasRequested { get; private set; }

    public ScanProgressWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Runs an asynchronous task with indeterminate text progress while showing this modal
    /// dialog on <paramref name="owner"/>, closing it reliably when the task finishes.
    /// </summary>
    public static Task<T> RunWithTextProgressAsync<T>(
        Window owner,
        string initialMessage,
        Func<IProgress<string>, CancellationToken, Task<T>> work)
    {
        var progressWindow = new ScanProgressWindow { Owner = owner };
        progressWindow.ReportProgressText(initialMessage);
        var progress = new Progress<string>(progressWindow.ReportProgressText);
        return RunModalAsync(progressWindow, () => work(progress, progressWindow.Cts.Token));
    }

    /// <summary>
    /// Runs an asynchronous task with determinate folder-count progress while showing this modal
    /// dialog on <paramref name="owner"/>, closing it reliably when the task finishes.
    /// </summary>
    public static Task<T> RunWithScanProgressAsync<T>(
        Window owner,
        Func<IProgress<ScanProgress>, CancellationToken, Task<T>> work)
    {
        var progressWindow = new ScanProgressWindow { Owner = owner };
        var progress = new Progress<ScanProgress>(progressWindow.ReportProgress);
        return RunModalAsync(progressWindow, () => work(progress, progressWindow.Cts.Token));
    }

    private static async Task<T> RunModalAsync<T>(ScanProgressWindow progressWindow, Func<Task<T>> startTask)
    {
        var task = startTask();
        var dialogWasShown = false;

        _ = task.ContinueWith(_ =>
        {
            if (dialogWasShown)
            {
                try { progressWindow.Close(); }
                catch { /* Already closing/closed. */ }
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());

        if (!task.IsCompleted)
        {
            dialogWasShown = true;
            progressWindow.ShowDialog();
        }

        return await task;
    }

    /// <summary>Safe to call from any thread that has access to Dispatcher.Invoke already applied by the caller.</summary>
    public void ReportProgress(ScanProgress progress)
    {
        ScanProgressBar.IsIndeterminate = false;

        var percent = progress.FoldersTotal == 0
            ? 100
            : (int)Math.Round(100.0 * progress.FoldersCompleted / progress.FoldersTotal);

        ScanProgressBar.Value = percent;
        AnnounceThrottled(L.F("Measuring {0} ({1} of {2})", progress.CurrentFolderName, progress.FoldersCompleted, progress.FoldersTotal));
    }

    /// <summary>
    /// For scans that don't have a stable "X of Y" count up front - switches the bar
    /// to an indeterminate "still working" state and narrates each step.
    /// </summary>
    public void ReportProgressText(string message)
    {
        ScanProgressBar.IsIndeterminate = true;
        AnnounceThrottled(message);
    }

    private DateTime _lastAnnouncement = DateTime.MinValue;

    private void AnnounceThrottled(string message)
    {
        if (DateTime.UtcNow - _lastAnnouncement < TimeSpan.FromSeconds(2))
        {
            StatusText.Text = message;
            return;
        }

        _lastAnnouncement = DateTime.UtcNow;
        LiveAnnouncer.Announce(StatusText, message);
    }

    public void ShowCancelling()
    {
        LiveAnnouncer.Announce(StatusText, L.T("Cancelling scan..."));
        CancelButton.IsEnabled = false;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => RequestCancel();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            RequestCancel();
    }

    private void RequestCancel()
    {
        if (CancelWasRequested)
            return;

        CancelWasRequested = true;
        ShowCancelling();
        Cts.Cancel();
    }
}
