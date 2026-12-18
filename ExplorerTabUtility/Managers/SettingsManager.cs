using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Text.Json;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Managers;

public static class SettingsManager
{
    private static readonly AppSettings Settings;
    public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;

    private static readonly string SettingsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.AppName,
        Constants.SettingsFileName);

    private static readonly string TempFilePath = SettingsFilePath + ".tmp";
    private static readonly string BackupFilePath = SettingsFilePath + ".bak";
    private static readonly object SaveLock = new();

    static SettingsManager()
    {
        var directory = Path.GetDirectoryName(SettingsFilePath);
        Directory.CreateDirectory(directory!);

        // 1. Regular settings file
        if (TryLoad(SettingsFilePath, out var settings))
        {
            Settings = settings!;
            return;
        }

        // 2. Main file missing/empty/corrupt (e.g. killed while writing during shutdown, #136):
        //    fall back to the last good copy instead of silently resetting to defaults.
        if (TryLoad(BackupFilePath, out settings))
        {
            Settings = settings!;
            PreserveCorruptFile();
            SaveSettings();
            return;
        }

        // 3. Nothing usable. Keep a copy of a broken file so it is not overwritten by defaults.
        PreserveCorruptFile();
        Settings = new AppSettings();
    }

    private static bool TryLoad(string path, out AppSettings? settings)
    {
        settings = null;
        try
        {
            if (!File.Exists(path)) return false;

            var json = File.ReadAllText(path);
            // A truncated write during shutdown typically leaves an empty file or NUL bytes
            if (string.IsNullOrWhiteSpace(json.Trim('\0'))) return false;

            settings = JsonSerializer.Deserialize<AppSettings>(json);
            return settings != null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load settings from '{path}': {ex.Message}");
            return false;
        }
    }

    private static void PreserveCorruptFile()
    {
        try
        {
            if (!File.Exists(SettingsFilePath) || new FileInfo(SettingsFilePath).Length == 0) return;

            var target = Path.Combine(
                Path.GetDirectoryName(SettingsFilePath)!,
                $"{Path.GetFileNameWithoutExtension(SettingsFilePath)}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(SettingsFilePath, target, overwrite: true);
        }
        catch
        {
            // best effort only
        }
    }

    private static void NotifyStaticPropertyChanged([CallerMemberName] string propertyName = "")
    {
        StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(propertyName));
    }

    public static bool IsMouseHookActive
    {
        get => Settings.MouseHook;
        set
        {
            Settings.MouseHook = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool IsKeyboardHookActive
    {
        get => Settings.KeyboardHook;
        set
        {
            Settings.KeyboardHook = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool IsWindowHookActive
    {
        get => Settings.WindowHook;
        set
        {
            Settings.WindowHook = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool ReuseTabs
    {
        get => Settings.ReuseTabs;
        set
        {
            Settings.ReuseTabs = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static string HotKeyProfiles
    {
        get => Settings.HotKeyProfiles;
        set
        {
            Settings.HotKeyProfiles = value;
            SaveSettings();
        }
    }

    public static Size FormSize
    {
        get => Settings.FormSize;
        set
        {
            Settings.FormSize = value;
            SaveSettings();
        }
    }

    public static bool SaveProfilesOnExit
    {
        get => Settings.SaveProfilesOnExit;
        set
        {
            Settings.SaveProfilesOnExit = value;
            SaveSettings();
        }
    }

    public static bool IsFirstRun
    {
        get => Settings.IsFirstRun;
        set
        {
            Settings.IsFirstRun = value;
            SaveSettings();
        }
    }

    public static bool IsTrayIconHidden
    {
        get => Settings.IsTrayIconHidden;
        set
        {
            Settings.IsTrayIconHidden = value;
            SaveSettings();
        }
    }

    public static bool HaveThemeIssue
    {
        get => Settings.HaveThemeIssue;
        set
        {
            Settings.HaveThemeIssue = value;
            SaveSettings();
        }
    }

    public static bool AutoUpdate
    {
        get => Settings.AutoUpdate;
        set
        {
            Settings.AutoUpdate = value;
            SaveSettings();
        }
    }

    public static bool SaveClosedHistory
    {
        get => Settings.SaveClosedWindows;
        set
        {
            Settings.SaveClosedWindows = value;
            SaveSettings();
        }
    }

    public static bool RestorePreviousWindows
    {
        get => Settings.RestorePreviousWindows;
        set
        {
            Settings.RestorePreviousWindows = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool AskBeforeRestore
    {
        get => Settings.AskBeforeRestore;
        set
        {
            Settings.AskBeforeRestore = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool OpenTabNextToCurrent
    {
        get => Settings.OpenTabNextToCurrent;
        set
        {
            Settings.OpenTabNextToCurrent = value;
            SaveSettings();
        }
    }

    /// <summary>Culture code, e.g. "de", or <see cref="Localizer.Automatic"/></summary>
    public static string Language
    {
        get => Settings.Language;
        set
        {
            Settings.Language = value;
            SaveSettings();
        }
    }

    public static AppTheme Theme
    {
        get => Enum.TryParse<AppTheme>(Settings.Theme, out var theme) ? theme : AppTheme.Automatic;
        set
        {
            Settings.Theme = value.ToString();
            SaveSettings();
        }
    }

    public static bool SeparateWindowPerDesktop
    {
        get => Settings.SeparateWindowPerDesktop;
        set
        {
            Settings.SeparateWindowPerDesktop = value;
            SaveSettings();
        }
    }

    /// <summary>Always <see cref="TabSet.Count"/> sets, unused ones are empty. Assign the array to save changes.</summary>
    public static TabSet[] TabSets
    {
        get => Enumerable.Range(0, TabSet.Count)
            .Select(i => Settings.TabSets?.ElementAtOrDefault(i) ?? new TabSet())
            .ToArray();
        set
        {
            Settings.TabSets = value;
            SaveSettings();
        }
    }

    /// <summary>Number (1-10) of the set that is opened with File Explorer, 0 = none.</summary>
    public static int StartTabSet
    {
        get => Settings.StartTabSet;
        set
        {
            Settings.StartTabSet = value;
            SaveSettings();
        }
    }

    public static WindowRecord[]? ClosedWindows
    {
        get => Settings.ClosedWindows;
        set
        {
            Settings.ClosedWindows = value;
            SaveSettings();
        }
    }


    public static void SaveSettings()
    {
        // Settings are saved from the UI thread, the STA thread and timer threads.
        lock (SaveLock)
        {
            try
            {
                var json = JsonSerializer.Serialize(Settings);

                // Atomic write: never truncate settings.json in place. If the process is killed
                // mid-write (Windows shutdown), only the .tmp file is damaged (#136 / #122 / #94).
                using (var fs = new FileStream(TempFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(SettingsFilePath))
                    File.Replace(TempFilePath, SettingsFilePath, BackupFilePath, ignoreMetadataErrors: true);
                else
                    File.Move(TempFilePath, SettingsFilePath);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
            }
        }
    }
}

internal class AppSettings
{
    public bool MouseHook { get; set; }
    public bool KeyboardHook { get; set; } = true;
    public bool WindowHook { get; set; } = true;
    public bool ReuseTabs { get; set; } = true;
    public Size FormSize { get; set; } = new(852, 402);
    public bool SaveProfilesOnExit { get; set; } = true;
    public bool IsFirstRun { get; set; } = true;
    public bool IsTrayIconHidden { get; set; }
    public bool HaveThemeIssue { get; set; }
    public bool AutoUpdate { get; set; }
    public string HotKeyProfiles { get; set; } = Constants.DefaultHotKeyProfiles;
    public bool SaveClosedWindows { get; set; }
    public bool RestorePreviousWindows { get; set; }
    public bool AskBeforeRestore { get; set; } = true;
    public bool SeparateWindowPerDesktop { get; set; }
    public bool OpenTabNextToCurrent { get; set; }
    public string Language { get; set; } = Localizer.Automatic;
    public string Theme { get; set; } = nameof(AppTheme.Automatic);
    public TabSet[]? TabSets { get; set; }
    public int StartTabSet { get; set; }
    public WindowRecord[]? ClosedWindows { get; set; }
}