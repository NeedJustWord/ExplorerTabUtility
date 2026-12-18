using System;
using SHDocVw;
using System.Diagnostics;

namespace ExplorerTabUtility.Models;

public class WindowInfo
{
    public long CreatedAt { get; } = Stopwatch.GetTimestamp();
    public long CreatedTick { get; } = Environment.TickCount;
    public string? Location { get; set; }
    public string? Name { get; set; }
    public nint Handle { get; set; }
    /// <summary>Set to 1 once the closed tab was added to the history (OnQuit and the stale cleanup may both see it).</summary>
    public int ClosedRecorded;
    public DWebBrowserEvents2_OnQuitEventHandler? OnQuitHandler { get; set; }
    public DWebBrowserEvents2_NavigateComplete2EventHandler? OnNavigateHandler { get; set; }
}