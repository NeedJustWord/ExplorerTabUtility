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
    private const int SnapshotIntervalMs = 5_000;
    private const int SameWindowCloseGapMs = 2_500;
    private const int CloseSettleMs = 800;
    private static bool _instanceRunning;
    private static Guid _shellBrowserGuid = typeof(IShellBrowser).GUID;

    private ShellWindows _shellWindows = null!;
    private ShellPathComparer _shellPathComparer = null!;
    private StaTaskScheduler _staTaskScheduler = null!;
    private nint _mainWindowHandle;
    // New windows waiting to become a tab. They will be closed, so never reuse their tab nor open tabs in them.
    private readonly ConcurrentDictionary<nint, byte> _convertingWindows = new();
    private readonly List<nint> _targetWindows = []; // Chosen with SetTargetWindow, latest first. Also its lock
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
    private readonly Timer _snapshotTimer;
    private string? _lastSnapshot;
    private WindowRecord? _lastClosedTab; // not yet checked whether it belonged to the last window
    private int _restorePromptActive;
    private volatile bool _isOpeningTabSet;
    private Task<bool>? _restoreTask; // Restore that was started because the first window opened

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
        _snapshotTimer = new Timer(SaveSnapshot, null, SnapshotIntervalMs, SnapshotIntervalMs);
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
            result.AddRange(_closedWindows.Where(w => !w.IsTransient).Reverse());
        
        return result.GroupBy(w => w.Location).Select(g => g.First()).ToList();
    }

    /// <summary>Locations of all open tabs except Explorer's start page, each once, as readable paths.</summary>
    public IReadOnlyList<string> GetOpenLocations()
    {
        lock (_windowEntryDictLock)
            return _windowEntryDict.Values
                .Where(w => !string.IsNullOrWhiteSpace(w.Location) && w.Location != _defaultLocation)
                .Select(w => Helper.ToDisplayPath(w.Location!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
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
    
    public nint SearchForTab(string targetPath, nint destinationWindow = 0, bool anyDesktop = true)
    {
        nint targetPidl = 0;
        try
        {
            targetPidl = _shellPathComparer.GetPidlFromPath(targetPath);
            if (targetPidl == 0) return 0;

            WindowEntry[] entries;
            lock (_windowEntryDictLock)
                entries = ((IEnumerable<WindowEntry>)_windowEntryDict).ToArray();

            foreach (var (window, windowInfo, tabHandle) in entries)
            {
                // A recent tab in the destination cannot be the incoming single-tab window.
                if (!tabHandle.HasValue || tabHandle.Value == 0)
                    continue;
                if (!Helper.IsTimeUp(windowInfo.CreatedAt, 2_000) &&
                    (destinationWindow == 0 || WinApi.GetParent(tabHandle.Value) != destinationWindow))
                    continue;
                if (_convertingWindows.ContainsKey(WinApi.GetParent(tabHandle.Value)))
                    continue;
                if (!anyDesktop && !IsUsableOnThisDesktop(WinApi.GetParent(tabHandle.Value)))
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

        // Don't add a tab to a window that is just closing
        await WaitForClosingWindow();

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
    /// <summary>
    /// Reopens the last closed tab. If a whole window was closed last, all of its tabs are reopened.
    /// </summary>
    public async Task ReopenClosedTab(bool asTab, nint windowHandle = 0)
    {
        await WaitForClosingWindow();

        List<WindowRecord> toReopen;
        lock (_closedWindowsLock)
        {
            AssignWindowGroups();

            var last = _closedWindows.LastOrDefault(IsReopenable);
            if (last == null) return;

            toReopen = last.GroupId == null
                ? [last]
                : _closedWindows.Where(w => w.GroupId == last.GroupId && IsReopenable(w)).ToList();

            foreach (var record in toReopen)
            {
                record.Restore = false;
                _closedWindows.Remove(record);
            }
        }

        // The user is already reopening it, don't additionally ask to restore it
        Interlocked.Exchange(ref _lastClosedTab, null);

        if (!asTab && toReopen.Count == 1)
        {
            await OpenNewWindowWithSelection(toReopen[0]);
            return;
        }

        await ReopenRecords(toReopen, windowHandle, inNewWindow: !asTab);
    }
    /// <summary>
    /// The tabs of a closing window report one by one while the window itself still looks alive.
    /// Wait until no more tabs report and, if the whole window is closing, until it is gone.
    /// </summary>
    private async Task WaitForClosingWindow()
    {
        await Helper.DoUntilConditionAsync(() =>
        {
            var last = _lastClosedTab;
            if (last == null || last.Handle == 0) return true;
            if (IsWithin(last.CreatedAt, Environment.TickCount, CloseSettleMs)) return false;

            if (WinApi.IsWindow(last.Handle) && WinApi.IsWindowVisible(last.Handle)) return true; // Only a tab was closed

            CleanupStaleWindows();
            lock (_windowEntryDictLock)
                return !WinApi.IsWindow(last.Handle) && _windowEntryDict.Values.All(w => w.Handle != last.Handle);
        }, done => done, 5_000, 50);
    }
    private bool IsReopenable(WindowRecord record)
    {
        return !record.IsTransient && !string.IsNullOrWhiteSpace(record.Location) && record.Location != _defaultLocation;
    }
    /// <summary>
    /// Opens the records one after another in the same window. Records that could not be opened go back to the history.
    /// </summary>
    /// <returns>The window that received the tabs.</returns>
    private async Task<nint> ReopenRecords(List<WindowRecord> records, nint windowHandle, bool inNewWindow = false, bool rememberFailed = true)
    {
        var ownWindow = inNewWindow; // All of them belong into the new window, even if open elsewhere
        var failed = new List<WindowRecord>();
        var target = !inNewWindow && Helper.IsFileExplorerWindow(windowHandle) ? windowHandle : 0;

        foreach (var record in records)
        {
            // The old window is gone and its handle may have been reused
            record.Handle = 0;
            try
            {
                if (target != 0 && !Helper.IsFileExplorerWindow(target)) target = 0;
                if (target == 0 && !inNewWindow) target = GetMainWindowHWnd(0);

                if (target == 0)
                {
                    // No window to add tabs to: the first record opens one, the others follow as tabs
                    var currentWindows = Helper.GetAllExplorerWindows().ToArray();
                    await OpenNewWindowWithSelection(record);
                    target = await WaitForTrackedWindow(currentWindows);
                    if (target == 0) target = Helper.GetAllExplorerWindows().Except(currentWindows).FirstOrDefault();
                    if (target == 0) failed.Add(record);
                    inNewWindow = false;
                    continue;
                }

                // Explorer is sometimes slow to create a tab right after its process started
                if (!await OpenTabNavigateWithSelection(record, target, isDuplicate: ownWindow) &&
                    !await OpenTabNavigateWithSelection(record, target, isDuplicate: ownWindow))
                    failed.Add(record);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Reopen failed for '{record.Location}': {ex}");
                failed.Add(record);
            }
        }

        if (rememberFailed && failed.Count > 0)
            lock (_closedWindowsLock)
                _closedWindows.AddRange(failed);

        return target;
    }
    private Task<nint> WaitForTrackedWindow(nint[] currentWindows)
    {
        return Helper.DoUntilNotDefaultAsync(() =>
        {
            var candidates = Helper.GetAllExplorerWindows().Except(currentWindows).ToArray();
            return candidates.FirstOrDefault(h => GetWindowByTabHandle(GetActiveTabHandle(h)) != null);
        }, 8_000, 50);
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
        if (!Helper.IsFileExplorerWindow(windowHandle)) return;

        _mainWindowHandle = windowHandle;
        lock (_targetWindows)
        {
            // With a separate window per desktop, every desktop keeps its own target
            _targetWindows.RemoveAll(h => h == windowHandle || !Helper.IsFileExplorerWindow(h));
            _targetWindows.Insert(0, windowHandle);
        }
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
    private void HideWindowWithFailsafe(nint hWnd)
    {
        Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);

        // Failsafe: a window hidden here that was never converted to a tab (destroyed) nor shown again
        // (cache removed) must not stay invisible. Show it the same way OnShellWindowRegistered does.
        _ = ShowIfForgotten();
        return;

        async Task ShowIfForgotten()
        {
            // Still waiting for its turn when many folders are opened at once
            do await Task.Delay(5_000);
            while (_convertingWindows.ContainsKey(hWnd));

            if (!WinApi.IsWindow(hWnd) || !Helper.HiddenWindows.ContainsKey(hWnd)) return;

            Helper.ShowWindow(hWnd, removeCache: true);
            if (!SettingsManager.HaveThemeIssue)
                Helper.UpdateWindowLayered(hWnd, remove: true);
        }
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
                    _restoreTask = null;

                    if (SettingsManager.RestorePreviousWindows)
                    {
                        MarkLastClosedWindowForRestore();
                        _restoreTask = RestorePreviousWindows();
                    }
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

            _ = ResolveTabHandle(window);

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
            var mainWindow = !SettingsManager.SeparateWindowPerDesktop && Helper.IsFileExplorerWindow(_mainWindowHandle)
                ? _mainWindowHandle
                : GetMainWindowHWnd(hWnd);
            var shouldReopenAsTab = (_isForcingTabs || _reuseTabs) &&
                                    HasOtherExplorerWindows(hWnd) &&
                                    hWnd != mainWindow &&
                                    Helper.IsFileExplorerWindow(mainWindow) &&
                                    Helper.GetAllExplorerTabs(hWnd).Take(2).Count() == 1;

            if (shouldReopenAsTab)
                _convertingWindows.TryAdd(hWnd, 0);

            if (shouldReopenAsTab)
                Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);
            else
                PreventWindowHiding(hWnd);

            OpenStartTabsIfFirst(hWnd, location);

            // Check if it is a detached tab
            var isRecentlyClosed = TryGetRecentlyClosedWindow(location, out var closedWindow);
            if (isRecentlyClosed)
                SelectItems(window, closedWindow!.SelectedItems);

            shouldReopenAsTab = shouldReopenAsTab && !isRecentlyClosed;

            if (shouldReopenAsTab)
            {
                showAgain = false;

                // Never add a tab to a window that is just being closed, Explorer may crash
                if (_lastClosedTab?.Handle == mainWindow) await WaitForClosingWindow();

                // Shell registration can precede Explorer's /select request.
                // Keep the source alive until selection has had time to arrive (#144).
                var selection = await CaptureInitialSelectionAsync(window);
                var converted = await OpenTabNavigateWithSelection(
                    new WindowRecord(location, hWnd, selection), mainWindow);

                // Explorer may have opened another folder as a tab in this window meanwhile, then it has to stay
                if (converted && Helper.GetAllExplorerTabs(hWnd).Take(2).Count() < 2)
                {
                    try { window.Quit(); } catch { /* already closing */ }
                    RemoveWindowAndUnhookEvents(window, windowInfo);
                    return;
                }

                // Conversion failed: keep the new window visible instead of losing it
                showAgain = true;
                _convertingWindows.TryRemove(hWnd, out _);
                PreventWindowHiding(hWnd);
                HookWindowEvents(window, windowInfo);

                // The previous window was still closing, so this is the first one after all
                OpenStartTabsIfFirst(hWnd, location);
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
            _convertingWindows.TryRemove(hWnd, out _);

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

            // Explorer (or its separate folder process) may already be shutting down here, so rely on
            // the cached values first: a failing COM call must not make us forget the tab.
            var record = RecordClosedTab(windowInfo, window);
            try
            {
                if (record != null && record.Location != _defaultLocation)
                    record.SelectedItems = GetSelectedItems(window);
            }
            catch { /* selection is optional */ }

            try { RemoveWindowAndUnhookEvents(window, windowInfo); }
            catch
            {
                lock (_windowEntryDictLock)
                    _windowEntryDict.Remove(window);
            }
        };

        // Always track the location: the history needs it when the tab is closed
        windowInfo.OnNavigateHandler = (object _, ref object _) => RefreshLocation(window, windowInfo);

        try
        {
            // Subscribe
            window.OnQuit += windowInfo.OnQuitHandler;
            window.NavigateComplete2 += windowInfo.OnNavigateHandler;
            windowInfo.Location = GetLocation(window);
            windowInfo.Name = window.LocationName;

            // Make sure the window is still alive (User might have closed it immediately after opening it)
            registeredHWnd = new IntPtr(window.HWND);
            windowInfo.Handle = registeredHWnd;

            // A navigation that was running while we subscribed can leave the previous location behind
            _ = Task.Delay(1_000).ContinueWith(_ => RefreshLocation(window, windowInfo), TaskScheduler.Default);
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

    private static void RefreshLocation(InternetExplorer window, WindowInfo windowInfo)
    {
        try
        {
            var location = GetLocation(window);
            if (string.IsNullOrEmpty(location)) return;
            windowInfo.Location = location;
            windowInfo.Name = window.LocationName;
        }
        catch { /* tab is closing, keep the last known location */ }
    }

    /// <summary>Adds a closed tab to the history exactly once, using the cached location if COM is already gone.</summary>
    private WindowRecord? RecordClosedTab(WindowInfo info, InternetExplorer? window = null)
    {
        var location = info.Location;
        var name = info.Name;
        if (window != null && string.IsNullOrEmpty(location))
        {
            try
            {
                location = GetLocation(window);
                name = window.LocationName;
            }
            catch { /* nothing known about this tab */ }
        }
        if (string.IsNullOrEmpty(location)) return null;
        if (Interlocked.Exchange(ref info.ClosedRecorded, 1) != 0) return null;

        var record = new WindowRecord(location!, info.Handle, name: name ?? string.Empty);
        lock (_closedWindowsLock)
            _closedWindows.Add(record);

        // Once all tabs of the window had time to report, check whether it was the last one
        Interlocked.Exchange(ref _lastClosedTab, record);
        _ = Task.Delay(SameWindowCloseGapMs).ContinueWith(_ =>
        {
            lock (_windowEntryDictLock)
            {
                if (!ReferenceEquals(_lastClosedTab, record)) return; // Already checked, or another tab was closed
                MarkLastClosedWindowForRestore();

                // Explorer was opened again before the old window had finished closing
                if (_windowEntryDict.Count > 0 && SettingsManager.RestorePreviousWindows)
                    _restoreTask = RestorePreviousWindows();
            }
        }, TaskScheduler.Default);

        return record;
    }

    /// <summary>
    /// Groups the tabs of windows that were closed as a whole: same window handle, the window is gone and
    /// the tabs were closed right after each other. Caller must hold _closedWindowsLock.
    /// </summary>
    /// <param name="closingWindow">A window without tabs that still exists, but is about to disappear.</param>
    private void AssignWindowGroups(nint closingWindow = 0)
    {
        foreach (var tabs in _closedWindows
                     .Where(w => !w.IsTransient && w.Handle != 0 && w.GroupId == null)
                     .GroupBy(w => w.Handle)
                     .Where(g => g.Key == closingWindow || !WinApi.IsWindow(g.Key)))
        {
            // Walk back from the last closed tab, tabs closed one by one earlier stay separate
            var group = new List<WindowRecord>();
            foreach (var tab in tabs.Reverse())
            {
                if (group.Count > 0 && !IsWithin(tab.CreatedAt, group[group.Count - 1].CreatedAt, SameWindowCloseGapMs)) break;
                group.Add(tab);
            }
            if (group.Count < 2) continue;

            var id = Guid.NewGuid().ToString("N");
            foreach (var tab in group) tab.GroupId = id;
        }
    }

    /// <summary>
    /// After the last Explorer window was closed, flags its tabs so that opening Explorer again offers to restore them.
    /// A window with a single tab is not worth a question, it stays available via ReopenClosed.
    /// Caller must hold _windowEntryDictLock.
    /// </summary>
    private void MarkLastClosedWindowForRestore()
    {
        var last = Interlocked.Exchange(ref _lastClosedTab, null);
        if (last == null || !SettingsManager.RestorePreviousWindows) return;

        // If Explorer is opened again quickly, the old window has lost its tabs but not disappeared yet
        var isClosing = _windowEntryDict.Values.All(w => w.Handle != last.Handle);

        lock (_closedWindowsLock)
        {
            AssignWindowGroups(isClosing ? last.Handle : 0);
            var group = last.GroupId;
            if (group == null || !_closedWindows.Contains(last)) return;

            // It was the last window if everything that is open now was opened after it started closing
            var tabs = _closedWindows.Where(w => w.GroupId == group).ToList();
            if (!_windowEntryDict.Values.All(w => IsWithin(tabs[0].CreatedAt, w.CreatedTick, int.MaxValue))) return;

            foreach (var record in tabs.Where(IsReopenable))
                record.Restore = true;
        }
    }

    private static async Task<MessageBoxResult> AskToRestore()
    {
        // Must not block the STA thread: it resolves the tab handles of windows opened in the meantime.
        // Await the Task, not the DispatcherOperation: ConfigureAwait.Fody breaks the latter in
        // Release builds (NullReferenceException after the dialog was answered).
        var (result, dontAskAgain) = await Application.Current.Dispatcher.InvokeAsync(() => CustomMessageBox.ShowWithCheckBox(
            "Do you want to restore previously opened windows?",
            "Explorer Tab Utility",
            "Don't ask again (can be changed in Preferences)",
            "Yes: always restore without asking\nNo: turn off \"Restore previous windows\"",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question)).Task;

        // Remember the answer. Closing the dialog without an answer (Alt+F4) changes nothing.
        if (dontAskAgain && result == MessageBoxResult.Yes) SettingsManager.AskBeforeRestore = false;
        if (dontAskAgain && result == MessageBoxResult.No) SettingsManager.RestorePreviousWindows = false;

        return result;
    }

    /// <summary>
    /// Opens the tab set chosen for File Explorer in the first Explorer window, unless previous tabs are restored there.
    /// </summary>
    private async Task OpenStartTabs(nint hWnd)
    {
        try
        {
            // If the last window was closed only just now, it is not decided yet whether to restore it
            await Helper.DoUntilConditionAsync(() => _lastClosedTab == null, done => done, 2 * SameWindowCloseGapMs, 50);

            Task<bool>? restoreTask;
            lock (_windowEntryDictLock)
            {
                restoreTask = _restoreTask;
                _restoreTask = null;
            }
            if (restoreTask != null && await restoreTask) return;

            // The default location is open already
            var records = (await GetTabSetRecords(SettingsManager.StartTabSet))
                .Where(r => r.Location != _defaultLocation).ToList();

            // The user may have closed the window meanwhile
            if (records.Count == 0 || !Helper.IsFileExplorerWindow(hWnd)) return;

            var target = await ReopenRecords(records, hWnd, rememberFailed: false);
            if (target == hWnd) SelectTabByIndex(hWnd, 0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Opening the start tabs failed: {ex}");
        }
    }
    private void OpenStartTabsIfFirst(nint hWnd, string location)
    {
        // Only if opened on its own (Win+E, taskbar), not to show a particular folder
        if (SettingsManager.StartTabSet <= 0 || _isOpeningTabSet || location != _defaultLocation) return;

        // Not by window handles, a window that is closing exists a little longer than its tabs
        lock (_windowEntryDictLock)
            if (_windowEntryDict.Count != 1) return;

        _ = OpenStartTabs(hWnd);
    }
    private static Task<List<WindowRecord>> GetTabSetRecords(int number)
    {
        var folders = SettingsManager.TabSets.ElementAtOrDefault(number - 1)?.Folders ?? [];

        // Off the UI thread, looking for a folder on a missing network drive takes a while
        return Task.Run(() => folders
            .Select(Helper.NormalizeLocation)
            .Where(IsOpenableLocation)
            .Select(location => new WindowRecord(location))
            .ToList());
    }

    /// <summary>Opens all folders of a tab set, either in the current window or in a new one.</summary>
    public async Task OpenTabSet(int number, bool asTab, nint windowHandle, int delay = 0)
    {
        if (delay > 0) await Task.Delay(delay);

        var records = await GetTabSetRecords(number);
        if (records.Count == 0) return;

        await WaitForClosingWindow();

        // The set was asked for, so neither offer to restore the last window nor add the start tabs.
        // The closed tabs stay available for ReopenClosed.
        Interlocked.Exchange(ref _lastClosedTab, null);
        bool hasWindows;
        lock (_windowEntryDictLock) hasWindows = _windowEntryDict.Count > 0;
        if (!hasWindows)
            lock (_closedWindowsLock)
                foreach (var record in _closedWindows) record.Restore = false;

        _isOpeningTabSet = true;
        try
        {
            var target = await ReopenRecords(records, windowHandle, inNewWindow: !asTab, rememberFailed: false);
            if (target != 0 && (!asTab || !hasWindows)) SelectTabByIndex(target, 0);
        }
        finally
        {
            _isOpeningTabSet = false;
        }
    }
    private static bool IsOpenableLocation(string location)
    {
        if (location.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return true;

        // Explorer shows an error message for missing folders, and starts a browser or program for anything else
        return System.IO.Path.IsPathRooted(location) && System.IO.Directory.Exists(location);
    }

    /// <returns>Whether previous tabs were restored.</returns>
    private async Task<bool> RestorePreviousWindows()
    {
        lock (_closedWindowsLock)
            if (!_closedWindows.Any(w => w.Restore && IsReopenable(w))) return false;

        if (Interlocked.Exchange(ref _restorePromptActive, 1) != 0) return false;
        try
        {
            var result = SettingsManager.AskBeforeRestore ? await AskToRestore() : MessageBoxResult.Yes;

            List<WindowRecord> records;
            lock (_closedWindowsLock)
            {
                records = _closedWindows.Where(w => w.Restore && IsReopenable(w)).ToList();
                foreach (var record in _closedWindows) record.Restore = false;
                if (result != MessageBoxResult.Yes) return false; // Still in the history

                foreach (var record in records) _closedWindows.Remove(record);
            }

            await ReopenRecords(records, 0);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Restore failed: {ex}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _restorePromptActive, 0);
        }
    }
    private async Task OpenNewWindowWithSelection(WindowRecord windowToOpen, bool duplicate = true, bool lockToOpenWindows = true)
    {
        if (lockToOpenWindows)
            await _toOpenWindowsLock.WaitAsync();

        try
        {
            // Remember shortly that we open this window, it must not be converted to a tab
            var opening = new WindowRecord(
                string.IsNullOrWhiteSpace(windowToOpen.Location) ? _defaultLocation : windowToOpen.Location,
                selectedItems: windowToOpen.SelectedItems) { IsTransient = true };
            lock (_closedWindowsLock)
                _closedWindows.Add(opening);
            _ = Task.Delay(10_000).ContinueWith(_ =>
            {
                lock (_closedWindowsLock)
                    _closedWindows.Remove(opening);
            }, TaskScheduler.Default);

            var hasSelection = windowToOpen.SelectedItems?.Length > 0;

            nint[]? currentWindows = null;
            if (hasSelection)
                currentWindows = Helper.GetAllExplorerWindows().ToArray();

            Helper.BypassWinForegroundRestrictions();

            var location = opening.Location;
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
                var existingTab = SearchForTab(windowToOpen.Location, destination, anyDesktop: forceTabReuse);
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

            // The target was closed and only the incoming window itself is left: keep that one
            if (_convertingWindows.ContainsKey(mainWindowHWnd)) return false;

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

            // Request to open a new tab, at the end unless it is wanted and possible next to the active one
            if (!SettingsManager.OpenTabNextToCurrent || !await TabDuplicator.TryDuplicateActiveTabAsync(mainWindowHWnd))
                await RequestToOpenNewTab(mainWindowHWnd, lockToOpenWindows: false);

            // Wait for the new tab
            var newTabHandle = await Helper.ListenForNewExplorerTabAsync(mainWindowHWnd, currentTabs, 5_000);
            if (newTabHandle == 0) return false;

            // Get the window object
            var window = await Helper.DoUntilNotDefaultAsync(() => GetWindowByTabHandle(newTabHandle), 5_000, 50);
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
            {
                WindowEntry entry;
                lock (_windowEntryDictLock)
                    _windowEntryDict.TryGetValue(window, out entry);
                if (entry.Value != null) RefreshLocation(window, entry.Value);

                await RestoreSelectionAsync(window, windowToOpen);
            }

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
                    if (!IsWithin(record.CreatedAt, Environment.TickCount, maxAge)) continue;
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
    // TickCount restarts with Windows and wraps after 24.9 days; 0 = loaded from a previous session
    private static bool IsWithin(long earlier, long later, int milliseconds)
    {
        if (earlier == 0) return false;
        var elapsed = unchecked((int)later - (int)earlier);
        return elapsed >= 0 && elapsed <= milliseconds;
    }
    /// <summary>With a separate window per virtual desktop, windows on other desktops must not receive tabs.</summary>
    private static bool IsUsableOnThisDesktop(nint window)
    {
        return !SettingsManager.SeparateWindowPerDesktop || VirtualDesktop.IsOnCurrentDesktop(window);
    }
    private nint GetMainWindowOnThisDesktop(nint otherThan)
    {
        // Leaves _mainWindowHandle alone, it may belong to another desktop
        nint[] targets;
        lock (_targetWindows) targets = _targetWindows.ToArray();

        var target = targets.FirstOrDefault(h =>
            h != otherThan && Helper.IsFileExplorerWindow(h) && VirtualDesktop.IsOnCurrentDesktop(h));
        if (target != 0) return target;

        target = Helper.GetAllExplorerWindows()
            .Where(h => h != otherThan && !_convertingWindows.ContainsKey(h) && WinApi.IsWindow(h) && VirtualDesktop.IsOnCurrentDesktop(h))
            .Reverse() // The oldest first
            .OrderByDescending(h => Helper.GetAllExplorerTabs(h).Count())
            .FirstOrDefault();
        if (target != 0) return target;

        return Helper.IsFileExplorerWindow(otherThan) && VirtualDesktop.IsOnCurrentDesktop(otherThan) ? otherThan : 0;
    }
    private nint GetMainWindowHWnd(nint otherThan)
    {
        if (SettingsManager.SeparateWindowPerDesktop) return GetMainWindowOnThisDesktop(otherThan);

        if (Helper.IsFileExplorerWindow(_mainWindowHandle) && _mainWindowHandle != otherThan)
            return _mainWindowHandle;

        var allWindows = WinApi.FindAllWindowsEx("CabinetWClass");

        // Get another handle other than the newly created one. (In case if it is still alive.)
        _mainWindowHandle = allWindows
            .Where(h => h != otherThan && !_convertingWindows.ContainsKey(h) && WinApi.IsWindow(h))
            .Reverse() // To get the last one in the z-index (the oldest)
            .OrderByDescending(h => WinApi.FindAllWindowsEx("ShellTabWindowClass", h).Count()) // The one with the most tabs first
            .FirstOrDefault();

        if (_mainWindowHandle != 0) return _mainWindowHandle;

        return Helper.IsFileExplorerWindow(otherThan) ? otherThan : 0;
    }

    private static bool HasOtherExplorerWindows(nint exceptHwnd)
    {
        return Helper.GetAllExplorerWindows().Any(h => h != exceptHwnd && WinApi.IsWindow(h) && IsUsableOnThisDesktop(h));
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

                // Closed without OnQuit (its process ended first): keep it in the history.
                // A stale proxy after sleep is no reason, there the tab itself still exists.
                var tabHandle = _windowEntryDict.ElementAt<WindowEntry>(i).OptionalKey ?? 0;
                if (info.Handle != 0 && (!WinApi.IsWindow(info.Handle) || (tabHandle != 0 && !WinApi.IsWindow(tabHandle))))
                    RecordClosedTab(info);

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
    /// <summary>The tab handle is not always available right after the registration, so try again for a while.</summary>
    private async Task ResolveTabHandle(InternetExplorer window)
    {
        try
        {
            await Helper.DoUntilNotDefaultAsync(async () =>
            {
                lock (_windowEntryDictLock)
                    if (!_windowEntryDict.ContainsPrimary(window)) return -1; // Closed in the meantime

                try { return await GetTabHandle(window); }
                catch (COMException) { return 0; }
            }, 3_000, 100);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Resolving the tab handle failed: {ex}");
        }
    }
    private Task<nint> GetTabHandle(InternetExplorer window)
    {
        lock (_windowEntryDictLock)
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
                    lock (_windowEntryDictLock)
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
        lock (_windowEntryDictLock)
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
            var crashed = new List<WindowRecord>();
            for (var i = _windowEntryDict.Count - 1; i >= 0; i--)
            {
                var (window, info) = _windowEntryDict.ElementAt<WindowEntry>(i);
                if (GetWindowHandle(window) != 0) continue;

                var record = RecordClosedTab(info);
                if (record != null) crashed.Add(record);

                try { RemoveWindowAndUnhookEvents(window, info, useLock: false); }
                catch { _windowEntryDict.Remove(window); }
            }
            if (!Helper.IsFileExplorerWindow(_mainWindowHandle))
                _mainWindowHandle = 0;
            if (!SettingsManager.RestorePreviousWindows || _windowEntryDict.Count > 0) return;
            lock (_closedWindowsLock)
            {
                foreach (var record in crashed) record.Restore = true;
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
                    _closedWindows.AddRange(SettingsManager.ClosedWindows.Where(w => !string.IsNullOrWhiteSpace(w.Location)));

                // Handles and tick counts of a previous session mean nothing in this one
                foreach (var record in _closedWindows)
                {
                    record.Handle = 0;
                    record.CreatedAt = 0;
                }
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

            _ = ResolveTabHandle(window);
            HookWindowEvents(window, windowInfo);
        }

        RestoreOrphanedHiddenWindows();

        if (!hasOpen) return;

        // Windows are already open (app restarted, or Windows reopened some at logon): only ask for what is missing
        var openLocations = new HashSet<string>(
            _windowEntryDict.Values.Where(w => w.Location != null).Select(w => w.Location!), StringComparer.OrdinalIgnoreCase);
        lock (_closedWindowsLock)
            foreach (var window in _closedWindows)
                if (openLocations.Contains(window.Location)) window.Restore = false;

        if (loadClosedHistory && SettingsManager.RestorePreviousWindows)
            _ = RestorePreviousWindows();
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
        // Explorer crash / system restart, logoff / AppExit
        SettingsManager.ClosedWindows = BuildHistory();
        _lastSnapshot = null;
        lock (_closedWindowsLock)
            _closedWindows.Clear();
    }

    /// <summary>
    /// Saves open and closed tabs regularly, so they survive when the app is killed and cannot save on exit.
    /// </summary>
    private void SaveSnapshot(object? state)
    {
        if (!Monitor.TryEnter(_processLock)) return;
        try
        {
            if (_isDisposed || !_shellObjectsInitialized) return;

            var history = BuildHistory();
            var snapshot = string.Join("\n", history.Select(w => $"{w.Location}|{w.Restore}"));
            if (snapshot == _lastSnapshot) return;

            SettingsManager.ClosedWindows = history;
            _lastSnapshot = snapshot;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Saving the tab snapshot failed: {ex}");
        }
        finally
        {
            Monitor.Exit(_processLock);
        }
    }

    /// <summary>Closed tabs (oldest first) followed by the currently open ones, each location once, at most 100.</summary>
    private WindowRecord[] BuildHistory()
    {
        var store = new List<WindowRecord>();
        lock (_closedWindowsLock)
        {
            AssignWindowGroups();
            store.AddRange(_closedWindows.Where(w =>
                !w.IsTransient && !string.IsNullOrWhiteSpace(w.Location) && (SettingsManager.SaveClosedHistory || w.Restore)));
        }

        if (SettingsManager.RestorePreviousWindows)
            lock (_windowEntryDictLock)
            {
                var groups = new Dictionary<nint, string>();
                foreach (var info in _windowEntryDict.Values)
                {
                    if (string.IsNullOrWhiteSpace(info.Location)) continue;
                    if (!groups.TryGetValue(info.Handle, out var group))
                        groups[info.Handle] = group = Guid.NewGuid().ToString("N");
                    store.Add(new WindowRecord(info.Location!, name: info.Name ?? string.Empty, restore: true) { GroupId = group });
                }
            }

        // Keep the most recent entry of each location
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<WindowRecord>();
        for (var i = store.Count - 1; i >= 0 && result.Count < 100; i--)
            if (seen.Add(store[i].Location)) result.Add(store[i]);

        result.Reverse();
        return result.ToArray();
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
            _snapshotTimer.Dispose();
        }

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _processWatcher.ProcessTerminated -= OnExplorerProcessTerminated;
        TryRun(_processWatcher.Dispose);

        DisposeShellObjects();
        _instanceRunning = false;
        GC.SuppressFinalize(this);
    }
}
