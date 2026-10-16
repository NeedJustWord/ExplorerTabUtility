using Shell32;
using SHDocVw;
using System;
using System.Linq;
using System.Windows;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Interop;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.WinAPI;
using ExplorerTabUtility.UI.Views;

namespace ExplorerTabUtility.Hooks;

using WindowEntry = DualKeyEntry<InternetExplorer, nint?, WindowInfo>;

public class ExplorerWatcher : IHook
{
    private static bool _instanceRunning;
    private static Guid _shellBrowserGuid = typeof(IShellBrowser).GUID;

    private ShellWindows _shellWindows = null!;
    private ShellPathComparer _shellPathComparer = null!;
    private StaTaskScheduler _staTaskScheduler = null!;
    private nint _mainWindowHandle;
    private readonly ConcurrentDictionary<nint, byte> _processedHWnds = new();
    // Top-level HWNDs of windows ETU already tracks (value = number of tab objects), so the foreground hook never hides them
    private readonly ConcurrentDictionary<nint, int> _registeredHWnds = new();
    // Explorer windows that already had their SHOW event (only a first SHOW may be hidden)
    private readonly ConcurrentDictionary<nint, byte> _shownHWnds = new();
    private readonly DualKeyDictionary<InternetExplorer, nint?, WindowInfo> _windowEntryDict = [];
    private readonly List<WindowRecord> _closedWindows = new();
    private readonly object _windowEntryDictLock = new(), _closedWindowsLock = new(), _processLock = new();
    private readonly SemaphoreSlim _toOpenWindowsLock = new(1);
    private readonly ProcessWatcher _processWatcher;
    private int _mainExplorerProcessId;
    private Timer? _explorerCheckTimer;
    private bool _shellObjectsInitialized; // guarded by _processLock
    private bool _isDisposed; // guarded by _processLock

    private nint _eventObjectShowHookId;
    private WinEventDelegate? _eventObjectShowHookCallback;
    private nint _eventSystemForegroundHookId;
    private WinEventDelegate? _eventSystemForegroundHookCallback;
    private int _winEventHooksGeneration;
    private DShellWindowsEvents_WindowRegisteredEventHandler? _windowRegisteredHandler;

    private string _defaultLocation = null!;
    private bool _reuseTabs = true;
    private bool _isForcingTabs;
    public bool IsHookActive => _isForcingTabs;
    public event Action? OnShellInitialized;

    public ExplorerWatcher()
    {
        if (_instanceRunning)
            throw new InvalidOperationException("Only one instance of ExplorerWatcher is allowed at a time.");
        _instanceRunning = true;

        _processWatcher = new ProcessWatcher("explorer");
        _processWatcher.ProcessTerminated += OnExplorerProcessTerminated;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        StartExplorerProcessCheck();
    }

    public void StartHook()
    {
        if (_isForcingTabs) return;
        _isForcingTabs = true;
    }

    public void StopHook()
    {
        if (!_isForcingTabs) return;
        _isForcingTabs = false;
    }
    public void SetReuseTabs(bool reuseTabs) => _reuseTabs = reuseTabs;

    public void ClearClosedWindows()
    {
        lock (_closedWindowsLock)
            _closedWindows.Clear();
    }

    public IReadOnlyCollection<WindowRecord> GetWindows()
    {
        var result = new List<WindowRecord>();
        
        // Add open windows
        lock (_windowEntryDictLock)
            result.AddRange(
                _windowEntryDict.Keys.Select(ie => new WindowRecord(GetLocation(ie), new IntPtr(ie.HWND), GetSelectedItems(ie), ie.LocationName)));
        
        // Add closed windows in reverse order (last closed on top)
        lock (_closedWindowsLock)
            result.AddRange(_closedWindows.AsEnumerable().Reverse());
        
        return result.GroupBy(w => w.Location).Select(g => g.First()).ToList();
    }

    public async Task SwitchTo(string location, nint windowHandle = 0, string[]? selectedItems = null, bool asTab = true, bool duplicate = false)
    {
        var windowToOpen = new WindowRecord(location, windowHandle, selectedItems);
        if (!asTab)
        {
            await OpenNewWindowWithSelection(windowToOpen);
            return;
        }

        await OpenTabNavigateWithSelection(windowToOpen, windowHandle, duplicate, true);
    }
    
    public nint SearchForTab(string targetPath, nint destinationWindow = 0)
    {
        nint targetPidl = 0;
        try
        {
            targetPidl = _shellPathComparer.GetPidlFromPath(targetPath);
            if (targetPidl == 0) return 0;

            foreach (var (window, windowInfo, tabHandle) in _windowEntryDict)
            {
                // A recent tab in the destination cannot be the incoming single-tab window.
                if (!tabHandle.HasValue || tabHandle.Value == 0)
                    continue;
                if (!Helper.IsTimeUp(windowInfo.CreatedAt, 2_000) &&
                    (destinationWindow == 0 || WinApi.GetParent(tabHandle.Value) != destinationWindow))
                    continue;

                var comparePath = windowInfo.Location ?? GetLocation(window);

                if (_shellPathComparer.IsEquivalent(targetPath, comparePath, targetPidl))
                    return tabHandle.Value;
            }

            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (targetPidl != 0)
                Marshal.FreeCoTaskMem(targetPidl);
        }
    }
    public async Task SelectTabByHandle(nint windowHandle, nint tabHandle)
    {
        var tabs = Helper.GetAllExplorerTabs(windowHandle).ToArray();
        if (tabs.Length == 0) return;

        var activeTab = tabs[0];
        for (var i = 0; i < tabs.Length; i++)
        {
            if (activeTab == tabHandle) break;

            SelectTabByIndex(windowHandle, i);

            // ReSharper disable once AccessToModifiedClosure
            activeTab = await Helper.DoUntilConditionAsync(
                () => WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null),
                h => h != activeTab);
        }
    }
    public void SelectLastTab(nint windowHandle)
    {
        var count = Helper.GetAllExplorerTabs(windowHandle).Count();
        SelectTabByIndex(windowHandle, count - 1);
    }
    public void SelectTabByIndex(nint windowHandle, int index)
    {
        // Send 0xA221 magic command (CTRL + 1...n)
        WinApi.SendMessage(windowHandle, WinApi.WM_COMMAND, 0xA221, index + 1);
    }
    public async Task RequestToOpenNewTab(nint windowHandle, bool bringToFront = false, bool lockToOpenWindows = true)
    {
        if (bringToFront && windowHandle == 0)
            windowHandle = GetMainWindowHWnd(0);

        if (windowHandle == 0)
        {
            await OpenNewWindowWithSelection(new WindowRecord(string.Empty), lockToOpenWindows);
            return;
        }

        var tabHandle = WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
        if (tabHandle == 0) return;

        // Send 0xA21B magic command (CTRL + T)
        WinApi.PostMessage(tabHandle, WinApi.WM_COMMAND, 0xA21B, 0);

        if (bringToFront)
            WinApi.RestoreWindowToForeground(windowHandle);
    }
    public async Task Open(string? location, bool asTab, nint windowHandle, int delay = 0)
    {
        if (delay > 0)
            await Task.Delay(delay);

        var normalizedPath = Helper.NormalizeLocation(location ?? string.Empty);
        
        if (normalizedPath.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            System.IO.File.Exists(normalizedPath))
        {
            try
            {
                Helper.BypassWinForegroundRestrictions();
                Process.Start(new ProcessStartInfo(normalizedPath) { UseShellExecute = true });
                return;
            }
            catch
            {
                //
            }
        }
        
        if (!asTab)
        {
            await OpenNewWindowWithSelection(new WindowRecord(normalizedPath));
            return;
        }

        if (string.IsNullOrWhiteSpace(normalizedPath) && !_reuseTabs)
        {
            await RequestToOpenNewTab(windowHandle, bringToFront: true);
            return;
        }

        if (_windowEntryDict.Count > 0)
        {
            OpenNewTab(windowHandle, normalizedPath);
            return;
        }

        await OpenNewWindowWithSelection(new WindowRecord(normalizedPath));
    }
    public void OpenNewTab(nint windowHandle, string location)
    {
        _ = OpenTabNavigateWithSelection(new WindowRecord(location, windowHandle), windowHandle);
    }
    public async Task DuplicateActiveTab(nint windowHandle, bool asTab)
    {
        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        if (window == null) return;

        var location = _windowEntryDict[window].Value.Location ?? GetLocation(window);
        var selectedItems = GetSelectedItems(window);
        var windowRecord = new WindowRecord(location, windowHandle, selectedItems);

        if (!asTab)
        {
            await OpenNewWindowWithSelection(windowRecord);
            return;
        }

        await OpenTabNavigateWithSelection(windowRecord, windowHandle, isDuplicate: true);
    }
    public async Task ReopenClosedTab(bool asTab, nint windowHandle = 0)
    {
        WindowRecord? closedWindow;
        lock (_closedWindowsLock)
        {
            closedWindow = _closedWindows.LastOrDefault(w => w.Location != _defaultLocation);
            if (closedWindow == null) return;
            _closedWindows.Remove(closedWindow);
        }

        if (!asTab)
        {
            closedWindow.CreatedAt = Environment.TickCount;
            await OpenNewWindowWithSelection(closedWindow);
            return;
        }

        await OpenTabNavigateWithSelection(closedWindow, windowHandle);
    }
    public async Task DetachCurrentTab(nint windowHandle)
    {
        if (Helper.GetAllExplorerTabs(windowHandle).Take(2).Count() < 2)
            return;

        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        if (window == null) return;

        var location = _windowEntryDict[window].Value.Location ?? GetLocation(window);
        var selectedItems = GetSelectedItems(window);
        var windowRecord = new WindowRecord(location, windowHandle, selectedItems);

        // Send 0xA021 magic command (CTRL + W)
        WinApi.SendMessage(activeTabHandle, WinApi.WM_COMMAND, 0xA021, 1);

        await OpenNewWindowWithSelection(windowRecord);
    }
    public void SetTargetWindow(nint windowHandle)
    {
        if (Helper.IsFileExplorerWindow(windowHandle))
            _mainWindowHandle = windowHandle;
    }
    public void NavigateBackForward(nint windowHandle, bool isForward)
    {
        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        try
        {
            if (isForward) window?.GoForward();
            else window?.GoBack();
        }
        catch
        {
            // Will throw if there is no further history
        }
    }

    private void PreventWindowHiding(nint hWnd)
    {
        if (hWnd == 0) return;
        if (_processedHWnds.TryAdd(hWnd, 0))
        {
            // Schedule removal after a short delay
            _ = Task.Delay(7_000).ContinueWith(t => _processedHWnds.TryRemove(hWnd, out _), TaskScheduler.Default);
        }
    }
    private void OnWindowShown(nint hWinEventHook, uint eventType, nint hWnd, int idObject, int idChild, uint dwEventThread, uint dWmsEventTime)
    {
        if (idObject != 0 || idChild != 0) return;

        if (!WinApi.IsWindowHasClassName(hWnd, "CabinetWClass")) return;

        // Record every Explorer window's SHOW, only the first one can belong to a new window
        var isFirstShow = MarkWindowShown(hWnd);

        if (!_isForcingTabs) return;

        // Check if the hWnd was processed by OnShellWindowRegistered
        if (_processedHWnds.TryRemove(hWnd, out _)) return;

        // Never hide a window ETU already tracks (nothing would show it again)
        if (_registeredHWnds.ContainsKey(hWnd)) return;

        // Re-shown window (e.g. untracked Control Panel window): never hide it
        if (!isFirstShow) return;

        // Use real HWNDs, not COM dict count (stale COM entries can block all opens, #137)
        if (Helper.IsCtrlShiftDown() || !HasOtherExplorerWindows(hWnd)) return;
        HideWindowWithFailsafe(hWnd);
    }
    private bool MarkWindowShown(nint hWnd)
    {
        if (_shownHWnds.ContainsKey(hWnd)) return false;

        // Forget destroyed windows so a reused HWND counts as new
        foreach (var shown in _shownHWnds.Keys)
            if (!WinApi.IsWindow(shown)) _shownHWnds.TryRemove(shown, out _);

        return _shownHWnds.TryAdd(hWnd, 0);
    }
    private static void HideWindowWithFailsafe(nint hWnd)
    {
        Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);

        // Failsafe: a window hidden here that was never converted to a tab (destroyed) nor shown again
        // (cache removed) must not stay invisible. Show it the same way OnShellWindowRegistered does.
        _ = Task.Delay(5_000).ContinueWith(_ =>
        {
            if (!WinApi.IsWindow(hWnd) || !Helper.HiddenWindows.ContainsKey(hWnd)) return;

            Helper.ShowWindow(hWnd, removeCache: true);
            if (!SettingsManager.HaveThemeIssue)
                Helper.UpdateWindowLayered(hWnd, remove: true);
        }, TaskScheduler.Default);
    }
    // EVENT_SYSTEM_FOREGROUND fires for a new window before EVENT_OBJECT_SHOW, hide it early to avoid the flash.
    // OnWindowShown stays as the fallback.
    private void OnWindowForeground(nint hWinEventHook, uint eventType, nint hWnd, int idObject, int idChild, uint dwEventThread, uint dWmsEventTime)
    {
        if (!_isForcingTabs || idObject != 0 || idChild != 0) return;

        // Only brand-new windows: not visible yet, not processed by OnShellWindowRegistered, not already tracked
        if (WinApi.IsWindowVisible(hWnd)) return;
        if (_processedHWnds.ContainsKey(hWnd) || _registeredHWnds.ContainsKey(hWnd)) return;

        if (!WinApi.IsWindowHasClassName(hWnd, "CabinetWClass")) return;

        if (Helper.IsCtrlShiftDown() || !HasOtherExplorerWindows(hWnd)) return;
        HideWindowWithFailsafe(hWnd);
    }
    private void RegisterHWnd(nint hWnd)
    {
        if (hWnd == 0) return;
        lock (_registeredHWnds)
            _registeredHWnds[hWnd] = _registeredHWnds.TryGetValue(hWnd, out var count) ? count + 1 : 1;
    }
    private void UnregisterHWnd(nint hWnd)
    {
        if (hWnd == 0) return;
        lock (_registeredHWnds)
        {
            if (!_registeredHWnds.TryGetValue(hWnd, out var count)) return;
            if (count <= 1) _registeredHWnds.TryRemove(hWnd, out _);
            else _registeredHWnds[hWnd] = count - 1;
        }
    }
    private InternetExplorer? GetRecentlyCreatedWindow(out WindowInfo? windowInfo)
    {
        // When a new window is registered, it's typically the last in the collection
        var count = _shellWindows.Count;
        for (var i = count - 1; i >= 0; i--)
        {
            if (_shellWindows.Item(i) is not InternetExplorer window) continue;

            lock (_windowEntryDictLock)
            {
                if (_windowEntryDict.Keys.Contains(window)) continue;
                if (window.GetProperty("seenBefore") is not null) continue;
                window.PutProperty("seenBefore", true);

                windowInfo = new WindowInfo();
                _windowEntryDict.Add(window, windowInfo);

                if (_windowEntryDict.Count == 1)
                {
                    _mainWindowHandle = new IntPtr(window.HWND);

                    if (SettingsManager.RestorePreviousWindows && _closedWindows.Any(w => w.Restore))
                        _ = RestorePreviousWindows();
                }
                
                return window;
            }
        }

        windowInfo = null;
        return null;
    }
    private async void OnShellWindowRegistered(int __)
    {
        var showAgain = true;
        nint hWnd = 0;
        try
        {
            CleanupStaleWindows();

            var shouldOpenAsWindow = Helper.IsCtrlShiftDown();

            WindowInfo windowInfo = null!;
            var window = await Helper.DoUntilNotDefaultAsync(() => GetRecentlyCreatedWindow(out windowInfo!), 2_500, 70);
            if (window == null)
            {
                // OnWindowShown may have hidden the window before registration completed
                RestoreOrphanedHiddenWindows();
                return;
            }

            _ = GetTabHandle(window);

            hWnd = GetWindowHandle(window);
            if (hWnd == 0)
            {
                RemoveWindowAndUnhookEvents(window, windowInfo);
                RestoreOrphanedHiddenWindows();
                return;
            }
            
            if (shouldOpenAsWindow)
            {
                PreventWindowHiding(hWnd);
                HookWindowEvents(window, windowInfo);
                return;
            }
            
            var location = GetLocation(window);

            //Control Panel
            if (location.StartsWith("shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}"))
            {
                PreventWindowHiding(hWnd);
                RemoveWindowAndUnhookEvents(window, windowInfo);
                return;
            }

            // Prefer real Explorer HWNDs over COM dict count (avoids ghost entries after sleep/crash)
            var mainWindow = Helper.IsFileExplorerWindow(_mainWindowHandle) ? _mainWindowHandle : GetMainWindowHWnd(hWnd);
            var shouldReopenAsTab = (_isForcingTabs || _reuseTabs) &&
                                    HasOtherExplorerWindows(hWnd) &&
                                    hWnd != mainWindow &&
                                    Helper.IsFileExplorerWindow(mainWindow) &&
                                    Helper.GetAllExplorerTabs(hWnd).Take(2).Count() == 1;

            if (shouldReopenAsTab)
                Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);
            else
                PreventWindowHiding(hWnd);

            // Check if it is a detached tab
            var isRecentlyClosed = TryGetRecentlyClosedWindow(location, out var closedWindow);
            if (isRecentlyClosed)
                SelectItems(window, closedWindow!.SelectedItems);

            shouldReopenAsTab = shouldReopenAsTab && !isRecentlyClosed;

            if (shouldReopenAsTab)
            {
                showAgain = false;

                // Shell registration can precede Explorer's /select request.
                // Keep the source alive until selection has had time to arrive (#144).
                var selection = await CaptureInitialSelectionAsync(window);
                var converted = await OpenTabNavigateWithSelection(
                    new WindowRecord(location, hWnd, selection), mainWindow);

                if (converted)
                {
                    try { window.Quit(); } catch { /* already closing */ }
                    RemoveWindowAndUnhookEvents(window, windowInfo);
                    return;
                }

                // Conversion failed: keep the new window visible instead of losing it
                showAgain = true;
                PreventWindowHiding(hWnd);
                HookWindowEvents(window, windowInfo);
                return;
            }

            // OnQuit might fire after ShellWindowRegistered in case of reattached tab (and there were selected files)
            if (!isRecentlyClosed)
            {
                isRecentlyClosed = await Helper.DoUntilNotDefaultAsync(() => TryGetRecentlyClosedWindow(location, out closedWindow), 700, 50);
                if (isRecentlyClosed)
                    SelectItems(window, closedWindow!.SelectedItems);
            }

            HookWindowEvents(window, windowInfo);
        }
        catch {/**/}
        finally
        {
            if (showAgain && hWnd != 0)
            {
                await Helper.DoUntilNotDefaultAsync(() => Helper.ShowWindow(hWnd, removeCache: false), 1_500, 200);

                if (!SettingsManager.HaveThemeIssue)
                    Helper.UpdateWindowLayered(hWnd, remove: true);

                // OnWindowShown might fire after ShellWindowRegistered and hide it again, keep the cache, wait a bit, then remove it.
                _ = Task.Delay(3000).ContinueWith(t => Helper.HiddenWindows.TryRemove(hWnd, out _), TaskScheduler.Default);
            }
            else if (showAgain)
            {
                RestoreOrphanedHiddenWindows();
            }
        }
    }
    private void HookWindowEvents(InternetExplorer window, WindowInfo windowInfo)
    {
        nint registeredHWnd = 0;

        // Create strongly-typed handlers so we can remove them later
        windowInfo.OnQuitHandler = () =>
        {
            UnregisterHWnd(registeredHWnd);

            var location = windowInfo.Location ?? GetLocation(window);
            var locationName = windowInfo.Name ?? window.LocationName;
            var windowRecord = new WindowRecord(location, new IntPtr(window.HWND), name: locationName);
            lock (_closedWindowsLock) _closedWindows.Add(windowRecord);

            // Home, This PC, etc
            if (location == _defaultLocation)
            {
                RemoveWindowAndUnhookEvents(window, windowInfo);
                return;
            }

            windowRecord.SelectedItems = GetSelectedItems(window);
            RemoveWindowAndUnhookEvents(window, windowInfo);
        };

        if (SettingsManager.RestorePreviousWindows)
            windowInfo.OnNavigateHandler = (object _, ref object _) =>
            {
                windowInfo.Location = GetLocation(window);
                windowInfo.Name = window.LocationName;
            };

        try
        {
            // Subscribe
            window.OnQuit += windowInfo.OnQuitHandler;
            if (SettingsManager.RestorePreviousWindows)
            {
                windowInfo.Location = GetLocation(window);
                windowInfo.Name = window.LocationName;
                window.NavigateComplete2 += windowInfo.OnNavigateHandler;
            }

            // Make sure the window is still alive (User might have closed it immediately after opening it)
            registeredHWnd = new IntPtr(window.HWND);
            RegisterHWnd(registeredHWnd);
        }
        catch
        {
            lock (_windowEntryDictLock)
                _windowEntryDict.Remove(window);
        }
    }
    private void RemoveWindowAndUnhookEvents(InternetExplorer window, WindowInfo windowInfo, bool useLock = true)
    {
        // Unsubscribe
        if (windowInfo.OnQuitHandler != null) window.OnQuit -= windowInfo.OnQuitHandler;
        if (windowInfo.OnNavigateHandler != null) window.NavigateComplete2 -= windowInfo.OnNavigateHandler;

        // Remove from dictionary
        if (useLock)
        {
            lock (_windowEntryDictLock)
                _windowEntryDict.Remove(window);
        }
        else
            _windowEntryDict.Remove(window);

        // Finally, release the COM reference for this InternetExplorer instance
        Marshal.ReleaseComObject(window);
    }

    private async Task RestorePreviousWindows()
    {
        var result = await RunInStaThread(() => CustomMessageBox.Show(
            "Do you want to restore previously opened windows?",
            "Explorer Tab Utility",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question));

        foreach (var record in _closedWindows.Where(record => record.Restore))
        {
            record.Restore = false;
            
            if (result != MessageBoxResult.Yes) continue;
            
            _ = OpenTabNavigateWithSelection(record);
        }
    }
    private async Task OpenNewWindowWithSelection(WindowRecord windowToOpen, bool duplicate = true, bool lockToOpenWindows = true)
    {
        if (lockToOpenWindows)
            await _toOpenWindowsLock.WaitAsync();

        try
        {
            lock (_closedWindowsLock)
                _closedWindows.Add(windowToOpen);

            var hasSelection = windowToOpen.SelectedItems?.Length > 0;

            nint[]? currentWindows = null;
            if (hasSelection)
                currentWindows = Helper.GetAllExplorerWindows().ToArray();

            Helper.BypassWinForegroundRestrictions();

            var location = string.IsNullOrWhiteSpace(windowToOpen.Location) ? _defaultLocation : windowToOpen.Location;
            await RunInStaThread(() =>
            {
                Shell? shell = null;
                try
                {
                    shell = new Shell();
                    shell.ShellExecute(location, "", "", duplicate ? "opennewwindow" : "open");
                }
                finally
                {
                    if (shell != null)
                        Marshal.ReleaseComObject(shell);
                }
            });

            if (!hasSelection) return;

            var newWindowHandle = await Helper.ListenForNewExplorerWindowAsync(currentWindows ?? []);
            if (newWindowHandle == 0) return;

            var window = _windowEntryDict.Keys.FirstOrDefault(w => w.HWND == newWindowHandle);
            if (window == null) return;

            SelectItems(window, windowToOpen.SelectedItems);
        }
        finally
        {
            if (lockToOpenWindows)
                _toOpenWindowsLock.Release();
        }
    }
    private async Task<bool> OpenTabNavigateWithSelection(WindowRecord windowToOpen, nint windowHandle = 0, bool isDuplicate = false, bool forceTabReuse = false)
    {
        await _toOpenWindowsLock.WaitAsync();
        try
        {
            CleanupStaleWindows();

            if ((_reuseTabs || forceTabReuse) && !isDuplicate)
            {
                var destination = windowHandle != windowToOpen.Handle && Helper.IsFileExplorerWindow(windowHandle)
                    ? windowHandle : 0;
                var existingTab = SearchForTab(windowToOpen.Location, destination);
                if (existingTab != 0 && WinApi.IsWindow(existingTab))
                {
                    windowHandle = WinApi.GetParent(existingTab);
                    if (Helper.IsFileExplorerWindow(windowHandle))
                    {
                        await SelectTabByHandle(windowHandle, existingTab);

                        // Apply the incoming selection to the reused tab too (#144)
                        var existingWindow = GetWindowByTabHandle(existingTab);
                        if (existingWindow != null)
                            await RestoreSelectionAsync(existingWindow, windowToOpen);

                        WinApi.RestoreWindowToForeground(windowHandle);
                        return true;
                    }
                }
            }

            // Get the main window
            var mainWindowHWnd = Helper.IsFileExplorerWindow(windowHandle)
                ? windowHandle
                : GetMainWindowHWnd(windowToOpen.Handle);

            if (mainWindowHWnd == 0)
            {
                // No valid target: open as a separate window only when caller did not already create one
                if (!Helper.IsFileExplorerWindow(windowToOpen.Handle))
                {
                    await OpenNewWindowWithSelection(windowToOpen, lockToOpenWindows: false);
                    return true;
                }
                return false;
            }

            // Store the current tabs
            var currentTabs = Helper.GetAllExplorerTabs(mainWindowHWnd).ToArray();

            // Request to open a new tab
            await RequestToOpenNewTab(mainWindowHWnd, lockToOpenWindows: false);

            // Wait for the new tab
            var newTabHandle = await Helper.ListenForNewExplorerTabAsync(mainWindowHWnd, currentTabs, 2_000);
            if (newTabHandle == 0) return false;

            // Get the window object
            var window = await Helper.DoUntilNotDefaultAsync(() => GetWindowByTabHandle(newTabHandle), 2_000, 50);
            if (window == null) return false;

            DWebBrowserEvents2_NavigateComplete2EventHandler navigateHandler = null!;
            var completed = await NavigationCompletion.WaitAsync(
                signal =>
                {
                    navigateHandler = (object _, ref object _) => signal();
                    window.NavigateComplete2 += navigateHandler;
                },
                _ =>
                {
                    try { window.NavigateComplete2 -= navigateHandler; }
                    catch (COMException) { /* The tab may have closed. */ }
                    catch (InvalidComObjectException) { /* Already released on close. */ }
                },
                async () =>
                {
                    try { await Navigate(window, windowToOpen.Location); }
                    finally { WinApi.RestoreWindowToForeground(mainWindowHWnd); }
                });

            // Selection must happen outside Explorer's navigation callback.
            // Bounded retries + location check (#144)
            if (completed)
                await RestoreSelectionAsync(window, windowToOpen);

            // Only report success when the tab really navigated, so callers keep the new window otherwise (#137)
            return completed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Tab navigation failed: {ex}");
            return false;
        }
        finally
        {
            _toOpenWindowsLock.Release();
        }
    }
    private bool TryGetRecentlyClosedWindow(string location, out WindowRecord? closedWindow, int maxAge = 2_000)
    {
        nint targetPidl = 0;
        try
        {
            targetPidl = _shellPathComparer.GetPidlFromPath(location);
            lock (_closedWindowsLock)
            {
                for (var i = _closedWindows.Count - 1; i >= 0; i--)
                {
                    var record = _closedWindows[i];
                    if (Environment.TickCount - record.CreatedAt > maxAge) break;
                    if (!_shellPathComparer.IsEquivalent(location, record.Location, targetPidl)) continue;
                    _closedWindows.RemoveAt(i);
                    closedWindow = record;
                    return true;
                }
            }
            closedWindow = null;
            return false;
        }
        finally
        {
            if (targetPidl != 0)
                Marshal.FreeCoTaskMem(targetPidl);
        }
    }
    private nint GetMainWindowHWnd(nint otherThan)
    {
        if (Helper.IsFileExplorerWindow(_mainWindowHandle) && _mainWindowHandle != otherThan)
            return _mainWindowHandle;

        var allWindows = WinApi.FindAllWindowsEx("CabinetWClass");

        // Get another handle other than the newly created one. (In case if it is still alive.)
        _mainWindowHandle = allWindows
            .Where(h => h != otherThan && WinApi.IsWindow(h))
            .Reverse() // To get the last one in the z-index (the oldest)
            .OrderByDescending(h => WinApi.FindAllWindowsEx("ShellTabWindowClass", h).Count()) // The one with the most tabs first
            .FirstOrDefault();

        if (_mainWindowHandle != 0) return _mainWindowHandle;

        return Helper.IsFileExplorerWindow(otherThan) ? otherThan : 0;
    }

    private static bool HasOtherExplorerWindows(nint exceptHwnd)
    {
        return Helper.GetAllExplorerWindows().Any(h => h != exceptHwnd && WinApi.IsWindow(h));
    }

    private static nint GetWindowHandle(InternetExplorer window)
    {
        try
        {
            var hWnd = new IntPtr(window.HWND);
            return WinApi.IsWindow(hWnd) ? hWnd : 0;
        }
        catch
        {
            return 0;
        }
    }

    private void CleanupStaleWindows()
    {
        lock (_windowEntryDictLock)
        {
            if (_windowEntryDict.Count == 0)
            {
                if (!Helper.IsFileExplorerWindow(_mainWindowHandle))
                    _mainWindowHandle = 0;
                return;
            }

            for (var i = _windowEntryDict.Count - 1; i >= 0; i--)
            {
                var (window, info) = _windowEntryDict.ElementAt<WindowEntry>(i);
                if (GetWindowHandle(window) != 0) continue;

                try
                {
                    if (info.OnQuitHandler != null) window.OnQuit -= info.OnQuitHandler;
                    if (info.OnNavigateHandler != null) window.NavigateComplete2 -= info.OnNavigateHandler;
                }
                catch { /* COM proxy may already be dead */ }

                _windowEntryDict.Remove(window);

                try { Marshal.ReleaseComObject(window); }
                catch { /* ignored */ }
            }

            if (!Helper.IsFileExplorerWindow(_mainWindowHandle))
                _mainWindowHandle = 0;
        }
    }

    private static void RestoreOrphanedHiddenWindows()
    {
        foreach (var hWnd in Helper.HiddenWindows.Keys.ToArray())
        {
            if (!WinApi.IsWindow(hWnd))
            {
                Helper.HiddenWindows.TryRemove(hWnd, out _);
                continue;
            }

            Helper.ShowWindow(hWnd, removeCache: true);
            if (!SettingsManager.HaveThemeIssue)
                Helper.UpdateWindowLayered(hWnd, remove: true);
        }
    }
    private Task<nint> GetTabHandle(InternetExplorer window)
    {
        if (_windowEntryDict.TryGetValue(window, out WindowEntry entry) && entry.OptionalKey is { } handle and > 0)
            return Task.FromResult(handle);

        // Schedule the operation on STA
        return RunInStaThread(() =>
        {
            // ReSharper disable once SuspiciousTypeConversion.Global
            if (window is not Interop.IServiceProvider sp) return 0;

            sp.QueryService(ref _shellBrowserGuid, ref _shellBrowserGuid, out var shellBrowser);
            if (shellBrowser == null) return 0;

            try
            {
                shellBrowser.GetWindow(out var hWnd);

                if (hWnd != 0)
                    _windowEntryDict.UpdateOptionalKey(window, hWnd);

                return hWnd;
            }
            finally
            {
                Marshal.ReleaseComObject(shellBrowser);
            }
        });
    }
    private static nint GetActiveTabHandle(nint windowHandle)
    {
        // Active tab always at the top of the z-index
        return WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
    }
    private InternetExplorer? GetWindowByTabHandle(nint tabHandle)
    {
        if (tabHandle == 0) return null;
        return _windowEntryDict.TryGetValue(tabHandle, out InternetExplorer? foundWindow) ? foundWindow : null;
    }
    private static string[]? GetSelectedItems(InternetExplorer window)
    {
        var selectedItems = (window.Document as ShellFolderView)!.SelectedItems();
        var count = selectedItems.Count;
        if (count == 0) return null;

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            // Display names can omit extensions or be localized (.lnk, folders).
            result[i] = selectedItems.Item(i).Path;
        }

        return result;
    }
    private static void SelectItems(InternetExplorer window, string[]? names)
    {
        if (names == null || names.Length == 0) return;

        if (window.Document is not ShellFolderView document) return;

        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            object item = document.Folder.ParseName(System.IO.Path.GetFileName(name))
                          ?? document.Folder.ParseName(name);
            if (item == null) continue;
            // First item: select, clear old selection, scroll into view and focus.
            document.SelectItem(ref item, i == 0 ? 29 : 1);
        }
    }
    private static async Task<string[]?> CaptureInitialSelectionAsync(InternetExplorer window)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            try
            {
                var items = GetSelectedItems(window);
                if (items?.Length > 0) return items;
            }
            catch (COMException) { }
            await Task.Delay(50);
        } while (timer.ElapsedMilliseconds < 800);
        return null;
    }
    private static async Task RestoreSelectionAsync(InternetExplorer window, WindowRecord record)
    {
        if (record.SelectedItems == null || record.SelectedItems.Length == 0) return;
        var timer = Stopwatch.StartNew();
        do
        {
            try
            {
                // Never apply an old request to a folder the user navigated to.
                if (!string.Equals(GetLocation(window), record.Location, StringComparison.OrdinalIgnoreCase))
                    return;
                SelectItems(window, record.SelectedItems);
                var actual = GetSelectedItems(window);
                if (actual != null && record.SelectedItems.All(expected =>
                    actual.Any(value => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase))))
                    return;
            }
            catch (COMException) { }
            await Task.Delay(75);
        } while (timer.ElapsedMilliseconds < 1500);
    }
    private static string GetLocation(InternetExplorer window)
    {
        var path = window.LocationURL;
        if (!string.IsNullOrWhiteSpace(path)) return Helper.NormalizeLocation(path);

        // Recycle Bin, This PC, etc
        path = ((window.Document as ShellFolderView)!.Folder as Folder2)!.Self.Path;
        return Helper.NormalizeLocation(path);
    }
    private async Task Navigate(InternetExplorer window, string path)
    {
        if (!path.Contains("#") && !path.Contains("%23"))
        {
            window.Navigate2(path);
            return;
        }

        var folder = await RunInStaThread(() =>
        {
            Shell? shell = null;
            Folder? folder;
            try
            {
                shell = new Shell();
                folder = shell.NameSpace(path);
            }
            finally
            {
                if (shell != null)
                    Marshal.ReleaseComObject(shell);
            }
            return folder;
        });

        try
        {
            window.Navigate2(folder);
        }
        finally
        {
            if (folder != null)
                Marshal.ReleaseComObject(folder);
        }
    }
    private Task RunInStaThread(Action action, TaskCreationOptions tco = default, CancellationToken ct = default)
    {
        return Task.Factory.StartNew(action, ct, tco, _staTaskScheduler);
    }
    private Task<T?> RunInStaThread<T>(Func<T?> action, TaskCreationOptions tco = default, CancellationToken ct = default)
    {
        return Task.Factory.StartNew(action, ct, tco, _staTaskScheduler);
    }
    
    private void StartExplorerProcessCheck() => _explorerCheckTimer = new Timer(CheckForMainExplorer, null, 0, 1000);
    private void CheckForMainExplorer(object? state)
    {
        var process = Helper.GetMainExplorerProcess();
        if (process == null) return;

        lock (_processLock)
        {
            _explorerCheckTimer?.Dispose();
            _explorerCheckTimer = null;

            if (_isDisposed || _mainExplorerProcessId != 0) return;
            
            _mainExplorerProcessId = process.Id;
            InitializeShellObjects();
            OnShellInitialized?.Invoke();
        }
    }
    private void OnExplorerProcessTerminated(object? s, ProcessEventArgs e)
    {
        // Main explorer.exe process (_shellWindows must be restarted)
        lock (_processLock)
        {
            if (_isDisposed) return;
            if (e.ProcessId == _mainExplorerProcessId)
            {
                _mainExplorerProcessId = 0;
                DisposeShellObjects();
                StartExplorerProcessCheck();
                return;
            }
        }
        
        // Other explorer.exe processes
        lock (_windowEntryDictLock)
        {
            if (_windowEntryDict.Count == 0) return;
            var crashCount = 0;
            for (var i = _windowEntryDict.Count - 1; i >= 0; i--)
            {
                var (window, info) = _windowEntryDict.ElementAt<WindowEntry>(i);
                if (GetWindowHandle(window) != 0) continue;

                if (info.OnNavigateHandler != null && !string.IsNullOrEmpty(info.Location))
                {
                    crashCount++;
                    lock (_closedWindowsLock)
                        _closedWindows.Add(new WindowRecord(info.Location!, name: info.Name!));
                }

                RemoveWindowAndUnhookEvents(window, info, useLock: false);
            }
            if (!Helper.IsFileExplorerWindow(_mainWindowHandle))
                _mainWindowHandle = 0;
            if (!SettingsManager.RestorePreviousWindows || _windowEntryDict.Count > 0) return;
            lock (_closedWindowsLock)
            {
                for (var i = 1; i <= crashCount; i++)
                    _closedWindows[_closedWindows.Count - i].Restore = true;
            }
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;

        // After sleep/hibernate COM proxies are often stale while explorer.exe still runs
        _ = Task.Delay(1_500).ContinueWith(_ =>
        {
            try { ReinitializeShellObjects(); }
            catch { /* explorer may still be resuming */ }
        }, TaskScheduler.Default);
    }

    private void ReinitializeShellObjects()
    {
        lock (_processLock)
        {
            if (_isDisposed) return;
            try
            {
                if (_mainExplorerProcessId != 0)
                    DisposeShellObjects(persist: false);
                else
                    return;

                var process = Helper.GetMainExplorerProcess();
                if (process == null)
                {
                    _mainExplorerProcessId = 0;
                    StartExplorerProcessCheck();
                    return;
                }

                _mainExplorerProcessId = process.Id;
                InitializeShellObjects(loadClosedHistory: false);
                OnShellInitialized?.Invoke();
            }
            catch
            {
                _mainExplorerProcessId = 0;
                StartExplorerProcessCheck();
            }
        }
    }

    private void InitializeShellObjects(bool loadClosedHistory = true)
    {
        _shellPathComparer = new ShellPathComparer();
        _staTaskScheduler = new StaTaskScheduler();
        _shellWindows = new ShellWindows();
        _shellObjectsInitialized = true;
        _mainWindowHandle = 0;

        _defaultLocation = Helper.GetDefaultExplorerLocation(_shellPathComparer);
        
        if (loadClosedHistory && SettingsManager.ClosedWindows != null)
        {
            lock (_closedWindowsLock)
            {
                if (_closedWindows.Count == 0)
                    _closedWindows.AddRange(SettingsManager.ClosedWindows);
            }
        }

        // Hook the global "WindowRegistered" event
        _windowRegisteredHandler = OnShellWindowRegistered;
        _shellWindows.WindowRegistered += _windowRegisteredHandler;

        // Hook the global "OBJECT_SHOW" and "SYSTEM_FOREGROUND" events (on the UI thread, it pumps messages)
        InstallWinEventHooks();

        // Hook the event handlers for already-open windows
        var hasOpen = false;
        var count = _shellWindows.Count;
        for (var i = 0; i < count; i++)
        {
            if (_shellWindows.Item(i) is not InternetExplorer window)
                continue;

            var hWnd = GetWindowHandle(window);
            if (hWnd == 0) continue;

            hasOpen = true;

            var windowInfo = new WindowInfo();
            _windowEntryDict.Add(window, windowInfo);
            window.PutProperty("seenBefore", true);

            if (_mainWindowHandle == 0)
                _mainWindowHandle = hWnd;

            _ = GetTabHandle(window);
            HookWindowEvents(window, windowInfo);
        }

        RestoreOrphanedHiddenWindows();

        if (!hasOpen) return;
        lock (_closedWindowsLock)
            foreach (var window in _closedWindows) window.Restore = false;
    }
    // Out-of-context WinEvent callbacks are delivered only to a thread that pumps messages,
    // so the hooks live on the WPF UI thread (InitializeShellObjects runs on a thread-pool timer thread).
    // All hook fields are touched only on the UI thread. The generation makes a queued call a no-op
    // once a later install/uninstall was requested, so an old unhook cannot remove newer hooks.
    private void InstallWinEventHooks()
    {
        var generation = Interlocked.Increment(ref _winEventHooksGeneration);
        RunOnUiThread(() =>
        {
            if (generation != Volatile.Read(ref _winEventHooksGeneration)) return;

            // Never double-install
            UnhookWinEventsOnUiThread();

            _eventObjectShowHookCallback = OnWindowShown;
            _eventObjectShowHookId = WinApi.SetWinEventHook(WinApi.EVENT_OBJECT_SHOW, WinApi.EVENT_OBJECT_SHOW, 0, _eventObjectShowHookCallback, 0, 0, 0);

            // Fires before OBJECT_SHOW for new windows
            _eventSystemForegroundHookCallback = OnWindowForeground;
            _eventSystemForegroundHookId = WinApi.SetWinEventHook(WinApi.EVENT_SYSTEM_FOREGROUND, WinApi.EVENT_SYSTEM_FOREGROUND, 0, _eventSystemForegroundHookCallback, 0, 0, 0);
        });
    }
    private void UninstallWinEventHooks()
    {
        var generation = Interlocked.Increment(ref _winEventHooksGeneration);
        RunOnUiThread(() =>
        {
            if (generation != Volatile.Read(ref _winEventHooksGeneration)) return;
            UnhookWinEventsOnUiThread();
        });
    }
    private void UnhookWinEventsOnUiThread()
    {
        if (_eventObjectShowHookCallback != null)
        {
            WinApi.UnhookWinEvent(_eventObjectShowHookId);
            _eventObjectShowHookId = 0;
            _eventObjectShowHookCallback = null;
        }
        if (_eventSystemForegroundHookCallback != null)
        {
            WinApi.UnhookWinEvent(_eventSystemForegroundHookId);
            _eventSystemForegroundHookId = 0;
            _eventSystemForegroundHookCallback = null;
        }
    }
    private static void RunOnUiThread(Action action)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

            if (dispatcher.CheckAccess())
                action();
            else
                dispatcher.BeginInvoke(action);
        }
        catch {/* Dispatcher gone (shutting down), the hooks die with the process */}
    }
    /// <summary>
    /// Releases all shell/COM objects created by <see cref="InitializeShellObjects"/>.
    /// Safe to call multiple times: during Windows shutdown this is reached from
    /// SessionEnding, Application.Exit and the explorer.exe termination watcher,
    /// often concurrently (see issues #82 / #141).
    /// </summary>
    /// <param name="persist">False when re-initializing after sleep/hibernate (#137): keep the closed-window history.</param>
    private void DisposeShellObjects(bool persist = true)
    {
        lock (_processLock)
        {
            if (!_shellObjectsInitialized) return;
            _shellObjectsInitialized = false;

            if (persist)
                TryRun(PersistWindows);

            // Unhook global event (COM may be dead after sleep / explorer crash)
            if (_windowRegisteredHandler != null)
            {
                var handler = _windowRegisteredHandler;
                _windowRegisteredHandler = null;
                TryRun(() => _shellWindows.WindowRegistered -= handler);
            }
            // WinEvent hooks live on the UI thread (#147)
            UninstallWinEventHooks();

            // Unsubscribe from each InternetExplorer instance's events
            lock (_windowEntryDictLock)
            {
                foreach (var (window, windowInfo) in _windowEntryDict)
                {
                    // Explorer may already be gone (shutdown / crash / sleep) -> COM calls can throw
                    if (windowInfo.OnQuitHandler != null) TryRun(() => window.OnQuit -= windowInfo.OnQuitHandler);
                    if (windowInfo.OnNavigateHandler != null) TryRun(() => window.NavigateComplete2 -= windowInfo.OnNavigateHandler);

                    // Release the COM object
                    TryRun(() => Marshal.ReleaseComObject(window));
                }
                _windowEntryDict.Clear();
                _registeredHWnds.Clear();
                _shownHWnds.Clear();
            }
            _mainWindowHandle = 0;
            _processedHWnds.Clear();

            // Release the ShellWindows COM object
            TryRun(() => Marshal.ReleaseComObject(_shellWindows));

            TryRun(_shellPathComparer.Dispose);
            TryRun(_staTaskScheduler.Dispose);
        }
    }

    private static void TryRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ExplorerWatcher] Cleanup error: {ex}");
        }
    }

    private void PersistWindows()
    {
        var store = new List<WindowRecord>();
        lock (_closedWindowsLock)
        {
            if (SettingsManager.SaveClosedHistory) store.AddRange(_closedWindows);
            _closedWindows.Clear();
        }

        // Save currently open windows (explorer crash / system restart, logoff / AppExit)
        if (SettingsManager.RestorePreviousWindows)
            lock (_windowEntryDictLock)
            {
                store.AddRange(_windowEntryDict.Values
                    .Where(w => w.OnNavigateHandler != null)
                    .Select(w => new WindowRecord(w.Location!, name: w.Name!, restore: true)));
            }
        
        // DistinctBy location
        var distinctItems = store
            .GroupBy(w => w.Location)
            .Select(g => g.Last())
            .ToArray();
        
        // TakeLast 100
        SettingsManager.ClosedWindows = distinctItems.Skip(Math.Max(0, distinctItems.Length - 100)).ToArray();
    }

    public void Dispose()
    {
        lock (_processLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;

            // Stop everything that could re-initialize or re-dispose the shell objects
            _explorerCheckTimer?.Dispose();
            _explorerCheckTimer = null;
            _mainExplorerProcessId = 0;
        }

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _processWatcher.ProcessTerminated -= OnExplorerProcessTerminated;
        TryRun(_processWatcher.Dispose);

        DisposeShellObjects();
        _instanceRunning = false;
        GC.SuppressFinalize(this);
    }
}
