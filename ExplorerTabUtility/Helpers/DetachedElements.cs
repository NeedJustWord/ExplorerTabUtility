using System.Windows;
using System.Collections.Generic;

namespace ExplorerTabUtility.Helpers;

/// <summary>
/// WPF updates DynamicResources only in windows. The tray icon and context menus do not belong to one,
/// so they get the dictionaries with the texts and colors directly when the language or the theme changes.
/// </summary>
public static class DetachedElements
{
    private static readonly List<FrameworkElement> Elements = [];

    public static void Register(FrameworkElement element) => Elements.Add(element);

    public static void Replace(ResourceDictionary? oldResources, ResourceDictionary newResources)
    {
        // Shared by all text boxes
        if (Application.Current.TryFindResource("TextBoxCustomContextMenu") is FrameworkElement menu)
            Replace(menu, oldResources, newResources);

        foreach (var element in Elements) Replace(element, oldResources, newResources);
    }

    private static void Replace(FrameworkElement element, ResourceDictionary? oldResources, ResourceDictionary newResources)
    {
        var dictionaries = element.Resources.MergedDictionaries;
        dictionaries.Add(newResources);
        if (oldResources != null) dictionaries.Remove(oldResources);
    }
}
