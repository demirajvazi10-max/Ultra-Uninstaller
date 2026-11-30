using UltraUninstaller.Core.Localization;
using UltraUninstaller.Core.Models;

namespace UltraUninstaller.App;

public sealed class LeftoverListItem
{
    public LeftoverListItem(LeftoverItem item)
    {
        Item = item;
    }

    public LeftoverItem Item { get; }

    public string KindDisplay => Item.Kind switch
    {
        LeftoverKind.InstallFolder => L.T("Install folder"),
        LeftoverKind.AppDataFolder => L.T("Data folder"),
        LeftoverKind.Shortcut => L.T("Shortcut"),
        _ => L.T("Unknown"),
    };

    public string Path => Item.Path;

    public string SizeDisplay
    {
        get
        {
            var mb = Item.SizeBytes / 1024.0 / 1024.0;
            if (mb >= 1)
                return string.Format(L.Culture, "{0:0.#} MB", mb);
            var kb = Math.Max(1, Item.SizeBytes / 1024.0);
            return string.Format(L.Culture, "{0:0.#} KB", kb);
        }
    }

    public string AutomationName => $"{KindDisplay}: {Path}, {SizeDisplay}";
}
