namespace UltraUninstaller.Core.Models;

public enum BackupKind
{
    RegistryFile,
    Folder,
}

/// <summary>
/// Represents one saved backup inside UltraUninstaller's backup folder (either a
/// .reg export or a copied folder), used by the Backup Manager UI.
/// </summary>
public sealed class BackupEntry
{
    public required BackupKind Kind { get; init; }
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required long SizeBytes { get; init; }
}
