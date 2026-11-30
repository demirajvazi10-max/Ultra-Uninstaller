using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.Core.Services;

public sealed record RegistryRemoveOutcome(bool Success, string? Error, string? BackupPath);

/// <summary>
/// Scans for deliberately narrow, well-understood categories of registry issues -
/// not a general-purpose "fix everything" registry scrubber, and not a padded
/// "thousands of problems found" count of harmless clutter either. Being
/// conservative is intentional: false positives in a registry cleaner break things,
/// so this only flags entries where the answer is unambiguous, and every removal is
/// backed up first via <see cref="BackupService"/> so it can always be undone.
///
///   1. Orphaned Uninstall entries - Programs and Features still lists something
///      whose own uninstaller .exe no longer exists (it was deleted by hand, not
///      through Windows). MSI entries are never flagged here.
///   2. Orphaned Startup entries - a "Run at Windows startup" entry pointing at an
///      .exe that no longer exists.
///   3. Security Review - structural persistence/hijack techniques with well-
///      documented, near-zero legitimate consumer use: Image File Execution
///      Options Debugger redirection, Winlogon Shell/Userinit tampering, and a
///      non-empty AppInit_DLLs (checked on both 64-bit and WOW6432Node views).
///   4. Suspicious Startup Commands - a Run-at-startup entry whose command line
///      contains a known "living off the land" pattern (encoded PowerShell,
///      mshta/regsvr32/certutil fetching from a URL).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryCleanerService
{
    private readonly InstalledAppScanner _appScanner;
    private readonly BackupService _backup;

    private static readonly (RegistryHive Hive, RegistryView View, RegistryScope Scope)[] RunKeyLocations =
    {
        (RegistryHive.LocalMachine, RegistryView.Registry64, RegistryScope.LocalMachine64),
        (RegistryHive.LocalMachine, RegistryView.Registry32, RegistryScope.LocalMachine32OnWow64),
        (RegistryHive.CurrentUser, RegistryView.Registry64, RegistryScope.CurrentUser),
    };

    private const string RunKeySubPath64 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunKeySubPathWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string IfeoSubPath64 = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string IfeoSubPathWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string WinlogonSubPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const string WindowsNtSubPath64 = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows";
    private const string WindowsNtSubPathWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Windows";
    private const string CorrectShell = "explorer.exe";

    /// <summary>Known "living off the land" abuse patterns: (label, check). Deliberately a short, high-confidence list - not an attempt at a full malware signature database.</summary>
    private static readonly (string Label, Func<string, bool> IsMatch)[] SuspiciousCommandPatterns =
    {
        (L.T("an encoded/obfuscated PowerShell command"),
            c => Regex.IsMatch(c, @"(?i)\bpowershell(?:\.exe)?\b")
                 && Regex.IsMatch(c, @"(?i)(?:^|\s)[-/](?:e|en|enc|encodedcommand)(?:\s|$)")),
        (L.T("mshta.exe fetching content from a web address"),
            c => Regex.IsMatch(c, @"(?i)\bmshta(?:\.exe)?\b")
                 && Regex.IsMatch(c, @"(?i)https?://")),
        (L.T("regsvr32.exe registering a component from a web address"),
            c => Regex.IsMatch(c, @"(?i)\bregsvr32(?:\.exe)?\b")
                 && Regex.IsMatch(c, @"(?i)(?:^|\s)/i:https?://")),
        (L.T("certutil.exe used to download or decode a file (a known trick to fetch payloads)"),
            c => Regex.IsMatch(c, @"(?i)\bcertutil(?:\.exe)?\b")
                 && Regex.IsMatch(c, @"(?i)(?:^|\s)[-/](?:urlcache|decode)(?:\s|$)")),
        (L.T("rundll32.exe pointed at a web address instead of a local file"),
            c => Regex.IsMatch(c, @"(?i)\brundll32(?:\.exe)?\b")
                 && Regex.IsMatch(c, @"(?i)https?://")),
    };

    public RegistryCleanerService(InstalledAppScanner? appScanner = null, BackupService? backup = null)
    {
        _appScanner = appScanner ?? new InstalledAppScanner();
        _backup = backup ?? new BackupService();
    }

    internal static string? MatchSuspiciousCommandLabel(string rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return null;

        var match = SuspiciousCommandPatterns.FirstOrDefault(p => p.IsMatch(rawCommand));
        return match.Label;
    }

    /// <param name="includeIgnored">
    /// False (the default, used by the Health Check) leaves out items the user chose to
    /// ignore; the Registry Cleaner window passes true and marks them instead.
    /// </param>
    public Task<IReadOnlyList<RegistryIssue>> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default, bool includeIgnored = false)
    {
        return Task.Run(() =>
        {
            progress?.Report(L.T("Checking installed programs for orphaned uninstall entries"));
            var issues = new List<RegistryIssue>();
            issues.AddRange(ScanOrphanedUninstallEntries());
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(L.T("Checking startup registry entries"));
            issues.AddRange(ScanOrphanedStartupEntries());
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(L.T("Checking for known system hijack techniques (Image File Execution Options, Winlogon, AppInit_DLLs)"));
            issues.AddRange(ScanSecurityReviewIssues());
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report(L.T("Checking startup commands for known suspicious patterns"));
            issues.AddRange(ScanSuspiciousStartupCommands());

            foreach (var issue in issues)
                issue.IsIgnored = IgnoredIssuesStore.IsIgnored(issue);

            return (IReadOnlyList<RegistryIssue>)issues
                .Where(i => includeIgnored || !i.IsIgnored)
                .OrderBy(i => i.Category)
                .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, cancellationToken);
    }

    /// <summary>
    /// Backs up the affected key, then either removes exactly what the issue
    /// describes, or - for issues where CorrectedValueData is set - resets that
    /// value to its known-safe default instead of deleting it outright.
    /// </summary>
    public async Task<RegistryRemoveOutcome> RemoveAsync(RegistryIssue issue)
    {
        var backupOutcome = await _backup.ExportRegistryKeyAsync(issue.FullRegistryPath, issue.DisplayName);

        // Every removal promises a .reg backup first. If that backup could not be made,
        // stop here instead of deleting something that could then never be restored.
        if (!backupOutcome.Success)
            return new RegistryRemoveOutcome(false,
                L.F("Nothing was changed, because the backup could not be created first: {0}", backupOutcome.Message ?? L.T("reg.exe export failed.")),
                null);

        try
        {
            using var baseKey = OpenBaseKey(issue.Scope);
            using var parentKey = baseKey.OpenSubKey(issue.ParentKeyPath, writable: true);

            if (parentKey is null)
                return new RegistryRemoveOutcome(false, L.T("Registry key no longer exists (already removed?)."), backupOutcome.Path);

            if (issue.ValueNameToDelete is not null && issue.CorrectedValueData is not null)
            {
                // Preserve the original value kind (e.g. REG_EXPAND_SZ) rather than
                // letting SetValue infer REG_SZ from the CLR string type by default -
                // a reset should restore a safe value, not silently change its type.
                RegistryValueKind originalKind;
                try { originalKind = parentKey.GetValueKind(issue.ValueNameToDelete); }
                catch { originalKind = RegistryValueKind.String; }
                parentKey.SetValue(issue.ValueNameToDelete, issue.CorrectedValueData, originalKind);
            }
            else if (issue.Category == RegistryIssueCategory.OrphanedUninstallEntry && issue.SubKeyNameToDelete is not null)
            {
                parentKey.DeleteSubKeyTree(issue.SubKeyNameToDelete, throwOnMissingSubKey: false);
            }
            else if (issue.ValueNameToDelete is not null)
            {
                parentKey.DeleteValue(issue.ValueNameToDelete, throwOnMissingValue: false);
            }
            else
            {
                return new RegistryRemoveOutcome(false, L.T("Issue is missing the information needed to remove it."), backupOutcome.Path);
            }

            return new RegistryRemoveOutcome(true, null, backupOutcome.Path);
        }
        catch (Exception ex)
        {
            return new RegistryRemoveOutcome(false, ex.Message, backupOutcome.Path);
        }
    }

    private IReadOnlyList<RegistryIssue> ScanOrphanedUninstallEntries()
    {
        var issues = new List<RegistryIssue>();

        foreach (var app in _appScanner.ScanInstalledApps())
        {
            if (app.LooksLikeMsi || string.IsNullOrWhiteSpace(app.UninstallString))
                continue; // MSI validity needs a different check (the product database), not attempted here.

            if (app.UninstallString.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
                continue;

            var (rawExePath, _) = InstallerTypeDetector.SplitCommandLine(app.UninstallString);

            if (string.IsNullOrWhiteSpace(rawExePath))
                continue; // Couldn't parse a clear path - don't guess, don't flag.

            var exePath = Environment.ExpandEnvironmentVariables(rawExePath);

            // Corroborating evidence: if the app's own InstallLocation still exists and has
            // content, treat that as strong proof the app is still genuinely installed,
            // regardless of what the specific uninstaller path check finds - a mismatched or
            // oddly-formatted UninstallString doesn't mean the program itself is gone.
            if (!string.IsNullOrWhiteSpace(app.InstallLocation) &&
                Directory.Exists(app.InstallLocation) &&
                Directory.EnumerateFileSystemEntries(app.InstallLocation).Any())
                continue;

            if (!IsConfidentlyMissing(exePath))
                continue; // Exists, or we couldn't be sure (e.g. access denied) - never flag on uncertainty.

            var parentPath = app.Scope switch
            {
                RegistryScope.LocalMachine32OnWow64 => @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                _ => @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            };

            issues.Add(new RegistryIssue
            {
                Category = RegistryIssueCategory.OrphanedUninstallEntry,
                DisplayName = app.DisplayName,
                Reason = L.F("Its uninstaller no longer exists on disk: {0}", exePath),
                Evidence = exePath,
                Scope = app.Scope,
                FullRegistryPath = app.FullRegistryPath,
                ParentKeyPath = parentPath,
                SubKeyNameToDelete = app.RegistryKeyName,
            });
        }

        return issues;
    }

    private static bool IsConfidentlyMissing(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return false;

        if (File.Exists(path))
            return false;

        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private IReadOnlyList<RegistryIssue> ScanOrphanedStartupEntries()
    {
        var issues = new List<RegistryIssue>();

        foreach (var (hive, view, scope) in RunKeyLocations)
        {
            var subPath = scope == RegistryScope.LocalMachine32OnWow64 ? RunKeySubPathWow : RunKeySubPath64;

            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var runKey = baseKey.OpenSubKey(subPath);
            if (runKey is null)
                continue;

            foreach (var valueName in runKey.GetValueNames())
            {
                if (runKey.GetValue(valueName) is not string rawCommand || string.IsNullOrWhiteSpace(rawCommand))
                    continue;

                var (rawExePath, _) = InstallerTypeDetector.SplitCommandLine(rawCommand);

                if (string.IsNullOrWhiteSpace(rawExePath) || !rawExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    continue;

                var exePath = Environment.ExpandEnvironmentVariables(rawExePath);

                if (!IsConfidentlyMissing(exePath))
                    continue;

                var hiveName = hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";

                issues.Add(new RegistryIssue
                {
                    Category = RegistryIssueCategory.OrphanedStartupEntry,
                    DisplayName = valueName,
                    Reason = L.F("Startup program no longer exists: {0}", exePath),
                    Evidence = exePath,
                    Scope = scope,
                    FullRegistryPath = $@"{hiveName}\{subPath}",
                    ParentKeyPath = subPath,
                    ValueNameToDelete = valueName,
                });
            }
        }

        return issues;
    }

    private static IReadOnlyList<RegistryIssue> ScanSecurityReviewIssues()
    {
        var issues = new List<RegistryIssue>();

        // --- Image File Execution Options: Debugger redirection (64-bit & WOW6432Node) ---
        var ifeoViews = new[]
        {
            (RegistryView.Registry64, RegistryScope.LocalMachine64, IfeoSubPath64),
            (RegistryView.Registry32, RegistryScope.LocalMachine32OnWow64, IfeoSubPathWow),
        };

        foreach (var (view, scope, subPath) in ifeoViews)
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var ifeoKey = baseKey.OpenSubKey(subPath);
            if (ifeoKey is null)
                continue;

            foreach (var exeName in ifeoKey.GetSubKeyNames())
            {
                using var exeKey = ifeoKey.OpenSubKey(exeName);
                var debugger = exeKey?.GetValue("Debugger") as string;
                if (string.IsNullOrWhiteSpace(debugger))
                    continue;

                var labelSuffix = scope == RegistryScope.LocalMachine32OnWow64 ? " (32-bit)" : string.Empty;
                issues.Add(new RegistryIssue
                {
                    Category = RegistryIssueCategory.SecurityReview,
                    DisplayName = $"Image File Execution Options: {exeName}{labelSuffix}",
                    Reason = L.F("Windows will launch \"{0}\" instead of {1} whenever it's run. This exact technique (Debugger redirection) is a well-known way to hijack system tools; legitimate software almost never uses it. Review before removing.", debugger, exeName),
                    Evidence = debugger,
                    Scope = scope,
                    FullRegistryPath = $@"HKEY_LOCAL_MACHINE\{subPath}\{exeName}",
                    ParentKeyPath = $@"{subPath}\{exeName}",
                    ValueNameToDelete = "Debugger",
                });
            }
        }

        // --- Winlogon: Shell / Userinit tampering ---
        using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var winlogonKey = baseKey.OpenSubKey(WinlogonSubPath))
        {
            var shell = winlogonKey?.GetValue("Shell") as string;
            if (!string.IsNullOrWhiteSpace(shell) && !IsDefaultShell(shell))
            {
                issues.Add(new RegistryIssue
                {
                    Category = RegistryIssueCategory.SecurityReview,
                    DisplayName = "Winlogon Shell",
                    Reason = L.F("Windows is set to launch \"{0}\" as your desktop shell instead of the normal explorer.exe. This is a classic technique for replacing or hijacking the desktop. Review before resetting.", shell),
                    Evidence = shell,
                    Scope = RegistryScope.LocalMachine64,
                    FullRegistryPath = $@"HKEY_LOCAL_MACHINE\{WinlogonSubPath}",
                    ParentKeyPath = WinlogonSubPath,
                    ValueNameToDelete = "Shell",
                    CorrectedValueData = CorrectShell,
                });
            }

            var userinit = winlogonKey?.GetValue("Userinit") as string;
            if (!string.IsNullOrWhiteSpace(userinit) && !IsDefaultUserinit(userinit))
            {
                issues.Add(new RegistryIssue
                {
                    Category = RegistryIssueCategory.SecurityReview,
                    DisplayName = "Winlogon Userinit",
                    Reason = L.F("Windows runs \"{0}\" at logon instead of just the normal userinit.exe. Anything appended here runs with your logon - a well-known persistence technique. Review before resetting.", userinit),
                    Evidence = userinit,
                    Scope = RegistryScope.LocalMachine64,
                    FullRegistryPath = $@"HKEY_LOCAL_MACHINE\{WinlogonSubPath}",
                    ParentKeyPath = WinlogonSubPath,
                    ValueNameToDelete = "Userinit",
                    CorrectedValueData = DefaultUserinit,
                });
            }
        }

        // --- AppInit_DLLs (64-bit & WOW6432Node) ---
        var appInitViews = new[]
        {
            (RegistryView.Registry64, RegistryScope.LocalMachine64, WindowsNtSubPath64, "AppInit_DLLs"),
            (RegistryView.Registry32, RegistryScope.LocalMachine32OnWow64, WindowsNtSubPathWow, "AppInit_DLLs (32-bit)"),
        };

        foreach (var (view, scope, subPath, label) in appInitViews)
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var windowsKey = baseKey.OpenSubKey(subPath);
            var appInitDlls = windowsKey?.GetValue("AppInit_DLLs") as string;
            if (string.IsNullOrWhiteSpace(appInitDlls))
                continue;

            issues.Add(new RegistryIssue
            {
                Category = RegistryIssueCategory.SecurityReview,
                DisplayName = label,
                Reason = L.F("\"{0}\" is set to load into nearly every program that starts on this system. This mechanism is deprecated and almost never used legitimately today - it's a classic DLL injection technique. Review before clearing.", appInitDlls),
                Evidence = appInitDlls,
                Scope = scope,
                FullRegistryPath = $@"HKEY_LOCAL_MACHINE\{subPath}",
                ParentKeyPath = subPath,
                ValueNameToDelete = "AppInit_DLLs",
                CorrectedValueData = string.Empty,
            });
        }

        return issues;
    }

    private static IReadOnlyList<RegistryIssue> ScanSuspiciousStartupCommands()
    {
        var issues = new List<RegistryIssue>();

        foreach (var (hive, view, scope) in RunKeyLocations)
        {
            var subPath = scope == RegistryScope.LocalMachine32OnWow64 ? RunKeySubPathWow : RunKeySubPath64;

            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var runKey = baseKey.OpenSubKey(subPath);
            if (runKey is null)
                continue;

            foreach (var valueName in runKey.GetValueNames())
            {
                if (runKey.GetValue(valueName) is not string rawCommand || string.IsNullOrWhiteSpace(rawCommand))
                    continue;

                var label = MatchSuspiciousCommandLabel(rawCommand);
                if (label is null)
                    continue;

                var hiveName = hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";

                issues.Add(new RegistryIssue
                {
                    Category = RegistryIssueCategory.SuspiciousStartupCommand,
                    DisplayName = valueName,
                    Reason = L.F("This startup entry uses {0}: {1}", label, rawCommand),
                    Evidence = rawCommand,
                    Scope = scope,
                    FullRegistryPath = $@"{hiveName}\{subPath}",
                    ParentKeyPath = subPath,
                    ValueNameToDelete = valueName,
                });
            }
        }

        return issues;
    }

    private static string DefaultUserinit => Path.Combine(Environment.SystemDirectory, "userinit.exe") + ",";

    private static bool IsDefaultShell(string value)
    {
        var normalized = Environment.ExpandEnvironmentVariables(value.Trim()).Trim('"');
        return string.Equals(normalized, CorrectShell, StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), CorrectShell), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDefaultUserinit(string value)
    {
        var normalized = Environment.ExpandEnvironmentVariables(value.Trim()).TrimEnd(',', ' ');
        var expected = Path.Combine(Environment.SystemDirectory, "userinit.exe");
        return string.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, "userinit.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static RegistryKey OpenBaseKey(RegistryScope scope) => scope switch
    {
        RegistryScope.LocalMachine64 => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        RegistryScope.LocalMachine32OnWow64 => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32),
        RegistryScope.CurrentUser => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64),
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };
}
