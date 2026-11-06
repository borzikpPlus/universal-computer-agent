using System.Runtime.InteropServices;
using Microsoft.Win32;
using Uca.Core;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>
/// Reads where a window lives (<see cref="VirtualDesktops.Classify"/>). Read-only: nothing here moves windows or
/// switches desktops. The manager is asked only about shell-cloaked windows while two or more desktops exist.
/// </summary>
internal static class VirtualDesktopProbe
{
    [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(nint topLevelWindow, out int onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(nint topLevelWindow, out Guid desktopId);
    }

    [ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")]
    class VirtualDesktopManager { }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowW(string? cls, string? title);

    /// <summary>Explorer hung (by the taskbar's window): its desktop service would block every call.</summary>
    sealed record Layout(Guid[] Desktops, Guid Current, bool ExplorerHung, long At);

    static Layout? _layout;
    [ThreadStatic] static IVirtualDesktopManager? _manager; // one per thread: no cross-apartment calls

    const int TYPE_E_ELEMENTNOTFOUND = unchecked((int)0x8002802B); // the manager does not track the window

    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";
    static readonly int SessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;

    /// <summary>The desktop list and the current one, re-read at most every 250 ms (one List touches every window).</summary>
    static Layout Current()
    {
        var l = Volatile.Read(ref _layout);
        long now = Environment.TickCount64;
        if (l is not null && now - l.At < 250) return l;
        Guid[] ids = [];
        var cur = Guid.Empty;
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Key))
            {
                ids = VirtualDesktops.ParseIds(k?.GetValue("VirtualDesktopIDs") as byte[]);
                cur = VirtualDesktops.ParseId(k?.GetValue("CurrentVirtualDesktop") as byte[]);
            }
            if (cur == Guid.Empty && ids.Length > 1) // Windows 10 keeps the current desktop per logon session
            {
                using var s = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\{SessionId}\VirtualDesktops");
                cur = VirtualDesktops.ParseId(s?.GetValue("CurrentVirtualDesktop") as byte[]);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { }
        var tray = FindWindowW("Shell_TrayWnd", null);
        l = new Layout(ids, cur, tray != 0 && IsHungAppWindow(tray), now);
        Volatile.Write(ref _layout, l);
        return l;
    }

    /// <summary>The current virtual desktop, 1-based; 0 with one desktop or when it cannot be told.</summary>
    public static int CurrentDesk()
    {
        var l = Current();
        return l.Desktops.Length < 2 ? 0 : Array.IndexOf(l.Desktops, l.Current) + 1;
    }

    public static (DesktopPlace Place, int Desk) Place(nint h)
    {
        int? cloaked = DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int c, 4) == 0 ? c : null;
        if (cloaked != VirtualDesktops.CloakedShell) return VirtualDesktops.Classify(cloaked, [], Guid.Empty, null, null);
        var l = Current();
        // One desktop: nothing to ask. Explorer hung: no untimed call into it; "unknown", the cloak decides.
        if (l.Desktops.Length < 2 || l.ExplorerHung) return VirtualDesktops.Classify(cloaked, l.Desktops, l.Current, null, null);
        bool? onCurrent = null;
        Guid? desk = null;
        try
        {
            _manager ??= (IVirtualDesktopManager)new VirtualDesktopManager();
            int hr = _manager.IsWindowOnCurrentVirtualDesktop(h, out int on);
            if (hr == 0) onCurrent = on != 0;
            int hr2 = _manager.GetWindowDesktopId(h, out var id);
            if (hr2 == 0) desk = id;
            else if (hr2 == TYPE_E_ELEMENTNOTFOUND) desk = Guid.Empty; // not tracked: hidden shell UI, not another desktop
            // Any other failure (RPC_E_DISCONNECTED after an Explorer restart...): the next call makes a fresh manager.
            if (hr is not (0 or TYPE_E_ELEMENTNOTFOUND) || hr2 is not (0 or TYPE_E_ELEMENTNOTFOUND)) Drop();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { Drop(); } // "unknown": the cloak decides
        return VirtualDesktops.Classify(cloaked, l.Desktops, l.Current, onCurrent, desk);
    }

    static void Drop()
    {
        if (_manager is { } m && Marshal.IsComObject(m)) Marshal.ReleaseComObject(m);
        _manager = null;
    }
}
