using System.Runtime.Versioning;
using System.Security;
using UltraUninstaller.Core.Models;
using UltraUninstaller.Core.Localization;

namespace UltraUninstaller.Core.Services;

public sealed record DeleteOutcome(string Path, bool Success, string? Error);

/// <summary>
/// Scans direct child folders of a given root and reports their total size, sorted
/// largest-first — a text/table alternative to visual treemap tools (WinDirStat and
/// similar), which rely on a colored rectangle layout that a screen reader can't read.
/// One level at a time by design: scan, read the list, drill into whichever folder is
/// actually the problem, scan again — rather than one giant recursive tree to navigate.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DiskSpaceAnalyzerService
{
    /// <summary>
    /// Scans the direct child folders of <paramref name="rootPath"/> and returns them
    /// sorted by size, descending. Reports structured progress (how many folders have
    /// been measured out of how many total, and which one is current) through
    /// <paramref name="progress"/> so the UI can show a real determinate progress bar
    /// and accurate "X of Y" status, not just an indeterminate spinner.
    /// </summary>
    public async Task<IReadOnlyList<FolderSizeEntry>> ScanAsync(
        string rootPath,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException(L.F("Folder not found: {0}", rootPath));

        var results = new List<FolderSizeEntry>();

        string[] childDirs;
        try
        {
            childDirs = Directory.GetDirectories(rootPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            childDirs = Array.Empty<string>();
        }

        for (var i = 0; i < childDirs.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var dir = childDirs[i];
            var name = Path.GetFileName(dir);
            progress?.Report(new ScanProgress(i, childDirs.Length, name));

            var (size, approximate) = await Task.Run(() => SafeFileOperations.GetDirectorySize(dir, cancellationToken), cancellationToken);

            results.Add(new FolderSizeEntry
            {
                FullPath = dir,
                Name = name,
                SizeBytes = size,
                SizeIsApproximate = approximate,
            });
        }

        progress?.Report(new ScanProgress(childDirs.Length, childDirs.Length, L.T("Finishing up")));

        // Also report loose files directly in this folder (not in a subfolder) as one combined entry,
        // since otherwise large files sitting loose at this level would be invisible to the scan.
        try
        {
            var looseFilesSize = Directory.GetFiles(rootPath).Sum(f =>
            {
                try { return new FileInfo(f).Length; }
                catch { return 0L; }
            });

            if (looseFilesSize > 0)
            {
                results.Add(new FolderSizeEntry
                {
                    FullPath = rootPath,
                    Name = LooseFilesEntryName,
                    IsLooseFiles = true,
                    SizeBytes = looseFilesSize,
                });
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Skip loose-file accounting if we can't even list this level.
        }

        return results.OrderByDescending(r => r.SizeBytes).ToList();
    }

    /// <summary>Fixed marker name of the "loose files" row (translated only for display).</summary>
    public const string LooseFilesEntryName = "(files directly in this folder)";

    /// <summary>
    /// Sends only the files lying directly in <paramref name="folderPath"/> to the Recycle
    /// Bin - never the folder itself or its subfolders. This is what deleting the
    /// "(files directly in this folder)" row means; earlier versions passed the row's
    /// path (= the folder being viewed) to the normal delete and so tried to delete the
    /// WHOLE folder you were looking at.
    /// </summary>
    public async Task<IReadOnlyList<DeleteOutcome>> DeleteLooseFilesToRecycleBinAsync(string folderPath)
    {
        string[] files;
        try { files = Directory.GetFiles(folderPath); }
        catch (Exception ex) { return new[] { new DeleteOutcome(folderPath, false, ex.Message) }; }

        return await DeleteToRecycleBinAsync(files);
    }

    public async Task<IReadOnlyList<DeleteOutcome>> DeleteToRecycleBinAsync(IEnumerable<string> paths)
    {
        var outcomes = new List<DeleteOutcome>();

        foreach (var path in paths)
        {
            var outcome = await Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(path) && !File.Exists(path))
                        return new DeleteOutcome(path, true, L.T("Already gone."));

                    if (Directory.Exists(path) && PathSafety.IsProtected(path))
                        return new DeleteOutcome(path, false, L.T("This is a Windows system folder or a main user folder, so UltraUninstaller will not delete it."));

                    var result = ShellRecycleBin.SendToRecycleBin(path);
                    return result.Success
                        ? new DeleteOutcome(path, true, null)
                        : new DeleteOutcome(path, false, result.Error);
                }
                catch (Exception ex)
                {
                    return new DeleteOutcome(path, false, ex.Message);
                }
            });

            outcomes.Add(outcome);
        }

        return outcomes;
    }
}
