using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;
using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.Core.Services;

public sealed record StartupToggleOutcome(bool Success, string? Error);
public sealed record StartupDeleteOutcome(bool Success, string? Error, string? BackupPath);

/// <summary>
/// Scans every common place something can launch itself at boot or logon - not just
/// the registry Run keys most basic startup managers stop at - and lets the user
/// enable/disable or delete entries safely.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StartupManagerService
{
    private const string DisabledValuePrefix = "UltraUninstallerDisabled_";
    private const string DisabledShortcutFolderName = "Disabled by UltraUninstaller";
    private const string StartupApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string OwnServiceRecordPath = @"SOFTWARE\UltraUninstaller\ServicesSetToManual";

    private static readonly (RegistryHive Hive, RegistryView View, RegistryScope Scope)[] RunKeyLocations =
    {
        (RegistryHive.LocalMachine, RegistryView.Registry64, RegistryScope.LocalMachine64),
        (RegistryHive.LocalMachine, RegistryView.Registry32, RegistryScope.LocalMachine32OnWow64),
        (RegistryHive.CurrentUser, RegistryView.Registry64, RegistryScope.CurrentUser),
    };

    private const string RunKeySubPath64 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string RunKeySubPathWow = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ServicesKeyPath = @"SYSTEM\CurrentControlSet\Services";

    private readonly BackupService _backup;

    public StartupManagerService(BackupService? backup = null)
    {
        _backup = backup ?? new BackupService();
    }

    public async Task<IReadOnlyList<StartupItem>> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var items = new List<StartupItem>();

        progress?.Report(L.T("Checking Run registry entries"));
        items.AddRange(await Task.Run(ScanRegistryRun, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report(L.T("Checking Startup folder shortcuts"));
        items.AddRange(await Task.Run(ScanStartupFolder, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report(L.T("Checking scheduled tasks that run at logon (this can take a moment)"));
        items.AddRange(await ScanScheduledTasksAsync(progress, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();

        progress?.Report(L.T("Checking services set to start automatically"));
        items.AddRange(await Task.Run(ScanAutoStartServices, cancellationToken));

        return items
            .OrderBy(i => i.Source)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<StartupToggleOutcome> SetEnabledAsync(StartupItem item, bool enable)
    {
        try
        {
            return item.Source switch
            {
                StartupSource.RegistryRun => await Task.Run(() => ToggleRegistryRun(item, enable)),
                StartupSource.StartupFolder => await Task.Run(() => ToggleStartupFolder(item, enable)),
                StartupSource.ScheduledTask => await ToggleScheduledTaskAsync(item, enable),
                StartupSource.AutoStartService => await Task.Run(() => ToggleService(item, enable)),
                _ => new StartupToggleOutcome(false, L.T("Unknown startup source.")),
            };
        }
        catch (Exception ex)
        {
            return new StartupToggleOutcome(false, ex.Message);
        }
    }

    /// <summary>
    /// Permanently removes a startup entry (with a .reg backup first for Registry Run
    /// entries, Recycle Bin for Startup folder shortcuts, and schtasks /Delete for tasks).
    /// Windows services are refused to avoid breaking system stability.
    /// </summary>
    public async Task<StartupDeleteOutcome> DeleteAsync(StartupItem item)
    {
        try
        {
            return item.Source switch
            {
                StartupSource.RegistryRun => await DeleteRegistryRunAsync(item),
                StartupSource.StartupFolder => await Task.Run(() => DeleteStartupFolderShortcut(item)),
                StartupSource.ScheduledTask => await DeleteScheduledTaskAsync(item),
                StartupSource.AutoStartService => new StartupDeleteOutcome(false, L.T("Windows services cannot be deleted here. Disable the service instead."), null),
                _ => new StartupDeleteOutcome(false, L.T("Unknown startup source."), null),
            };
        }
        catch (Exception ex)
        {
            return new StartupDeleteOutcome(false, ex.Message, null);
        }
    }

    // ================= Registry Run =================

    private static IReadOnlyList<StartupItem> ScanRegistryRun()
    {
        var items = new List<StartupItem>();

        foreach (var (hive, view, scope) in RunKeyLocations)
        {
            var subPath = scope == RegistryScope.LocalMachine32OnWow64 ? RunKeySubPathWow : RunKeySubPath64;

            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            MigrateLegacyRenamedRunValues(baseKey, subPath, scope);

            using var runKey = baseKey.OpenSubKey(subPath);
            if (runKey is null)
                continue;

            foreach (var valueName in runKey.GetValueNames())
            {
                if (runKey.GetValue(valueName) is not string rawCommand || string.IsNullOrWhiteSpace(rawCommand))
                    continue;

                var displayName = valueName.StartsWith(DisabledValuePrefix, StringComparison.Ordinal)
                    ? valueName[DisabledValuePrefix.Length..]
                    : valueName;
                var isDisabled = !valueName.StartsWith(DisabledValuePrefix, StringComparison.Ordinal)
                                 && IsApprovedDisabled(ApprovedHive(scope), ApprovedRunSubKey(scope), valueName);

                var (exePath, _) = InstallerTypeDetector.SplitCommandLine(rawCommand);
                var fileInfo = TryGetFileInfo(exePath);

                items.Add(new StartupItem
                {
                    Source = StartupSource.RegistryRun,
                    Name = displayName,
                    Description = fileInfo.Description,
                    Publisher = fileInfo.Publisher,
                    FilePath = string.IsNullOrWhiteSpace(exePath) ? null : exePath,
                    IsSigned = fileInfo.IsSigned,
                    IsInUnusualLocation = fileInfo.IsInUnusualLocation,
                    IsEnabled = !isDisabled,
                    Identifier = valueName,
                    Scope = scope,
                });
            }
        }

        return items;
    }

    private static StartupToggleOutcome ToggleRegistryRun(StartupItem item, bool enable)
    {
        if (item.Scope is not RegistryScope scope)
            return new StartupToggleOutcome(false, L.T("Missing registry scope."));

        var (hive, view, subPath) = ResolveRunLocation(scope);

        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var runKey = baseKey.OpenSubKey(subPath, writable: true);
        if (runKey is null)
            return new StartupToggleOutcome(false, L.T("Run key not found."));

        var valueName = item.Identifier;

        if (valueName.StartsWith(DisabledValuePrefix, StringComparison.Ordinal))
        {
            var data = runKey.GetValue(valueName);
            if (data is null)
                return new StartupToggleOutcome(false, L.T("Value no longer exists (already changed elsewhere?)."));

            var originalName = valueName[DisabledValuePrefix.Length..];
            runKey.SetValue(originalName, data);
            runKey.DeleteValue(valueName, throwOnMissingValue: false);
            valueName = originalName;
        }
        else if (runKey.GetValue(valueName) is null)
        {
            return new StartupToggleOutcome(false, L.T("Value no longer exists (already changed elsewhere?)."));
        }

        SetApproved(ApprovedHive(scope), ApprovedRunSubKey(scope), valueName, enable);
        return new StartupToggleOutcome(true, null);
    }

    private async Task<StartupDeleteOutcome> DeleteRegistryRunAsync(StartupItem item)
    {
        if (item.Scope is not RegistryScope scope)
            return new StartupDeleteOutcome(false, L.T("Missing registry scope."), null);

        var (hive, view, subPath) = ResolveRunLocation(scope);
        var hiveName = hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
        var fullPath = $@"{hiveName}\{subPath}";

        var backupOutcome = await _backup.ExportRegistryKeyAsync(fullPath, $"Startup_{item.Name}");
        if (!backupOutcome.Success)
        {
            return new StartupDeleteOutcome(false,
                L.F("Nothing was changed, because the backup could not be created first: {0}", backupOutcome.Message ?? L.T("reg.exe export failed.")),
                null);
        }

        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var runKey = baseKey.OpenSubKey(subPath, writable: true);
        if (runKey is null)
            return new StartupDeleteOutcome(false, L.T("Run key not found."), backupOutcome.Path);

        runKey.DeleteValue(item.Identifier, throwOnMissingValue: false);
        return new StartupDeleteOutcome(true, null, backupOutcome.Path);
    }

    private static (RegistryHive Hive, RegistryView View, string SubPath) ResolveRunLocation(RegistryScope scope) => scope switch
    {
        RegistryScope.LocalMachine64 => (RegistryHive.LocalMachine, RegistryView.Registry64, RunKeySubPath64),
        RegistryScope.LocalMachine32OnWow64 => (RegistryHive.LocalMachine, RegistryView.Registry32, RunKeySubPathWow),
        RegistryScope.CurrentUser => (RegistryHive.CurrentUser, RegistryView.Registry64, RunKeySubPath64),
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

    // ================= Startup folder =================

    private static IReadOnlyList<StartupItem> ScanStartupFolder()
    {
        var items = new List<StartupItem>();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
        };

        foreach (var root in roots.Where(Directory.Exists).Distinct())
        {
            var approvedHive = IsCommonStartupFolder(root) ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;

            foreach (var shortcut in SafeGetFiles(root, "*.lnk"))
            {
                var disabled = IsApprovedDisabled(approvedHive, "StartupFolder", Path.GetFileName(shortcut));
                items.Add(BuildStartupFolderItem(shortcut, isEnabled: !disabled));
            }

            var disabledFolder = Path.Combine(root, DisabledShortcutFolderName);
            if (Directory.Exists(disabledFolder))
            {
                foreach (var shortcut in SafeGetFiles(disabledFolder, "*.lnk"))
                    items.Add(BuildStartupFolderItem(shortcut, isEnabled: false));
            }
        }

        return items;
    }

    private static StartupItem BuildStartupFolderItem(string shortcutPath, bool isEnabled)
    {
        var targetPath = ShortcutHelper.TryResolveTarget(shortcutPath);
        var fileInfo = TryGetFileInfo(targetPath);
        var name = Path.GetFileNameWithoutExtension(shortcutPath);

        return new StartupItem
        {
            Source = StartupSource.StartupFolder,
            Name = name,
            Description = fileInfo.Description,
            Publisher = fileInfo.Publisher,
            FilePath = targetPath ?? shortcutPath,
            IsSigned = fileInfo.IsSigned,
            IsInUnusualLocation = fileInfo.IsInUnusualLocation,
            IsEnabled = isEnabled,
            Identifier = shortcutPath,
        };
    }

    private static StartupToggleOutcome ToggleStartupFolder(StartupItem item, bool enable)
    {
        var currentPath = item.Identifier;
        if (!File.Exists(currentPath))
            return new StartupToggleOutcome(false, L.T("Shortcut file no longer exists."));

        var startupRoot = Path.GetDirectoryName(Path.GetDirectoryName(currentPath)) is { } grandParent
                           && Path.GetFileName(Path.GetDirectoryName(currentPath)) == DisabledShortcutFolderName
            ? grandParent
            : Path.GetDirectoryName(currentPath)!;

        var fileName = Path.GetFileName(currentPath);
        var isInLegacyHoldingFolder = !string.Equals(Path.GetDirectoryName(currentPath), startupRoot, StringComparison.OrdinalIgnoreCase);

        if (isInLegacyHoldingFolder)
        {
            var destination = Path.Combine(startupRoot, fileName);
            File.Move(currentPath, destination, overwrite: true);
            TryDeleteEmptyFolder(Path.GetDirectoryName(currentPath)!);
        }

        var approvedHive = IsCommonStartupFolder(startupRoot) ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        SetApproved(approvedHive, "StartupFolder", fileName, enable);
        return new StartupToggleOutcome(true, null);
    }

    private static StartupDeleteOutcome DeleteStartupFolderShortcut(StartupItem item)
    {
        if (!File.Exists(item.Identifier))
            return new StartupDeleteOutcome(true, null, null);

        var (ok, error) = ShellRecycleBin.SendToRecycleBin(item.Identifier);
        return ok
            ? new StartupDeleteOutcome(true, null, null)
            : new StartupDeleteOutcome(false, error, null);
    }

    // ================= Scheduled Tasks =================

    private async Task<IReadOnlyList<StartupItem>> ScanScheduledTasksAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        // One bulk dump of all task definitions via `/Query /XML ONE` takes ~1s instead of
        // spawning schtasks.exe 150-200 times sequentially.
        var bulkResult = await ProcessRunner.RunAsync("schtasks.exe", "/Query /XML ONE", TimeSpan.FromSeconds(30), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (bulkResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(bulkResult.StandardOutput))
        {
            var parsed = ParseBulkScheduledTasksXml(bulkResult.StandardOutput);
            if (parsed is not null)
                return parsed;
        }

        // Fallback to per-task query if the OS version didn't support `/XML ONE`.
        return await ScanScheduledTasksLegacyAsync(progress, cancellationToken);
    }

    internal static IReadOnlyList<StartupItem>? ParseBulkScheduledTasksXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            if (doc.Root is null)
                return null;

            var items = new List<StartupItem>();
            foreach (var taskElement in doc.Root.Elements().Where(e => e.Name.LocalName == "Task"))
            {
                var item = TryBuildScheduledTaskItem(taskElement);
                if (item is not null)
                    items.Add(item);
            }

            return items;
        }
        catch
        {
            return null;
        }
    }

    private static StartupItem? TryBuildScheduledTaskItem(XElement taskElement)
    {
        var triggers = taskElement.Elements().FirstOrDefault(e => e.Name.LocalName == "Triggers");
        if (triggers is null)
            return null;

        var logonTriggers = triggers.Elements().Where(e => e.Name.LocalName == "LogonTrigger").ToList();
        if (logonTriggers.Count == 0)
            return null;

        var regInfo = taskElement.Elements().FirstOrDefault(e => e.Name.LocalName == "RegistrationInfo");
        var uri = regInfo?.Elements().FirstOrDefault(e => e.Name.LocalName == "URI")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(uri))
            return null;

        var settings = taskElement.Elements().FirstOrDefault(e => e.Name.LocalName == "Settings");
        var settingsEnabledText = settings?.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value?.Trim();
        var settingsEnabled = !string.Equals(settingsEnabledText, "false", StringComparison.OrdinalIgnoreCase);

        var anyLogonTriggerEnabled = logonTriggers.Any(t =>
        {
            var tEnabled = t.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled")?.Value?.Trim();
            return !string.Equals(tEnabled, "false", StringComparison.OrdinalIgnoreCase);
        });

        var isEnabled = settingsEnabled && anyLogonTriggerEnabled;

        var actions = taskElement.Elements().FirstOrDefault(e => e.Name.LocalName == "Actions");
        var exec = actions?.Elements().FirstOrDefault(e => e.Name.LocalName == "Exec");
        var command = exec?.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value?.Trim();
        if (!string.IsNullOrEmpty(command))
            command = command.Trim('"');

        var description = regInfo?.Elements().FirstOrDefault(e => e.Name.LocalName == "Description")?.Value?.Trim();
        var author = regInfo?.Elements().FirstOrDefault(e => e.Name.LocalName == "Author")?.Value?.Trim();

        var fileInfo = TryGetFileInfo(command);

        return new StartupItem
        {
            Source = StartupSource.ScheduledTask,
            Name = uri.TrimStart('\\'),
            Description = string.IsNullOrWhiteSpace(description) ? fileInfo.Description : description,
            Publisher = string.IsNullOrWhiteSpace(author) ? fileInfo.Publisher : author,
            FilePath = string.IsNullOrWhiteSpace(command) ? null : command,
            IsSigned = fileInfo.IsSigned,
            IsInUnusualLocation = fileInfo.IsInUnusualLocation,
            IsEnabled = isEnabled,
            Identifier = uri,
        };
    }

    private async Task<IReadOnlyList<StartupItem>> ScanScheduledTasksLegacyAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var items = new List<StartupItem>();

        var listResult = await RunProcessAsync("schtasks.exe", "/Query /FO CSV /NH", TimeSpan.FromSeconds(30), cancellationToken);
        if (listResult.ExitCode != 0 || listResult.Output is null)
            return items;

        var taskNames = listResult.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseFirstCsvField)
            .Where(name => !string.IsNullOrWhiteSpace(name) && name != "TaskName")
            .Distinct()
            .ToList();

        for (var i = 0; i < taskNames.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var taskName = taskNames[i];
            progress?.Report(L.F("Checking scheduled task {0} of {1}: {2}", i + 1, taskNames.Count, taskName));

            var xmlResult = await RunProcessAsync("schtasks.exe", $"/Query /TN \"{taskName}\" /XML", TimeSpan.FromSeconds(10), cancellationToken);
            if (xmlResult.ExitCode != 0 || xmlResult.Output is null)
                continue;

            try
            {
                var doc = XDocument.Parse(xmlResult.Output, LoadOptions.None);
                if (doc.Root is null)
                    continue;

                var item = TryBuildScheduledTaskItem(doc.Root);
                if (item is not null)
                    items.Add(item);
            }
            catch
            {
                // Skip unparseable task XML.
            }
        }

        return items;
    }

    private static async Task<StartupToggleOutcome> ToggleScheduledTaskAsync(StartupItem item, bool enable)
    {
        var flag = enable ? "/Enable" : "/Disable";
        var result = await RunProcessAsync("schtasks.exe", $"/Change /TN \"{item.Identifier}\" {flag}", TimeSpan.FromSeconds(15));
        return result.ExitCode == 0
            ? new StartupToggleOutcome(true, null)
            : new StartupToggleOutcome(false, string.IsNullOrWhiteSpace(result.Output)
                ? L.F("schtasks exited with code {0}.", result.ExitCode)
                : result.Output.Trim());
    }

    private static async Task<StartupDeleteOutcome> DeleteScheduledTaskAsync(StartupItem item)
    {
        var result = await RunProcessAsync("schtasks.exe", $"/Delete /TN \"{item.Identifier}\" /F", TimeSpan.FromSeconds(15));
        return result.ExitCode == 0
            ? new StartupDeleteOutcome(true, null, null)
            : new StartupDeleteOutcome(false, string.IsNullOrWhiteSpace(result.Output)
                ? L.F("schtasks exited with code {0}.", result.ExitCode)
                : result.Output.Trim(), null);
    }

    // ================= Auto-start Services =================

    private static IReadOnlyList<StartupItem> ScanAutoStartServices()
    {
        var items = new List<StartupItem>();

        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var servicesKey = baseKey.OpenSubKey(ServicesKeyPath);
        if (servicesKey is null)
            return items;

        var ownManualRecord = ReadOwnServiceRecord(baseKey);

        foreach (var serviceName in servicesKey.GetSubKeyNames())
        {
            using var serviceKey = servicesKey.OpenSubKey(serviceName);
            if (serviceKey is null)
                continue;

            var start = serviceKey.GetValue("Start") as int?;
            var type = serviceKey.GetValue("Type") as int?;

            const int SERVICE_WIN32_OWN_PROCESS = 0x10;
            const int SERVICE_WIN32_SHARE_PROCESS = 0x20;
            if (type is null || (type & (SERVICE_WIN32_OWN_PROCESS | SERVICE_WIN32_SHARE_PROCESS)) == 0)
                continue;

            var setToManualByUs = start == 3 && ownManualRecord.Contains(serviceName);
            if (start != 2 && !setToManualByUs)
                continue;

            var rawDisplayName = serviceKey.GetValue("DisplayName") as string;
            var displayName = ResolveIndirectString(rawDisplayName) ?? serviceName;

            var rawDescription = serviceKey.GetValue("Description") as string;
            var description = ResolveIndirectString(rawDescription);

            var imagePath = NormalizeServiceImagePath(serviceKey.GetValue("ImagePath") as string);
            var (exePath, _) = string.IsNullOrWhiteSpace(imagePath) ? (null, null) : InstallerTypeDetector.SplitCommandLine(imagePath);
            var fileInfo = TryGetFileInfo(exePath);

            items.Add(new StartupItem
            {
                Source = StartupSource.AutoStartService,
                Name = displayName,
                Description = description ?? fileInfo.Description,
                Publisher = fileInfo.Publisher,
                FilePath = exePath,
                IsSigned = fileInfo.IsSigned,
                IsInUnusualLocation = fileInfo.IsInUnusualLocation,
                IsEnabled = start == 2,
                Identifier = serviceName,
            });
        }

        return items;
    }

    private static string? NormalizeServiceImagePath(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;

        var trimmed = imagePath.Trim();
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        if (trimmed.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(windowsDir, trimmed[@"\SystemRoot\".Length..]);

        if (trimmed.StartsWith(@"SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(windowsDir, trimmed[@"SystemRoot\".Length..]);

        if (trimmed.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(windowsDir, trimmed);

        return trimmed;
    }

    private static string? ResolveIndirectString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (!value.StartsWith('@'))
            return value;

        var buffer = new StringBuilder(512);
        var hr = SHLoadIndirectString(value, buffer, (uint)buffer.Capacity, IntPtr.Zero);
        if (hr == 0 && buffer.Length > 0)
            return buffer.ToString();

        return null;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, uint cchOutBuf, IntPtr ppvReserved);

    private static StartupToggleOutcome ToggleService(StartupItem item, bool enable)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var serviceKey = baseKey.OpenSubKey($@"{ServicesKeyPath}\{item.Identifier}", writable: true);
        if (serviceKey is null)
            return new StartupToggleOutcome(false, L.T("Service registry key no longer exists."));

        serviceKey.SetValue("Start", enable ? 2 : 3, RegistryValueKind.DWord);

        using var recordKey = baseKey.CreateSubKey(OwnServiceRecordPath, writable: true);
        if (enable)
            recordKey.DeleteValue(item.Identifier, throwOnMissingValue: false);
        else
            recordKey.SetValue(item.Identifier, 1, RegistryValueKind.DWord);

        return new StartupToggleOutcome(true, null);
    }

    // ================= StartupApproved =================

    private static RegistryHive ApprovedHive(RegistryScope scope) =>
        scope == RegistryScope.CurrentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;

    private static string ApprovedRunSubKey(RegistryScope scope) =>
        scope == RegistryScope.LocalMachine32OnWow64 ? "Run32" : "Run";

    private static bool IsApprovedDisabled(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey($@"{StartupApprovedPath}\{subKey}");
            return key?.GetValue(valueName) is byte[] { Length: > 0 } data && (data[0] & 1) == 1;
        }
        catch
        {
            return false;
        }
    }

    private static void SetApproved(RegistryHive hive, string subKey, string valueName, bool enable)
    {
        var data = new byte[12];
        if (enable)
        {
            data[0] = 0x02;
        }
        else
        {
            data[0] = 0x03;
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
        }

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = baseKey.CreateSubKey($@"{StartupApprovedPath}\{subKey}", writable: true);
        key.SetValue(valueName, data, RegistryValueKind.Binary);
    }

    private static void MigrateLegacyRenamedRunValues(RegistryKey baseKey, string subPath, RegistryScope scope)
    {
        try
        {
            using var runKey = baseKey.OpenSubKey(subPath, writable: true);
            if (runKey is null)
                return;

            foreach (var legacyName in runKey.GetValueNames().Where(n => n.StartsWith(DisabledValuePrefix, StringComparison.Ordinal)))
            {
                var originalName = legacyName[DisabledValuePrefix.Length..];
                var data = runKey.GetValue(legacyName);
                if (data is null || string.IsNullOrEmpty(originalName))
                    continue;

                if (runKey.GetValue(originalName) is null)
                    runKey.SetValue(originalName, data, runKey.GetValueKind(legacyName));

                runKey.DeleteValue(legacyName, throwOnMissingValue: false);
                SetApproved(ApprovedHive(scope), ApprovedRunSubKey(scope), originalName, enable: false);
            }
        }
        catch
        {
            // No write access (e.g. HKLM without admin rights)
        }
    }

    private static bool IsCommonStartupFolder(string folder) =>
        string.Equals(Path.TrimEndingDirectorySeparator(folder),
                      Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)),
                      StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteEmptyFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch
        {
            // Cosmetic only.
        }
    }

    private static HashSet<string> ReadOwnServiceRecord(RegistryKey localMachine)
    {
        try
        {
            using var key = localMachine.OpenSubKey(OwnServiceRecordPath);
            return key is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(key.GetValueNames(), StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    // ================= Shared helpers =================

    private sealed record FileInfoSummary(string? Description, string? Publisher, bool? IsSigned, bool IsInUnusualLocation);

    private static FileInfoSummary TryGetFileInfo(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new FileInfoSummary(null, null, null, false);

        filePath = Environment.ExpandEnvironmentVariables(filePath);
        if (!File.Exists(filePath))
            return new FileInfoSummary(null, null, null, false);

        string? description = null;
        string? publisher = null;
        bool? isSigned;

        try
        {
            var versionInfo = FileVersionInfo.GetVersionInfo(filePath);
            description = string.IsNullOrWhiteSpace(versionInfo.FileDescription) ? null : versionInfo.FileDescription;
            publisher = string.IsNullOrWhiteSpace(versionInfo.CompanyName) ? null : versionInfo.CompanyName;
        }
        catch
        {
            // No/unreadable version info
        }

        try
        {
            using var cert = X509Certificate.CreateFromSignedFile(filePath);
            isSigned = cert is not null;
        }
        catch
        {
            isSigned = false;
        }

        var lowerPath = filePath.ToLowerInvariant();
        var isUnusual = lowerPath.Contains(@"\temp\") || lowerPath.Contains(@"\downloads\") ||
                         lowerPath.Contains(@"\appdata\local\temp\");

        return new FileInfoSummary(description, publisher, isSigned, isUnusual);
    }

    private static IEnumerable<string> SafeGetFiles(string path, string pattern)
    {
        try { return Directory.GetFiles(path, pattern); }
        catch { return Array.Empty<string>(); }
    }

    internal static string ParseFirstCsvField(string csvLine)
    {
        if (string.IsNullOrEmpty(csvLine))
            return string.Empty;

        var trimmed = csvLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 0 ? trimmed[1..endQuote] : trimmed.Trim('"');
        }

        var comma = trimmed.IndexOf(',');
        return comma > 0 ? trimmed[..comma] : trimmed;
    }

    private static async Task<(int ExitCode, string? Output)> RunProcessAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunAsync(fileName, arguments, timeout, cancellationToken);
        return result.TimedOut || result.Cancelled
            ? (-1, null)
            : (result.ExitCode, result.ExitCode == 0 ? result.StandardOutput : result.CombinedOutput);
    }
}
