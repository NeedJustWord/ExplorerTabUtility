using System;
using System.Reflection;
using System.Diagnostics;
using System.Windows.Media.Animation;
using System.Windows.Controls;
using System.Windows;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.UI.Views;

// ReSharper disable once RedundantExtendsListEntry
public partial class AboutView : UserControl
{
    public string Version
    {
        get
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version != null ? $"v{version.Major}.{version.Minor}.{version.Build}" : "v1.0.0";
        }
    }

    public AboutView()
    {
        InitializeComponent();
    }

    private void StarClickAnimation_Completed(object _, EventArgs __)
    {
        // Restart the continuous animation after the click animation is done
        var continuousStoryboard = FindName("ContinuousStarStoryboard") as BeginStoryboard;
        continuousStoryboard?.Storyboard?.Begin();
    }

    private void OpenDeveloperPage(object _, RoutedEventArgs __) => OpenUrl("https://github.com/w4po");
    private void OpenForkDeveloperPage(object _, RoutedEventArgs __) => OpenUrl("https://github.com/dmatrix68-boop");
    private void OpenProjectPage(object _, RoutedEventArgs __) => OpenUrl(Constants.ProjectUrl);

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore
        }
    }
}