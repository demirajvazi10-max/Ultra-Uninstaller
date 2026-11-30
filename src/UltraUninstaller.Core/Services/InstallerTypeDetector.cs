using System.Text.RegularExpressions;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.Core.Services;

/// <summary>
/// Parsed, ready-to-run command line for an uninstall attempt.
/// </summary>
public sealed record UninstallCommand(string FileName, string Arguments, InstallerKind Kind, bool UsedInferredSwitch = false);

/// <summary>
/// Guesses which installer technology produced a given UninstallString, and knows
/// the silent/quiet switch each technology understands. This is what lets us turn
/// an uninstaller whose own GUI is a black box (like CapCut's) into something that
/// runs with zero visible window.
/// </summary>
public static class InstallerTypeDetector
{
    private static readonly string[] ExecutableExtensions = { ".exe", ".msi", ".bat", ".cmd", ".com" };

    public static InstallerKind Detect(InstalledApp app)
    {
        if (app.DetectedInstallerKind == InstallerKind.Msix)
            return InstallerKind.Msix;

        if (app.LooksLikeMsi)
            return InstallerKind.Msi;

        var raw = (app.UninstallString ?? app.QuietUninstallString ?? string.Empty).ToLowerInvariant();

        if (raw.Contains("remove-appxpackage"))
            return InstallerKind.Msix;

        if (raw.Contains("msiexec"))
            return InstallerKind.Msi;

        if (Regex.IsMatch(raw, @"\bunins\d+\.exe\b"))
            return InstallerKind.InnoSetup; // Inno Setup always names its uninstaller uninsXXX.exe (e.g. unins000.exe)

        if (raw.Contains("update.exe") && raw.Contains("--uninstall"))
            return InstallerKind.Squirrel; // Electron/Squirrel apps (common for Chromium-based creator tools)

        if (raw.Contains("uninstall.exe") && (app.InstallLocation?.Length ?? 0) > 0)
            return InstallerKind.NsisSetup; // Very common NSIS convention

        if (raw.Contains("installshield") || raw.Contains("isuninst"))
            return InstallerKind.InstallShield;

        return InstallerKind.Unknown;
    }

    /// <summary>
    /// Given a detected kind, returns the best silent uninstall command we can build —
    /// preferring the app's own QuietUninstallString when present, then falling back
    /// to appending the standard silent switch for that installer family.
    /// </summary>
    public static UninstallCommand? BuildSilentCommand(InstalledApp app)
    {
        var kind = app.DetectedInstallerKind == InstallerKind.Unknown
            ? Detect(app)
            : app.DetectedInstallerKind;

        if (kind == InstallerKind.Msix)
        {
            var pkgFullName = app.RegistryKeyName;
            if (string.IsNullOrWhiteSpace(pkgFullName))
                return null;

            return new UninstallCommand(
                "powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"Remove-AppxPackage -Package '{pkgFullName.Replace("'", "''")}'\"",
                InstallerKind.Msix,
                UsedInferredSwitch: false);
        }

        // Layer 1: the app told us how to be quiet. Trust it as-is.
        if (!string.IsNullOrWhiteSpace(app.QuietUninstallString))
        {
            var (file, args) = SplitCommandLine(app.QuietUninstallString!);
            return new UninstallCommand(file, args, kind, UsedInferredSwitch: false);
        }

        if (string.IsNullOrWhiteSpace(app.UninstallString))
            return null;

        var (baseFile, baseArgs) = SplitCommandLine(app.UninstallString!);

        return kind switch
        {
            // Many MSI UninstallStrings are "MsiExec.exe /I{ProductCode}" - /I means install/repair
            // (it only shows the maintenance dialog interactively). Run quietly as-is it would
            // silently REPAIR the product instead of removing it, so switch it to /X.
            InstallerKind.Msi => BuildMsiQuietCommand(app)
                ?? BuildWithSwitch(baseFile, Regex.Replace(baseArgs, @"(?i)(^|\s)/I(?=\s*\{)", "$1/X"), "/quiet /norestart", kind),
            InstallerKind.InnoSetup => BuildWithSwitch(baseFile, baseArgs, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", kind),
            InstallerKind.NsisSetup => BuildWithSwitch(baseFile, baseArgs, "/S", kind),
            InstallerKind.Squirrel => BuildWithSwitch(baseFile, baseArgs, "--silent", kind),
            InstallerKind.InstallShield => BuildWithSwitch(baseFile, baseArgs, "/s /v/qn", kind),
            _ => new UninstallCommand(baseFile, baseArgs, kind, UsedInferredSwitch: false), // Unknown: try it verbatim, no switch guessing.
        };
    }

    private static UninstallCommand BuildWithSwitch(string file, string existingArgs, string switchToAdd, InstallerKind kind)
    {
        var updatedArgs = AppendIfMissing(existingArgs, switchToAdd, out var added);
        return new UninstallCommand(file, updatedArgs, kind, UsedInferredSwitch: added);
    }

    private static UninstallCommand? BuildMsiQuietCommand(InstalledApp app)
    {
        if (!app.LooksLikeMsi)
            return null;

        // Registry key name for MSI entries is the ProductCode itself, e.g. {A1B2C3D4-...}
        return new UninstallCommand("msiexec.exe", $"/x {app.RegistryKeyName} /quiet /norestart", InstallerKind.Msi, UsedInferredSwitch: false);
    }

    private static string AppendIfMissing(string existingArgs, string switchToAdd, out bool wasAdded)
    {
        if (existingArgs.Contains(switchToAdd.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
        {
            wasAdded = false;
            return existingArgs; // Already has some form of a silent switch, don't double up.
        }

        wasAdded = true;
        return string.IsNullOrWhiteSpace(existingArgs) ? switchToAdd : $"{existingArgs} {switchToAdd}";
    }

    /// <summary>
    /// Splits a raw registry UninstallString ("path\to\exe.exe" /arg1 /arg2) into an
    /// executable path and its argument string, handling the quoted-path case that's
    /// almost always present when the install path contains spaces.
    ///
    /// For an UNQUOTED path that itself contains spaces, tries progressively longer
    /// space-joined prefixes against the real filesystem and takes the longest one that
    /// actually exists. When the file is missing on disk (e.g. an orphaned registry entry),
    /// looks for an executable extension boundary (.exe, .msi, .bat, .cmd, .com) before
    /// falling back to a first-space split, so "C:\Program Files\Old\uninst.exe /S"
    /// doesn't truncate to "C:\Program".
    /// </summary>
    internal static (string FileName, string Arguments) SplitCommandLine(string commandLine)
    {
        commandLine = commandLine.Trim();

        if (commandLine.StartsWith('"'))
        {
            var match = Regex.Match(commandLine, "^\"(?<path>[^\"]+)\"(?<rest>.*)$");
            if (match.Success)
                return (match.Groups["path"].Value, match.Groups["rest"].Value.Trim());
        }

        if (!commandLine.Contains(' '))
            return (commandLine, string.Empty);

        var tokens = commandLine.Split(' ');
        for (var take = tokens.Length; take >= 1; take--)
        {
            var candidate = string.Join(' ', tokens.Take(take));
            var expanded = Environment.ExpandEnvironmentVariables(candidate);
            if (File.Exists(expanded))
            {
                var rest = string.Join(' ', tokens.Skip(take)).Trim();
                return (candidate, rest);
            }
        }

        // File wasn't found on disk (common for orphaned entries). If a token ends with
        // a known executable extension (e.g. "...\uninst.exe /S"), split right after it
        // instead of truncating at "C:\Program".
        for (var i = 0; i < tokens.Length; i++)
        {
            if (ExecutableExtensions.Any(ext => tokens[i].EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            {
                var candidate = string.Join(' ', tokens.Take(i + 1));
                var rest = string.Join(' ', tokens.Skip(i + 1)).Trim();
                return (candidate, rest);
            }
        }

        var firstSpace = commandLine.IndexOf(' ');
        return (commandLine[..firstSpace], commandLine[(firstSpace + 1)..].Trim());
    }
}
