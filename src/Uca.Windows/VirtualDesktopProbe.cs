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

    sealed record Layout(Guid[] Desktops, Guid Current, long At);

    static Layout? _layout;
    [ThreadStatic] static IVirtualDesktopManager? _manager; // one per thread: no cross-apartment calls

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
        l = new Layout(ids, cur, now);
        Volatile.Write(ref _layout, l);
        return l;
    }

    public static (DesktopPlace Place, int Desk) Place(nint h)
    {
        int? cloaked = DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int c, 4) == 0 ? c : null;
        if (cloaked != VirtualDesktops.CloakedShell) return VirtualDesktops.Classify(cloaked, [], Guid.Empty, null, null);
        var l = Current();
        if (l.Desktops.Length < 2) return VirtualDesktops.Classify(cloaked, l.Desktops, l.Current, null, null);
        bool? onCurrent = null;
        Guid? desk = null;
        try
        {
            _manager ??= (IVirtualDesktopManager)new VirtualDesktopManager();
            if (_manager.IsWindowOnCurrentVirtualDesktop(h, out int on) == 0) onCurrent = on != 0;
            if (_manager.GetWindowDesktopId(h, out var id) == 0) desk = id;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { _manager = null; } // "unknown": the cloak decides
        return VirtualDesktops.Classify(cloaked, l.Desktops, l.Current, onCurrent, desk);
    }
}
