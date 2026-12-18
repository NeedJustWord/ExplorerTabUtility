using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using ExplorerTabUtility.WinAPI;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.UI.Views.Controls;

namespace ExplorerTabUtility.UI.Views;

// ReSharper disable once RedundantExtendsListEntry
public partial class MainWindow : Window
{
    private readonly HookManager _hookManager;
    private readonly ProfileManager _profileManager;
    private readonly SystemTrayIcon _notifyIconManager;
    private nint _handle;
    private int _editedTabSet = -1; // Index of the set shown on the Tab Sets page

    public MainWindow()
    {
        InitializeComponent();

        // Set initial size from settings
        Width = SettingsManager.FormSize.Width;
        Height = SettingsManager.FormSize.Height;

        _profileManager = new ProfileManager(ProfilesPanel);
        _hookManager = new HookManager(_profileManager);
        _notifyIconManager = new SystemTrayIcon(_profileManager, _hookManager, ShowWindow);

        SetupEventHandlers();
        StartHooks();

        CbAutoUpdate.IsChecked = SettingsManager.AutoUpdate;
        CbThemeIssue.IsChecked = SettingsManager.HaveThemeIssue;
        CbHideTrayIcon.IsChecked = SettingsManager.IsTrayIconHidden;
        CbAutoSaveProfiles.IsChecked = SettingsManager.SaveProfilesOnExit;
        CbSaveClosedHistory.IsChecked = SettingsManager.SaveClosedHistory;
        CbRestorePreviousWindows.IsChecked = SettingsManager.RestorePreviousWindows;
        CbAskBeforeRestore.IsChecked = SettingsManager.AskBeforeRestore;
        CbSeparateWindowPerDesktop.IsChecked = SettingsManager.SeparateWindowPerDesktop;
        CbOpenTabNextToCurrent.IsChecked = SettingsManager.OpenTabNextToCurrent;
        UpdateTabSetList(0);
        UpdateTrayIconVisibility(false);

        if (SettingsManager.AutoUpdate)
            UpdateManager.CheckForUpdates();

        // Show the window if this is the first run
        if (SettingsManager.IsFirstRun)
        {
            SettingsManager.IsFirstRun = false;
            Show();
        }
    }

    private void SetupEventHandlers()
    {
        Application.Current.Exit += OnApplicationExit;
        _hookManager.OnVisibilityToggled += ToggleWindowVisibility;

        BtnNewProfile.Click += BtnNewProfile_Click;
        BtnImport.Click += BtnImport_Click;
        BtnExport.Click += BtnExport_Click;
        BtnSave.Click += BtnSave_Click;
        CbAutoSaveProfiles.Checked += CbAutoSaveProfiles_CheckedChanged;
        CbAutoSaveProfiles.Unchecked += CbAutoSaveProfiles_CheckedChanged;
        CbSaveClosedHistory.Checked += CbSaveClosedHistory_CheckedChanged;
        CbSaveClosedHistory.Unchecked += CbSaveClosedHistory_CheckedChanged;
        CbRestorePreviousWindows.Checked += CbRestorePreviousWindows_CheckedChanged;
        CbRestorePreviousWindows.Unchecked += CbRestorePreviousWindows_CheckedChanged;
        CbAskBeforeRestore.Checked += CbAskBeforeRestore_CheckedChanged;
        CbAskBeforeRestore.Unchecked += CbAskBeforeRestore_CheckedChanged;
        CbSeparateWindowPerDesktop.Checked += CbSeparateWindowPerDesktop_CheckedChanged;
        CbSeparateWindowPerDesktop.Unchecked += CbSeparateWindowPerDesktop_CheckedChanged;
        CbOpenTabNextToCurrent.Checked += CbOpenTabNextToCurrent_CheckedChanged;
        CbOpenTabNextToCurrent.Unchecked += CbOpenTabNextToCurrent_CheckedChanged;
        CbTabSets.SelectionChanged += CbTabSets_SelectionChanged;
        TxtTabSetName.LostKeyboardFocus += (_, _) => SaveTabSet();
        TxtTabSetFolders.LostKeyboardFocus += (_, _) => SaveTabSet();
        CbStartTabSet.Click += CbStartTabSet_Click;
        BtnAddTabSetShortcut.Click += BtnAddTabSetShortcut_Click;
        BtnAddOpenTabs.Click += BtnAddOpenTabs_Click;
        SettingsManager.StaticPropertyChanged += OnSettingChanged;
        CbAutoUpdate.Checked += CbAutoUpdate_CheckedChanged;
        CbAutoUpdate.Unchecked += CbAutoUpdate_CheckedChanged;
        CbThemeIssue.Checked += CbThemeIssue_CheckedChanged;
        CbThemeIssue.Unchecked += CbThemeIssue_CheckedChanged;
        CbHideTrayIcon.Checked += CbHideTrayIcon_CheckedChanged;
        CbHideTrayIcon.Unchecked += CbHideTrayIcon_CheckedChanged;

        // Window events
        SizeChanged += MainWindow_SizeChanged;
        Closing += MainWindow_Closing;
        Deactivated += MainWindow_Deactivated;

        // Custom title bar event handlers
        TitleBar.MouseLeftButtonDown += TitleBar_MouseLeftButtonDown;
        MinimizeButton.Click += MinimizeButton_Click;
        MaximizeButton.Click += MaximizeButton_Click;
        CloseButton.Click += CloseButton_Click;
    }

    private void StartHooks()
    {
        if (SettingsManager.IsWindowHookActive) _hookManager.StartWindowHook();
        if (SettingsManager.IsMouseHookActive) _hookManager.StartMouseHook();
        if (SettingsManager.IsKeyboardHookActive) _hookManager.StartKeyboardHook();
        _hookManager.SetReuseTabs(SettingsManager.ReuseTabs);
    }

    private void ToggleWindowVisibility()
    {
        if (Visibility == Visibility.Visible)
            HideWindow();
        else
            ShowWindow();
    }

    private void ShowWindow()
    {
        Dispatcher.Invoke(Show);
        WinApi.RestoreWindowToForeground(_handle);
    }

    private void HideWindow(bool exit = false)
    {
        Dispatcher.BeginInvoke(Hide);
        SaveTabSet();

        if (CbAutoSaveProfiles.IsChecked != true) return;

        _profileManager.SaveProfiles();
        _notifyIconManager.UpdateMenuItems(autoCheckParent: !exit);
        UpdateTrayIconVisibility(false);
    }

    private void BtnNewProfile_Click(object? _, RoutedEventArgs __) => _profileManager.AddProfile();

    private void BtnImport_Click(object? _, RoutedEventArgs __)
    {
        var ofd = new OpenFileDialog
        {
            FileName = Constants.HotKeyProfilesFileName,
            Filter = Constants.JsonFileFilter
        };

        if (ofd.ShowDialog() != true) return;
        var jsonString = System.IO.File.ReadAllText(ofd.FileName);
        _profileManager.ImportProfiles(jsonString);
        _notifyIconManager.UpdateMenuItems();
        UpdateTrayIconVisibility(false);
    }

    private void BtnExport_Click(object? _, RoutedEventArgs __)
    {
        var sfd = new SaveFileDialog
        {
            FileName = Constants.HotKeyProfilesFileName,
            Filter = Constants.JsonFileFilter
        };

        if (sfd.ShowDialog() != true) return;
        using var openFile = sfd.OpenFile();
        var jsonString = _profileManager.ExportProfiles();
        var bytes = System.Text.Encoding.UTF8.GetBytes(jsonString);
        openFile.Write(bytes, 0, bytes.Length);
    }

    private void BtnSave_Click(object? _, RoutedEventArgs __)
    {
        _profileManager.SaveProfiles();
        _notifyIconManager.UpdateMenuItems();
        UpdateTrayIconVisibility(false);
    }

    private void CbAutoSaveProfiles_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.SaveProfilesOnExit = CbAutoSaveProfiles.IsChecked ?? false;
    }

    private void CbAutoUpdate_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.AutoUpdate = CbAutoUpdate.IsChecked ?? false;
    }

    private void CbThemeIssue_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.HaveThemeIssue = CbThemeIssue.IsChecked ?? false;
    }

    private void CbSaveClosedHistory_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.SaveClosedHistory = CbSaveClosedHistory.IsChecked ?? false;
    }

    private void CbRestorePreviousWindows_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.RestorePreviousWindows = CbRestorePreviousWindows.IsChecked ?? false;
    }

    private void CbAskBeforeRestore_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.AskBeforeRestore = CbAskBeforeRestore.IsChecked ?? true;
    }

    private void CbSeparateWindowPerDesktop_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.SeparateWindowPerDesktop = CbSeparateWindowPerDesktop.IsChecked ?? false;
    }

    private void CbOpenTabNextToCurrent_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.OpenTabNextToCurrent = CbOpenTabNextToCurrent.IsChecked ?? false;
    }

    private void UpdateTabSetList(int selectedIndex)
    {
        CbTabSets.ItemsSource = SettingsManager.TabSets.Select((set, i) => set.GetTitle(i + 1)).ToArray();
        CbTabSets.SelectedIndex = selectedIndex;
    }

    private void CbTabSets_SelectionChanged(object? _, RoutedEventArgs __)
    {
        // -1 while the list itself is being replaced
        var index = CbTabSets.SelectedIndex;
        if (index < 0 || index == _editedTabSet) return;

        SaveTabSet(updateList: false);
        ShowTabSet(index);

        // Show a changed name of the previous set
        Dispatcher.BeginInvoke(() => UpdateTabSetList(_editedTabSet));
    }

    private void ShowTabSet(int index)
    {
        var tabSet = SettingsManager.TabSets[index];
        _editedTabSet = index;
        TxtTabSetName.Text = tabSet.Name;
        TxtTabSetFolders.Text = string.Join(Environment.NewLine, tabSet.Folders);
        CbStartTabSet.IsChecked = SettingsManager.StartTabSet == index + 1;
    }

    private string[] GetEnteredFolders() => TxtTabSetFolders.Text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim().Trim('"'))
        .Where(line => line.Length > 0)
        .ToArray();

    private void SaveTabSet(bool updateList = true)
    {
        if (_editedTabSet < 0) return;

        var tabSets = SettingsManager.TabSets;
        var entered = new TabSet { Name = TxtTabSetName.Text.Trim(), Folders = GetEnteredFolders() };
        var saved = tabSets[_editedTabSet];
        if (entered.Name == saved.Name && entered.Folders.SequenceEqual(saved.Folders)) return;

        tabSets[_editedTabSet] = entered;
        SettingsManager.TabSets = tabSets;
        if (updateList) UpdateTabSetList(_editedTabSet);
    }

    private void CbStartTabSet_Click(object? _, RoutedEventArgs __)
    {
        SettingsManager.StartTabSet = CbStartTabSet.IsChecked == true ? _editedTabSet + 1 : 0;
    }

    private void BtnAddOpenTabs_Click(object? _, RoutedEventArgs __)
    {
        TxtTabSetFolders.Text = string.Join(Environment.NewLine,
            GetEnteredFolders().Concat(_hookManager.GetOpenLocations()).Distinct(StringComparer.OrdinalIgnoreCase));
        SaveTabSet();
    }

    private void BtnAddTabSetShortcut_Click(object? _, RoutedEventArgs __)
    {
        SaveTabSet();
        _profileManager.AddProfile(new HotKeyProfile
        {
            Name = SettingsManager.TabSets[_editedTabSet].GetTitle(_editedTabSet + 1),
            Action = HotKeyAction.OpenTabSet,
            TabSet = _editedTabSet + 1
        });

        // Continue on the Shortcuts page, the hotkeys are still missing
        NavigationList.SelectedIndex = 0;
        Dispatcher.BeginInvoke(() => (ProfilesPanel.Children[ProfilesPanel.Children.Count - 1] as FrameworkElement)?.BringIntoView(),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    // "Don't ask again" in the restore dialog changes these settings too, keep the check boxes in step
    private void OnSettingChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SettingsManager.RestorePreviousWindows) or nameof(SettingsManager.AskBeforeRestore)))
            return;

        Dispatcher.BeginInvoke(() =>
        {
            CbRestorePreviousWindows.IsChecked = SettingsManager.RestorePreviousWindows;
            CbAskBeforeRestore.IsChecked = SettingsManager.AskBeforeRestore;
        });
    }

    private void CbHideTrayIcon_CheckedChanged(object? _, RoutedEventArgs __) => UpdateTrayIconVisibility(true);

    private void UpdateTrayIconVisibility(bool showAlert)
    {
        // Check for valid toggle visibility profile
        var profile = _profileManager
            .GetProfiles()
            .FirstOrDefault(p =>
                p is { IsEnabled: true, Action: HotKeyAction.ToggleVisibility } &&
                (p.IsMouse ? SettingsManager.IsMouseHookActive : SettingsManager.IsKeyboardHookActive));

        var canToggleVisibility = profile != null;
        var isChecked = CbHideTrayIcon.IsChecked == true;
        if (isChecked && showAlert && !SettingsManager.IsTrayIconHidden)
        {
            var message = canToggleVisibility
                ? $"You can show the app again by pressing {profile!.HotKeys!.HotKeysToString(profile.IsDoubleClick)}"
                : "Cannot hide tray icon if no hotkey is configured to toggle visibility.";

            CustomMessageBox.Show(this, message, Constants.AppName);
        }

        var newCheckedState = canToggleVisibility && isChecked;
        CbHideTrayIcon.IsChecked = newCheckedState;
        SettingsManager.IsTrayIconHidden = newCheckedState;
        _notifyIconManager.SetTrayIconVisibility(visible: !newCheckedState);
    }

    private void MainWindow_Deactivated(object? _, EventArgs __)
    {
        // Find the focused HotKeyProfileControl, if any
        foreach (var child in ProfilesPanel.Children)
        {
            if (child is not HotKeyProfileControl control) continue;
            if (!control.TxtHotKeys.IsFocused) continue;

            control.TxtName.Focus();
            break;
        }
    }

    private void MainWindow_SizeChanged(object? _, SizeChangedEventArgs __)
    {
        if (WindowState == WindowState.Normal)
            SettingsManager.FormSize = new Size(Width, Height);
    }

    private void MainWindow_Closing(object? _, System.ComponentModel.CancelEventArgs e)
    {
        // ALT + F4 / App exit
        e.Cancel = true;
        HideWindow(exit: true);
    }

    private void OnApplicationExit(object _, ExitEventArgs __)
    {
        _notifyIconManager.Dispose();
        _hookManager.Dispose();
    }

    private void TitleBar_MouseLeftButtonDown(object _, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        if (e.ClickCount == 2)
        {
            MaximizeRestore();
            return;
        }

        // Handle dragging
        if (WindowState != WindowState.Maximized)
        {
            DragMove();
            return;
        }

        WinApi.SendMessage(_handle, 0xA1, 2, 0);
    }

    private void MaximizeButton_Click(object? _, RoutedEventArgs __) => MaximizeRestore();
    private void MinimizeButton_Click(object? _, RoutedEventArgs __) => HideWindow();
    private void CloseButton_Click(object? _, RoutedEventArgs __) => HideWindow();

    private void MaximizeRestore()
    {
        MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
    }
}