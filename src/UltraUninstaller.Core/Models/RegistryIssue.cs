namespace UltraUninstaller.Core.Models;

public enum RegistryIssueCategory
{
    /// <summary>An Uninstall entry whose own uninstaller .exe no longer exists on disk.</summary>
    OrphanedUninstallEntry,

    /// <summary>A "Run at startup" entry pointing at a program that no longer exists.</summary>
    OrphanedStartupEntry,

    /// <summary>A SharedDLLs reference whose DLL/EXE file no longer exists on disk.</summary>
    MissingSharedDll,

    /// <summary>An App Paths entry pointing to a missing executable.</summary>
    InvalidAppPath,

    /// <summary>A file extension or ProgID shell command pointing to a missing ProgID or executable.</summary>
    InvalidFileExtension,

    /// <summary>A COM/ActiveX CLSID or TypeLib entry pointing to a missing DLL/EXE/TLB.</summary>
    InvalidComEntry,

    /// <summary>A registered Windows Font whose font file no longer exists on disk.</summary>
    InvalidFont,

    /// <summary>A registered Help / HTML Help file that no longer exists on disk.</summary>
    InvalidHelpFile,

    /// <summary>A Windows sound event pointing to a missing .wav file.</summary>
    InvalidSoundEvent,

    /// <summary>A Shell MuiCache entry referencing a missing executable.</summary>
    InvalidMuiCache,

    /// <summary>A structural persistence/hijack technique (IFEO Debugger, Winlogon Shell/Userinit, AppInit_DLLs).</summary>
    SecurityReview,

    /// <summary>A Run-at-startup command containing a known "living off the land" pattern.</summary>
    SuspiciousStartupCommand,
}

/// <summary>
/// Controls which categories <see cref="Services.RegistryCleanerService"/> scans.
/// All safe categories default to true.
/// </summary>
public sealed class RegistryScanOptions
{
    public bool ScanOrphanedUninstalls { get; init; } = true;
    public bool ScanOrphanedStartups { get; init; } = true;
    public bool ScanSharedDlls { get; init; } = true;
    public bool ScanAppPaths { get; init; } = true;
    public bool ScanFileExtensions { get; init; } = true;
    public bool ScanComAndTypeLibs { get; init; } = true;
    public bool ScanFonts { get; init; } = true;
    public bool ScanHelpFiles { get; init; } = true;
    public bool ScanSoundEvents { get; init; } = true;
    public bool ScanMuiCache { get; init; } = true;
    public bool ScanSecurityReview { get; init; } = true;
    public bool ScanSuspiciousStartups { get; init; } = true;
}

/// <summary>
/// One flagged registry issue, with everything needed to both explain it to the user
/// and to remove exactly that one thing - never more than what was actually flagged.
/// </summary>
public sealed class RegistryIssue
{
    public required RegistryIssueCategory Category { get; init; }
    public required string DisplayName { get; init; }
    public required string Reason { get; init; }
    public required RegistryScope Scope { get; init; }

    /// <summary>Full path including hive name, e.g. HKEY_CURRENT_USER\...\Run - used for the pre-delete backup export and shown to the user.</summary>
    public required string FullRegistryPath { get; init; }

    /// <summary>Relative subkey path (no hive prefix) containing either the subkey or the value to delete.</summary>
    public required string ParentKeyPath { get; init; }

    /// <summary>Set when the fix deletes a subkey under ParentKeyPath.</summary>
    public string? SubKeyNameToDelete { get; init; }

    /// <summary>Set when the fix is a value under ParentKeyPath - either deleted (if CorrectedValueData is null) or reset to CorrectedValueData (if set).</summary>
    public string? ValueNameToDelete { get; init; }

    /// <summary>
    /// When set, "removing" this issue means resetting the value to this known-safe
    /// default instead of deleting it outright.
    /// </summary>
    public object? CorrectedValueData { get; init; }

    /// <summary>
    /// The raw data that made this an issue, used to re-surface an ignored item if it changes.
    /// </summary>
    public string? Evidence { get; init; }

    /// <summary>True when the user chose "Ignore this item" for exactly this entry and evidence.</summary>
    public bool IsIgnored { get; set; }

    /// <summary>Stable identity of the entry, independent of the UI language.</summary>
    public string IgnoreKey => $"{Category}|{FullRegistryPath}|{SubKeyNameToDelete ?? ValueNameToDelete}";

    public override string ToString() => DisplayName;
}
