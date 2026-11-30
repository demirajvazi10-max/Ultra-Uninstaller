using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.Core.Services;

/// <summary>
/// The last-resort layer: used only when neither the app's own quiet uninstall
/// string nor a silent switch we inferred actually removed it. Manually deletes
/// the install folder, the registry Uninstall entry, Start Menu / Desktop
/// shortcuts, and known AppData/LocalAppData/LocalLow/ProgramData remnants.
/// Also provides FindLeftovers / RemoveLeftovers for post-uninstall cleanup.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ForceRemovalService
{
    /// <summary>
    /// Deletes the install folder itself, if we know where it is.
    /// </summary>
    public bool RemoveInstallFolder(InstalledApp app, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(app.InstallLocation) || !Directory.Exists(app.InstallLocation))
            return true; // Nothing to do — not a failure.

        // Some installers write a bogus InstallLocation such as "C:\Program Files" or a
        // drive root. Deleting that recursively would destroy the system, so refuse.
        if (PathSafety.IsProtected(app.InstallLocation))
        {
            error = L.F("Skipped: {0} is a system or shared folder, not this program's own folder.", app.InstallLocation);
            return false;
        }

        try
        {
            SafeFileOperations.DeleteDirectorySafely(app.InstallLocation);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Deletes the app's own key under the Uninstall registry path, so it stops
    /// showing up in Programs and Features / UltraUninstaller's own list.
    /// </summary>
    public bool RemoveUninstallRegistryEntry(InstalledApp app, out string? error)
    {
        error = null;
        try
        {
            var (baseKey, subKeyPath) = ResolveBaseKeyAndUninstallSubPath(app);
            using (baseKey)
            using (var uninstallKey = baseKey.OpenSubKey(subKeyPath, writable: true))
            {
                uninstallKey?.DeleteSubKeyTree(app.RegistryKeyName, throwOnMissingSubKey: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Removes Start Menu and Desktop shortcuts that reference the app.
    /// </summary>
    public IReadOnlyList<string> RemoveShortcuts(InstalledApp app)
    {
        var removed = new List<string>();
        foreach (var shortcut in FindShortcuts(app))
        {
            try
            {
                File.SetAttributes(shortcut, FileAttributes.Normal);
                File.Delete(shortcut);
                removed.Add(shortcut);
            }
            catch
            {
                // Leftover shortcut is cosmetic, not worth failing the uninstall over.
            }
        }

        return removed;
    }

    /// <summary>
    /// Removes known leftover-data folders under AppData\Roaming, AppData\Local,
    /// AppData\LocalLow, and ProgramData whose folder name matches the app's display name.
    /// </summary>
    public IReadOnlyList<string> RemoveAppDataRemnants(InstalledApp app)
    {
        var removed = new List<string>();
        foreach (var candidate in FindAppDataRemnants(app))
        {
            try
            {
                SafeFileOperations.DeleteDirectorySafely(candidate);
                removed.Add(candidate);
            }
            catch
            {
                // A locked/leftover data folder shouldn't abort the whole force-removal.
            }
        }

        return removed;
    }

    /// <summary>
    /// Scans for leftover install folders, shortcuts, and AppData folders belonging to
    /// <paramref name="app"/> (typically called after a standard silent uninstall succeeds).
    /// Does not delete anything on its own.
    /// </summary>
    public IReadOnlyList<LeftoverItem> FindLeftovers(InstalledApp app)
    {
        var leftovers = new List<LeftoverItem>();

        if (!string.IsNullOrWhiteSpace(app.InstallLocation)
            && Directory.Exists(app.InstallLocation)
            && !PathSafety.IsProtected(app.InstallLocation))
        {
            var (size, _) = SafeFileOperations.GetDirectorySize(app.InstallLocation);
            leftovers.Add(new LeftoverItem
            {
                Kind = LeftoverKind.InstallFolder,
                Path = app.InstallLocation,
                SizeBytes = size,
            });
        }

        foreach (var shortcut in FindShortcuts(app))
        {
            long size = 0;
            try { size = new FileInfo(shortcut).Length; } catch { }
            leftovers.Add(new LeftoverItem
            {
                Kind = LeftoverKind.Shortcut,
                Path = shortcut,
                SizeBytes = size,
            });
        }

        foreach (var folder in FindAppDataRemnants(app))
        {
            var (size, _) = SafeFileOperations.GetDirectorySize(folder);
            leftovers.Add(new LeftoverItem
            {
                Kind = LeftoverKind.AppDataFolder,
                Path = folder,
                SizeBytes = size,
            });
        }

        return leftovers;
    }

    /// <summary>
    /// Deletes the user-selected leftover items safely (to Recycle Bin first if possible,
    /// falling back to safe delete when needed).
    /// </summary>
    public IReadOnlyList<DeleteOutcome> RemoveLeftovers(IEnumerable<LeftoverItem> items)
    {
        var outcomes = new List<DeleteOutcome>();
        foreach (var item in items)
        {
            try
            {
                if (item.Kind == LeftoverKind.Shortcut)
                {
                    if (File.Exists(item.Path))
                    {
                        File.SetAttributes(item.Path, FileAttributes.Normal);
                        File.Delete(item.Path);
                    }
                    outcomes.Add(new DeleteOutcome(item.Path, true, null));
                }
                else
                {
                    if (PathSafety.IsProtected(item.Path))
                    {
                        outcomes.Add(new DeleteOutcome(item.Path, false,
                            L.F("Skipped: {0} is a system or shared folder, not this program's own folder.", item.Path)));
                        continue;
                    }

                    if (Directory.Exists(item.Path))
                        SafeFileOperations.DeleteDirectorySafely(item.Path);

                    outcomes.Add(new DeleteOutcome(item.Path, true, null));
                }
            }
            catch (Exception ex)
            {
                outcomes.Add(new DeleteOutcome(item.Path, false, ex.Message));
            }
        }

        return outcomes;
    }

    private static IEnumerable<string> FindShortcuts(InstalledApp app)
    {
        var searchRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        };

        foreach (var root in searchRoots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> matches;
            try
            {
                matches = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories)
                    .Where(f => ShortcutBelongsTo(f, app))
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (var match in matches)
                yield return match;
        }
    }

    private static IEnumerable<string> FindAppDataRemnants(InstalledApp app)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localLow = string.IsNullOrEmpty(userProfile) ? string.Empty : Path.Combine(userProfile, "AppData", "LocalLow");

        var candidateRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),       // Roaming
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),  // Local
            localLow,                                                                   // LocalLow
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), // ProgramData
        };

        var appNames = BuildCandidateAppFolderNames(app.DisplayName);
        if (appNames.Count == 0)
            yield break;

        var publisher = SafeFolderName(app.Publisher);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in candidateRoots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            foreach (var appName in appNames)
            {
                var candidates = new List<string> { Path.Combine(root, appName) };
                if (publisher is not null)
                    candidates.Add(Path.Combine(root, publisher, appName));

                foreach (var candidate in candidates)
                {
                    if (!seen.Add(candidate))
                        continue;

                    if (!Directory.Exists(candidate) || PathSafety.IsProtected(candidate))
                        continue;

                    yield return candidate;
                }
            }
        }
    }

    private static List<string> BuildCandidateAppFolderNames(string? displayName)
    {
        var results = new List<string>();
        var exact = SafeFolderName(displayName);
        if (exact is not null)
            results.Add(exact);

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            // Strip common trailing version/architecture tags (e.g. "VLC media player 3.0.21" or "App (64-bit)").
            var stripped = Regex.Replace(displayName.Trim(), @"\s+(?:v?\d+(?:\.\d+)+|\((?:x86|x64|64-bit|32-bit)\))$", string.Empty, RegexOptions.IgnoreCase).Trim();
            var safeStripped = SafeFolderName(stripped);
            if (safeStripped is not null && safeStripped.Length >= 4 && !results.Contains(safeStripped, StringComparer.OrdinalIgnoreCase))
                results.Add(safeStripped);
        }

        return results;
    }

    private static bool ShortcutBelongsTo(string shortcutPath, InstalledApp app)
    {
        var name = Path.GetFileNameWithoutExtension(shortcutPath);
        if (string.Equals(name, app.DisplayName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "Uninstall " + app.DisplayName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrWhiteSpace(app.InstallLocation) || PathSafety.IsProtected(app.InstallLocation))
            return false;

        // Cheap pre-filter before resolving the shortcut (which needs COM).
        if (!name.Contains(app.DisplayName, StringComparison.OrdinalIgnoreCase) &&
            (app.Publisher is null || !shortcutPath.Contains(app.Publisher, StringComparison.OrdinalIgnoreCase)))
            return false;

        var target = ShortcutHelper.TryResolveTarget(shortcutPath);
        return target is not null && PathSafety.IsSameOrInside(target, app.InstallLocation!);
    }

    /// <summary>A single, plain folder name - or null if the text is empty or could escape the intended root.</summary>
    private static string? SafeFolderName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        if (trimmed.Length < 3 || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed is "." or "..")
            return null;

        return trimmed;
    }

    private static (RegistryKey BaseKey, string SubKeyPath) ResolveBaseKeyAndUninstallSubPath(InstalledApp app)
    {
        const string subPath64 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        const string subPathWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

        return app.Scope switch
        {
            RegistryScope.LocalMachine64 => (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), subPath64),
            RegistryScope.LocalMachine32OnWow64 => (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32), subPathWow),
            RegistryScope.CurrentUser => (RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64), subPath64),
            _ => throw new ArgumentOutOfRangeException(nameof(app), L.T("Unknown registry scope.")),
        };
    }
}
