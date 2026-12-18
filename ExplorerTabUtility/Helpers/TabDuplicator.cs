using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using ExplorerTabUtility.WinAPI;
using UIAutomationClient;

namespace ExplorerTabUtility.Helpers;

/// <summary>
/// Opens a tab right next to the active one. Explorer always appends new tabs and has no command to move them,
/// only "Duplicate tab" in the context menu of a tab puts the new one next to it.
/// </summary>
public static class TabDuplicator
{
    private const int UIA_InvokePatternId = 10000;
    private const int UIA_SelectionItemPatternId = 10010;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_ClassNamePropertyId = 30012;
    private const int UIA_MenuItemControlTypeId = 50011;
    private const int UIA_TabItemControlTypeId = 50019;
    private const int MenuTimeoutMs = 1_500;
    private const int MenuRetryMs = 250;

    private static readonly Lazy<string?> MenuText = new(LoadMenuText);

    /// <returns>False if the menu item is not available, then nothing was changed.</returns>
    public static Task<bool> TryDuplicateActiveTabAsync(nint windowHandle)
    {
        // UI Automation must not be used from the UI thread
        return Task.Run(() =>
        {
            try
            {
                return TryDuplicateActiveTab(windowHandle);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Duplicating the tab failed: {ex}");
                return false;
            }
        });
    }

    private static bool TryDuplicateActiveTab(nint windowHandle)
    {
        // Never guess, the neighboring menu items close tabs
        if (MenuText.Value is not { Length: > 0 } menuText) return false;
        if (WinApi.IsIconic(windowHandle) || !WinApi.IsWindowVisible(windowHandle)) return false;

        var automation = new CUIAutomation8();
        if (FindActiveTab(automation, windowHandle) is not IUIAutomationElement3 tab)
        {
            Debug.WriteLine("Active tab not found");
            return false;
        }

        WinApi.GetWindowThreadProcessId(windowHandle, out var processId);

        var condition = automation.CreateAndCondition(
            automation.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_MenuItemControlTypeId),
            automation.CreatePropertyCondition(UIA_NamePropertyId, menuText));

        // After switching tabs Explorer ignores the request unless the tab has the focus, sometimes even then
        try { ((IUIAutomationElement)tab).SetFocus(); }
        catch { /* try it anyway */ }

        var watch = Stopwatch.StartNew();
        var nextRequestAt = 0L;
        while (watch.ElapsedMilliseconds < MenuTimeoutMs)
        {
            if (watch.ElapsedMilliseconds >= nextRequestAt && GetPopups(processId).Count == 0)
            {
                tab.ShowContextMenu();
                nextRequestAt = watch.ElapsedMilliseconds + MenuRetryMs;
            }

            foreach (var popup in GetPopups(processId))
            {
                IUIAutomationElement? item = null;
                try { item = automation.ElementFromHandle(popup).FindFirst(TreeScope.TreeScope_Descendants, condition); }
                catch { /* the popup is just being created or closed */ }

                if (item == null || item.CurrentIsEnabled == 0) continue;

                ((IUIAutomationInvokePattern)(object)item.GetCurrentPattern(UIA_InvokePatternId)).Invoke();
                Debug.WriteLine($"Duplicated the tab after {watch.ElapsedMilliseconds} ms");
                return true;
            }
            Thread.Sleep(10);
        }

        // Close the menu again, the caller opens the tab at the end
        Debug.WriteLine($"Menu item '{menuText}' not found");
        foreach (var popup in GetPopups(processId))
        {
            WinApi.PostMessage(popup, WinApi.WM_KEYDOWN, (nint)VirtualKey.Escape, 0);
            WinApi.PostMessage(popup, WinApi.WM_KEYUP, (nint)VirtualKey.Escape, 0);
        }
        return false;
    }

    private static IUIAutomationElement? FindActiveTab(IUIAutomation automation, nint windowHandle)
    {
        var condition = automation.CreateAndCondition(
            automation.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_TabItemControlTypeId),
            automation.CreatePropertyCondition(UIA_ClassNamePropertyId, "ListViewItem"));

        var tabCount = Helper.GetAllExplorerTabs(windowHandle).Count();

        // The tab strip is a direct child of the window, do not search the folder contents
        foreach (var island in WinApi.FindAllWindowsEx("Microsoft.UI.Content.DesktopChildSiteBridge", windowHandle))
        {
            var tabs = automation.ElementFromHandle(island).FindAll(TreeScope.TreeScope_Descendants, condition);
            if (tabs.Length != tabCount) continue;

            for (var i = 0; i < tabs.Length; i++)
            {
                var tab = tabs.GetElement(i);
                if ((object)tab.GetCurrentPattern(UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern { CurrentIsSelected: not 0 })
                    return tab;
            }
        }

        return null;
    }

    private static List<nint> GetPopups(uint processId)
    {
        return WinApi.FindAllWindowsEx("Microsoft.UI.Content.PopupWindowSiteBridge")
            .Where(h =>
            {
                // Explorer keeps the windows of closed menus and shows them again
                if (!WinApi.IsWindowVisible(h)) return false;
                WinApi.GetWindowThreadProcessId(h, out var id);
                return id == processId;
            })
            .ToList();
    }

    /// <summary>The text of the menu item in the language of Windows, taken from Explorer itself.</summary>
    private static string? LoadMenuText()
    {
        try
        {
            var systemApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps");
            foreach (var folder in Directory.GetDirectories(systemApps, "MicrosoftWindows.Client.*"))
            {
                var package = Path.GetFileName(folder);
                var separator = package.LastIndexOf('_');
                var resources = Path.Combine(folder, "resources.pri");
                if (separator < 0 || !File.Exists(resources)) continue;

                var text = new StringBuilder(260);
                var source = $"@{{{resources}?ms-resource://{package.Substring(0, separator)}/FileExplorerExtensions/Resources/DuplicateTab/Text}}";
                if (WinApi.SHLoadIndirectString(source, text, text.Capacity, 0) == 0 && text.Length > 0)
                    return text.ToString();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Reading the menu text failed: {ex}");
        }

        return null;
    }
}
