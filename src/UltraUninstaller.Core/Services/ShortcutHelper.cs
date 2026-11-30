using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace UltraUninstaller.Core.Services;

/// <summary>Reads where a .lnk shortcut points, through the Windows Script Host COM object.</summary>
[SupportedOSPlatform("windows")]
internal static class ShortcutHelper
{
    public static string? TryResolveTarget(string shortcutPath)
    {
        object? shellObj = null;
        object? shortcutObj = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return null;

            shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null)
                return null;

            dynamic shell = shellObj;
            shortcutObj = shell.CreateShortcut(shortcutPath);
            if (shortcutObj is null)
                return null;

            dynamic shortcut = shortcutObj;
            string target = shortcut.TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch
        {
            return null; // Best effort - an unreadable shortcut is simply treated as "unknown target".
        }
        finally
        {
            if (shortcutObj is not null && Marshal.IsComObject(shortcutObj))
                Marshal.FinalReleaseComObject(shortcutObj);
            if (shellObj is not null && Marshal.IsComObject(shellObj))
                Marshal.FinalReleaseComObject(shellObj);
        }
    }
}
