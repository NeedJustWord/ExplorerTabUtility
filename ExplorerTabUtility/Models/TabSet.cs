using System;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Models;

/// <summary>A list of folders that are opened together as tabs.</summary>
public class TabSet
{
    public const int Count = 10;

    public string Name { get; set; } = string.Empty;
    public string[] Folders { get; set; } = Array.Empty<string>();

    public string GetTitle(int number)
    {
        var title = Localizer.Format("TabSets.Title", number);
        return string.IsNullOrWhiteSpace(Name) ? title : $"{title}: {Name}";
    }
}
