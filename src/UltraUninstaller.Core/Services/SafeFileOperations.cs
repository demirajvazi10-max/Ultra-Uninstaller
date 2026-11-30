using System.Security;

namespace UltraUninstaller.Core.Services;

/// <summary>
/// Shared, safe filesystem helpers for walking and deleting folder trees.
/// Never follows junctions/symlinks (reparse points), clears ReadOnly/Hidden/System
/// attributes so plain deletes don't fail unnecessarily, and skips unreadable entries
/// when measuring sizes.
/// </summary>
internal static class SafeFileOperations
{
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Walks a folder tree without following reparse points and returns total bytes
    /// and whether any subfolder/file could not be accessed (making the total a lower bound).
    /// </summary>
    public static (long SizeBytes, bool Approximate) GetDirectorySize(string path, CancellationToken cancellationToken = default)
    {
        long total = 0;
        var approximate = false;
        var pending = new Stack<string>();
        pending.Push(path);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                approximate = true;
                files = Array.Empty<string>();
            }

            foreach (var file in files)
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch
                {
                    approximate = true;
                }
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                approximate = true;
                subDirs = Array.Empty<string>();
            }

            foreach (var subDir in subDirs)
            {
                if (IsReparsePoint(subDir))
                {
                    approximate = true;
                    continue;
                }

                pending.Push(subDir);
            }
        }

        return (total, approximate);
    }

    /// <summary>
    /// Recursively deletes a directory after clearing ReadOnly/Hidden/System attributes
    /// on files and subdirectories. Reparse points (junctions/symlinks) are unlinked
    /// without recursing into their targets.
    /// </summary>
    public static void DeleteDirectorySafely(string path)
    {
        if (!Directory.Exists(path))
            return;

        if (PathSafety.IsProtected(path))
            throw new UnauthorizedAccessException($"Refusing to delete protected path: {path}");

        if (IsReparsePoint(path))
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); }
            catch { /* Best effort; File.Delete below surfaces real failures. */ }
            File.Delete(file);
        }

        foreach (var subDir in Directory.EnumerateDirectories(path))
        {
            DeleteDirectorySafely(subDir);
        }

        try { File.SetAttributes(path, FileAttributes.Normal); }
        catch { /* Best effort */ }
        Directory.Delete(path, recursive: false);
    }
}
