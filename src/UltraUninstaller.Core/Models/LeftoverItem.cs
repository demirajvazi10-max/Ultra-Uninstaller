namespace UltraUninstaller.Core.Models;

public enum LeftoverKind
{
    InstallFolder,
    Shortcut,
    AppDataFolder,
}

/// <summary>
/// A file, shortcut, or folder left behind after a standard/silent uninstall.
/// Shown to the user for confirmation before removal.
/// </summary>
public sealed class LeftoverItem
{
    public required LeftoverKind Kind { get; init; }
    public required string Path { get; init; }
    public long SizeBytes { get; init; }
}
