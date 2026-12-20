using System;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Managers;

/// <summary>Switches between the colors in Colors.xaml (dark) and Colors.Light.xaml while the app is running.</summary>
public static class ThemeManager
{
    private const string ThemeFolder = "pack://application:,,,/ExplorerTabUtility;component/UI/Themes/";
    private static bool _isInitialized;

    public static bool IsLight { get; private set; }

    /// <summary>Applies the theme from the settings, must be called on the UI thread.</summary>
    public static void Apply()
    {
        if (!_isInitialized)
        {
            _isInitialized = true;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            Application.Current.Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        }

        var isLight = SettingsManager.Theme switch
        {
            AppTheme.Light => true,
            AppTheme.Dark => false,
            _ => IsWindowsLight()
        };
        if (isLight == IsLight) return;
        IsLight = isLight;

        // All styles use the colors as DynamicResource, so the open windows change immediately
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var current = dictionaries.First(dictionary => dictionary.Source?.OriginalString.Contains("/Colors.") == true);
        var colors = new ResourceDictionary
        {
            Source = new Uri(ThemeFolder + (isLight ? "Colors.Light.xaml" : "Colors.xaml"))
        };
        dictionaries[dictionaries.IndexOf(current)] = colors;
        DetachedElements.Replace(current, colors);
    }

    private static bool IsWindowsLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not 0; // Light is the default of Windows
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && SettingsManager.Theme == AppTheme.Automatic)
            Application.Current?.Dispatcher.BeginInvoke(Apply);
    }
}
