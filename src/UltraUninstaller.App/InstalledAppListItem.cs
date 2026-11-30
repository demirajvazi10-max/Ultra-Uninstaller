using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.App;

/// <summary>
/// Thin wrapper around Core's InstalledApp that adds UI-only formatted fields.
/// Kept separate from the Core model so Core stays free of any presentation concerns.
/// </summary>
public sealed class InstalledAppListItem
{
    public InstalledAppListItem(InstalledApp app)
    {
        App = app;
    }

    public InstalledApp App { get; }

    public string DisplayName => App.DisplayName;
    public string? DisplayVersion => App.DisplayVersion;
    public string? Publisher => App.Publisher;
    public string? InstallLocation => App.InstallLocation;

    public string InstallerTypeDisplay => App.DetectedInstallerKind switch
    {
        InstallerKind.Msi => "MSI",
        InstallerKind.Msix => L.T("Microsoft Store (MSIX)"),
        InstallerKind.InnoSetup => "Inno Setup",
        InstallerKind.NsisSetup => "NSIS",
        InstallerKind.InstallShield => "InstallShield",
        InstallerKind.Squirrel => "Squirrel",
        _ => L.T("Standard"),
    };

    public string EstimatedSizeDisplay =>
        App.EstimatedSizeKb is long kb
            ? string.Format(L.Culture, "{0:0.#} MB", kb / 1024.0)
            : L.T("Unknown");

    /// <summary>
    /// What a screen reader announces for this row.
    /// </summary>
    public string AutomationName => string.Join(", ", new[]
    {
        DisplayName,
        !string.IsNullOrWhiteSpace(DisplayVersion) ? L.F("version {0}", DisplayVersion) : null,
        !string.IsNullOrWhiteSpace(Publisher) ? L.F("publisher {0}", Publisher) : null,
        InstallerTypeDisplay,
        EstimatedSizeDisplay,
        !string.IsNullOrWhiteSpace(InstallLocation) ? L.F("installed at {0}", InstallLocation) : null,
    }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
