using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.Core.Services;

/// <summary>
/// Reads the standard Windows "Add/Remove Programs" registry locations directly,
/// instead of relying on any GUI (Programs and Features, or a vendor's own installer
/// window) which may itself be inaccessible. Also optionally discovers user-installed
/// Microsoft Store (MSIX/Appx) packages.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InstalledAppScanner
{
    private static readonly (RegistryHive Hive, string SubKey, RegistryScope Scope, RegistryView View)[] Locations =
    {
        (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", RegistryScope.LocalMachine64, RegistryView.Registry64),
        (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", RegistryScope.LocalMachine32OnWow64, RegistryView.Registry32),
        (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", RegistryScope.CurrentUser, RegistryView.Registry64),
    };

    /// <summary>
    /// Scans all Win32 registry Uninstall locations and returns every entry that has a
    /// visible DisplayName and is not flagged as a hidden system component (SystemComponent=1).
    /// </summary>
    public IReadOnlyList<InstalledApp> ScanInstalledApps()
    {
        var results = new List<InstalledApp>();

        foreach (var (hive, subKeyPath, scope, view) in Locations)
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstallKey = baseKey.OpenSubKey(subKeyPath);
            if (uninstallKey is null)
                continue;

            foreach (var keyName in uninstallKey.GetSubKeyNames())
            {
                using var entryKey = uninstallKey.OpenSubKey(keyName);
                if (entryKey is null)
                    continue;

                var app = TryReadEntry(entryKey, keyName, scope, hive, subKeyPath);
                if (app is not null)
                    results.Add(app);
            }
        }

        return results
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Scans Win32 installed apps (on a background thread) and optionally Microsoft Store
    /// (MSIX/Appx) apps, returning them combined and sorted by DisplayName.
    /// </summary>
    public async Task<IReadOnlyList<InstalledApp>> ScanAllAsync(
        bool includeStoreApps = true,
        CancellationToken cancellationToken = default)
    {
        var win32Task = Task.Run(ScanInstalledApps, cancellationToken);
        var msixTask = includeStoreApps
            ? ScanMsixAppsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<InstalledApp>>(Array.Empty<InstalledApp>());

        await Task.WhenAll(win32Task, msixTask);

        var combined = new List<InstalledApp>(win32Task.Result.Count + msixTask.Result.Count);
        combined.AddRange(win32Task.Result);
        combined.AddRange(msixTask.Result);

        return combined
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Queries removable, non-framework Microsoft Store (MSIX/Appx) packages for the current user.
    /// </summary>
    public async Task<IReadOnlyList<InstalledApp>> ScanMsixAppsAsync(CancellationToken cancellationToken = default)
    {
        const string psScript =
            "@(Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.NonRemovable -and $_.SignatureKind -ne 'System' } | " +
            "ForEach-Object { " +
            "$manifest = $null; try { $manifest = (Get-AppxPackageManifest $_).Package.Properties } catch {}; " +
            "$dn = if ($manifest -and $manifest.DisplayName -and ($manifest.DisplayName -notlike 'ms-resource:*')) { [string]$manifest.DisplayName } else { $_.Name }; " +
            "$pub = if ($manifest -and $manifest.PublisherDisplayName -and ($manifest.PublisherDisplayName -notlike 'ms-resource:*')) { [string]$manifest.PublisherDisplayName } else { $_.Publisher }; " +
            "[PSCustomObject]@{ Name = $dn; PackageFullName = $_.PackageFullName; Publisher = $pub; Version = [string]$_.Version; InstallLocation = $_.InstallLocation } " +
            "}) | ConvertTo-Json -Compress";

        var result = await ProcessRunner.RunAsync(
            "powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{psScript.Replace("\"", "\\\"")}\"",
            TimeSpan.FromSeconds(30));

        cancellationToken.ThrowIfCancellationRequested();

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            return Array.Empty<InstalledApp>();

        return ParseMsixJson(result.StandardOutput);
    }

    internal static IReadOnlyList<InstalledApp> ParseMsixJson(string json)
    {
        var apps = new List<InstalledApp>();
        if (string.IsNullOrWhiteSpace(json))
            return apps;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return apps;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var name = el.TryGetProperty("Name", out var n) ? n.GetString() : null;
                var fullName = el.TryGetProperty("PackageFullName", out var pf) ? pf.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(fullName))
                    continue;

                var publisher = el.TryGetProperty("Publisher", out var pub) ? pub.GetString() : null;
                var version = el.TryGetProperty("Version", out var ver) ? ver.GetString() : null;
                var installLocation = el.TryGetProperty("InstallLocation", out var loc) ? loc.GetString() : null;

                var removeCmd = $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Remove-AppxPackage -Package '{fullName.Replace("'", "''")}'\"";

                apps.Add(new InstalledApp
                {
                    RegistryKeyName = fullName,
                    Scope = RegistryScope.CurrentUser,
                    DisplayName = name,
                    DisplayVersion = version,
                    Publisher = publisher,
                    InstallLocation = installLocation,
                    UninstallString = removeCmd,
                    QuietUninstallString = removeCmd,
                    LooksLikeMsi = false,
                    FullRegistryPath = $@"HKEY_CURRENT_USER\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages\{fullName}",
                    DetectedInstallerKind = InstallerKind.Msix,
                });
            }
        }
        catch
        {
            return Array.Empty<InstalledApp>();
        }

        return apps;
    }

    /// <summary>
    /// Finds installed apps whose DisplayName contains the given text (case-insensitive).
    /// </summary>
    public IReadOnlyList<InstalledApp> FindByName(string searchText)
    {
        return ScanInstalledApps()
            .Where(a => a.DisplayName.Contains(searchText, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static InstalledApp? TryReadEntry(RegistryKey entryKey, string keyName, RegistryScope scope, RegistryHive hive, string subKeyPath)
    {
        var displayName = entryKey.GetValue("DisplayName") as string;
        if (string.IsNullOrWhiteSpace(displayName))
            return null; // Not a real, user-facing entry (e.g. an update/patch sub-record).

        var systemComponent = entryKey.GetValue("SystemComponent") as int?;
        if (systemComponent == 1)
            return null; // Hidden component, not something a user would ever try to uninstall.

        var releaseType = entryKey.GetValue("ReleaseType") as string;
        if (string.Equals(releaseType, "Hotfix", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(releaseType, "Update", StringComparison.OrdinalIgnoreCase))
            return null;

        var parentKeyName = entryKey.GetValue("ParentKeyName") as string;
        if (!string.IsNullOrEmpty(parentKeyName))
            return null; // This is a sub-patch of another product, not a standalone app.

        long? estimatedSizeKb = entryKey.GetValue("EstimatedSize") is int sizeKb ? sizeKb : null;

        var hiveName = hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
        var fullPath = $@"{hiveName}\{subKeyPath}\{keyName}";

        var looksLikeMsi = keyName.StartsWith("{") && keyName.EndsWith("}") && Guid.TryParse(keyName, out _);

        var app = new InstalledApp
        {
            RegistryKeyName = keyName,
            Scope = scope,
            DisplayName = displayName,
            DisplayVersion = entryKey.GetValue("DisplayVersion") as string,
            Publisher = entryKey.GetValue("Publisher") as string,
            InstallLocation = entryKey.GetValue("InstallLocation") as string,
            UninstallString = entryKey.GetValue("UninstallString") as string,
            QuietUninstallString = entryKey.GetValue("QuietUninstallString") as string,
            EstimatedSizeKb = estimatedSizeKb,
            InstallDate = entryKey.GetValue("InstallDate") as string,
            LooksLikeMsi = looksLikeMsi,
            FullRegistryPath = fullPath,
        };

        app.DetectedInstallerKind = InstallerTypeDetector.Detect(app);
        return app;
    }
}
