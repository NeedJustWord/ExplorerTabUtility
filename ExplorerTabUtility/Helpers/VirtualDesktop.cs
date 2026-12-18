using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ExplorerTabUtility.Interop;

namespace ExplorerTabUtility.Helpers;

internal static class VirtualDesktop
{
    private static readonly Guid ManagerClsid = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    /// <summary>
    /// Whether the window is on the virtual desktop the user is looking at.
    /// If Windows cannot tell, the answer is true, so tabs behave as without virtual desktops.
    /// </summary>
    public static bool IsOnCurrentDesktop(nint window)
    {
        IVirtualDesktopManager? manager = null;
        try
        {
            // Not cached: callers run on different threads, and the object does not survive an explorer.exe restart
            manager = (IVirtualDesktopManager?)Activator.CreateInstance(Type.GetTypeFromCLSID(ManagerClsid)!);
            return manager == null || manager.IsWindowOnCurrentVirtualDesktop(window, out var onCurrent) != 0 || onCurrent;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Virtual desktop lookup failed: {ex.Message}");
            return true;
        }
        finally
        {
            if (manager != null) Marshal.ReleaseComObject(manager);
        }
    }
}
