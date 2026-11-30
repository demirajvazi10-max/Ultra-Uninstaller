namespace UltraUninstaller.Core.Models;

public sealed class ContextMenuEntry
{
    public required string Name { get; init; }
    public required string TargetType { get; init; }
    public required string Command { get; init; }
    public required bool IsEnabled { get; init; }
    public required RegistryScope Scope { get; init; }
    public required string SubKeyPath { get; init; }
    public required string FullRegistryPath { get; init; }
}

public sealed class RestorePointEntry
{
    public required uint SequenceNumber { get; init; }
    public required string Description { get; init; }
    public required int RestorePointType { get; init; }
    public required DateTime CreationTime { get; init; }
}

public enum CleanupCandidateKind
{
    EmptyFolder,
    BrokenShortcut,
}

public sealed class CleanupCandidate
{
    public required CleanupCandidateKind Kind { get; init; }
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public string? Detail { get; init; }
}
