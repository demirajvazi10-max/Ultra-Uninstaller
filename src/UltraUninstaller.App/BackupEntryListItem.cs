using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.App;

public sealed class BackupEntryListItem
{
    public BackupEntryListItem(BackupEntry entry)
    {
        Entry = entry;
    }

    public BackupEntry Entry { get; }

    public string Name => Entry.Name;
    public bool IsRegistryFile => Entry.Kind == BackupKind.RegistryFile;

    public string KindDisplay => Entry.Kind == BackupKind.RegistryFile
        ? L.T("Registry backup (.reg)")
        : L.T("Folder backup");

    public string CreatedDisplay => Entry.CreatedAt.ToString("g", L.Culture);

    public string SizeDisplay
    {
        get
        {
            var mb = Entry.SizeBytes / 1024.0 / 1024.0;
            if (mb >= 1)
                return string.Format(L.Culture, "{0:0.#} MB", mb);
            var kb = Math.Max(1, Entry.SizeBytes / 1024.0);
            return string.Format(L.Culture, "{0:0.#} KB", kb);
        }
    }

    public string AutomationName => $"{Name}, {KindDisplay}, {CreatedDisplay}, {SizeDisplay}";
}
