using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Uca.Core;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>Top-level windows: listing, stable ids (wN), activation, window ops, app launch.</summary>
public sealed class WindowService
{
    readonly Lock _idLock = new();
    // Started = the process start time (0 if unreadable): with HWND and PID it tells a long-lived (hidden) window from
    // a new one that got the same handle value and PID after a restart. Seen = listed while visible at least once: only
    // such windows are tracked once hidden (an observe all:true listing of a never-seen window adds to that answer only).
    readonly Dictionary<nint, (int Id, uint Pid, long Started, bool Seen)> _ids = [];
    readonly Dictionary<int, nint> _handles = [];
    int _nextId = 1;
    // Keyed by (PID, start time): a PID reused by a new process must not inherit the old one's name or elevation.
    readonly ReuseSafeCache<uint, (string Name, bool Elevated)> _procs = new(512);
    readonly uint _ownPid = (uint)Environment.ProcessId;

    public string IdOf(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        long started = StartTime(pid);
        bool visible = IsWindowVisible(hwnd);
        lock (_idLock)
        {
            if (_ids.TryGetValue(hwnd, out var e))
            {
                if (TrayWindows.SameWindow(e.Pid, e.Started, pid, started))
                {
                    if (visible && !e.Seen) { _ids[hwnd] = e with { Seen = true }; ScheduleSave(); }
                    return "w" + e.Id;
                }
                _handles.Remove(e.Id); // the handle value (and maybe the PID) was reused by a new window: the old wN is gone for good
            }
            int id = _nextId++;
            _ids[hwnd] = (id, pid, started, visible);
            _handles[id] = hwnd;
            ScheduleSave();
            return "w" + id;
        }
    }

    // Window ids survive daemon restarts (updates, crashes): sessions keep using the w-refs they already hold.
    string? _stateFile;
    System.Threading.Timer? _saveTimer;

    sealed record IdState(int Next, List<long[]> Ids);

    public void Persist(string file)
    {
        _stateFile = file;
        try
        {
            if (!File.Exists(file)) return;
            var st = System.Text.Json.JsonSerializer.Deserialize<IdState>(File.ReadAllText(file));
            if (st is null) return;
            lock (_idLock)
            {
                _nextId = Math.Max(_nextId, st.Next);
                foreach (var x in st.Ids)
                {
                    if (x is not { Length: >= 3 }) continue;
                    var h = (nint)x[0];
                    if (!IsWindow(h)) continue;
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid != (uint)x[1]) continue; // handle reused by another process: a different window
                    long now = StartTime(pid);
                    if (!TrayWindows.Restorable(x, pid, now, out bool seen)) continue; // the PID was reused too
                    _ids[h] = ((int)x[2], pid, now, seen);
                    _handles[(int)x[2]] = h;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { /* start fresh */ }
    }

    void ScheduleSave()
    {
        if (_stateFile is null) return;
        _saveTimer ??= new System.Threading.Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer.Change(1000, Timeout.Infinite);
    }

    void Save()
    {
        IdState st;
        lock (_idLock)
            st = new IdState(_nextId, _ids.Where(kv => IsWindow(kv.Key)).Select(kv => new long[] { kv.Key, kv.Value.Pid, kv.Value.Id, kv.Value.Started, kv.Value.Seen ? 1 : 0 }).ToList());
        try { File.WriteAllText(_stateFile!, System.Text.Json.JsonSerializer.Serialize(st)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // a timer thread: never crash the daemon
    }

    public nint HandleOf(string windowRef)
    {
        var r = Ref.Parse(windowRef);
        if (r.Scope != 'w') throw new UcaException(ErrorCodes.BadArgs, $"'{windowRef}' is not a window ref");
        nint h;
        uint pid;
        long started;
        lock (_idLock)
        {
            if (!_handles.TryGetValue(r.ScopeId, out h) || !_ids.TryGetValue(h, out var e) || e.Id != r.ScopeId)
                throw new UcaException(ErrorCodes.StaleRef, $"unknown window {r.ScopeRef}; call observe");
            (pid, started) = (e.Pid, e.Started);
        }
        if (!IsWindow(h)) throw new UcaException(ErrorCodes.StaleRef, $"window {r.ScopeRef} is closed");
        // Windows reuses handle values: after the window closed, the same number may name another app's window.
        GetWindowThreadProcessId(h, out uint now);
        if (now != pid) throw new UcaException(ErrorCodes.StaleRef, $"window {r.ScopeRef} is closed (its handle now belongs to another app); call observe");
        // A ref kept while its window is hidden may be used much later: the PID may have been reused as well.
        if (started != 0 && !TrayWindows.SameWindow(pid, started, now, StartTime(now)))
            throw new UcaException(ErrorCodes.StaleRef, $"window {r.ScopeRef} is closed (its app restarted); call observe");
        return h;
    }

    /// <summary>Monitors and the display-configuration version that capture refs are stamped with.</summary>
    public Displays Displays { get; } = new(EnumerateMonitors);

    static List<RawMonitor> EnumerateMonitors()
    {
        var list = new List<RawMonitor>(4);
        EnumDisplayMonitors(0, 0, (hm, _, _, _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(hm, ref mi)) return true;
            int dpi = GetDpiForMonitor(hm, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 ? (int)dx : 96;
            list.Add(new RawMonitor(ToRect(mi.rcMonitor), ToRect(mi.rcWork), dpi, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0));
            return true;
        }, 0);
        return list;
    }

    static Rect ToRect(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    /// <param name="all">Also visible windows that are not listed by default (tool windows, untitled, tiny).</param>
    /// <param name="hidden">Also windows hidden to the tray that are tracked (<see cref="TrayWindows.Tracked"/>).</param>
    /// <param name="unseen">With <paramref name="hidden"/>: also hidden app windows never seen visible (observe all:true).</param>
    public List<WindowInfo> List(bool all = false, bool hidden = false, bool unseen = false)
    {
        var handles = new List<nint>(128);
        EnumWindows((h, _) => { handles.Add(h); return true; }, 0);
        var fgRoot = GetAncestor(GetForegroundWindow(), GA_ROOT);
        var monitors = Displays.Current().Monitors;
        var result = new List<WindowInfo>(32);
        foreach (var h in handles)
        {
            (DesktopPlace Place, int Desk) place = default;
            if (IsWindowVisible(h) ? !IsCandidate(h, all, out place) : !hidden || !HiddenCandidate(h, unseen)) continue;
            var info = Describe(h, fgRoot, monitors, place);
            if (info is not null) result.Add(info);
        }
        return result;
    }

    bool IsCandidate(nint h, bool all, out (DesktopPlace Place, int Desk) place)
    {
        place = default;
        if (!IsWindowVisible(h)) return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == _ownPid) return false;
        if (!all && !Listable(h)) return false;
        // Cloaked windows stay dropped, except those on another virtual desktop: listed (and read), never acted on.
        // Asked last and once: for a shell-cloaked window it calls into Explorer.
        place = VirtualDesktopProbe.Place(h);
        return place.Place != DesktopPlace.Hidden;
    }

    bool HiddenCandidate(nint h, bool all)
    {
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == _ownPid) return false;
        // Known = its wN was minted or used while it was visible (an all:true listing alone does not count).
        bool known;
        uint ePid = 0;
        long eStarted = 0;
        lock (_idLock)
            if (known = _ids.TryGetValue(h, out var e) && e.Seen) (ePid, eStarted) = (e.Pid, e.Started);
        known = known && ePid == pid; // the cheap check first: no process handle for a reused window handle
        if (!known && !all) return false; // the cheap exit: hundreds of hidden windows, a few known ones
        // Same handle and PID after an app restart: a new window, tracked only once it is seen visible.
        known = known && TrayWindows.SameWindow(ePid, eStarted, pid, StartTime(pid));
        long style = GetWindowLongPtrW(h, GWL_STYLE), ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
        return TrayWindows.Tracked(known, all, GetWindow(h, GW_OWNER) != 0, GetWindowTextLengthW(h) > 0, (ex & WS_EX_TOOLWINDOW) != 0,
            (style & (WS_CAPTION | WS_MINIMIZEBOX)) != 0 || (ex & WS_EX_APPWINDOW) != 0, ClassName(h));
    }

    static long StartTime(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == 0) return 0;
        try { return GetProcessTimes(h, out long started, out _, out _, out _) ? started : 0; }
        finally { CloseHandle(h); }
    }

    bool Listable(nint h)
    {
        long ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
        var cls = ClassName(h);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        bool hasTitle = GetWindowTextLengthW(h) > 0;
        if ((ex & WS_EX_TOOLWINDOW) != 0 && cls != "#32768") return false;
        if (!hasTitle && cls != "#32768" && GetWindow(h, GW_OWNER) == 0) return false;
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, 16) == 0 && (r.Right - r.Left < 8 || r.Bottom - r.Top < 8))
            return false;
        return true;
    }

    public WindowInfo? Describe(nint h, nint fgRoot = 0, IReadOnlyList<MonitorInfo>? monitors = null, (DesktopPlace Place, int Desk)? known = null)
    {
        if (!IsWindow(h)) return null;
        GetWindowThreadProcessId(h, out uint pid);
        var (app, elevated) = ProcessInfo(pid);
        var cls = ClassName(h);
        if (app == "applicationframehost") app = HostedAppName(h) ?? app;
        long style = GetWindowLongPtrW(h, GWL_STYLE), ex = GetWindowLongPtrW(h, GWL_EXSTYLE);
        var owner = GetWindow(h, GW_OWNER);
        string kind = cls switch
        {
            "#32770" => "dialog",
            "#32768" => "menu",
            _ when owner != 0 && (style & WS_POPUP) != 0 && (style & WS_CAPTION) != 0 => "dialog",
            _ when owner != 0 => "popup",
            _ => "app",
        };
        var flags = WindowFlags.None;
        if (fgRoot == 0) fgRoot = GetAncestor(GetForegroundWindow(), GA_ROOT);
        if (h == fgRoot) flags |= WindowFlags.Foreground;
        if (IsIconic(h)) flags |= WindowFlags.Minimized;
        if (IsZoomed(h)) flags |= WindowFlags.Maximized;
        if (!IsWindowEnabled(h)) flags |= WindowFlags.Disabled;
        if (IsHungAppWindow(h)) flags |= WindowFlags.Hung;
        if (elevated) flags |= WindowFlags.Elevated;
        if ((ex & WS_EX_TOPMOST) != 0) flags |= WindowFlags.Topmost;
        bool hidden = !IsWindowVisible(h);
        if (hidden) flags |= WindowFlags.Hidden;
        // A hidden window is on no desktop: no cloak to ask Explorer about.
        var (place, desk) = known ?? (hidden ? (DesktopPlace.Current, 0) : VirtualDesktopProbe.Place(h));
        if (place == DesktopPlace.Other) flags |= WindowFlags.OtherDesktop;
        var bounds = Bounds(h);
        // Labelled only with 2+ monitors: a single-monitor desktop reads exactly as before.
        monitors ??= Displays.Current().Monitors;
        int monitor = monitors.Count >= 2 && (flags & (WindowFlags.Minimized | WindowFlags.Hidden)) == 0 ? Displays.MonitorOf(monitors, bounds)?.Number ?? 0 : 0;
        return new WindowInfo(IdOf(h), h, (int)pid, app, WindowText(h), cls, kind, bounds,
            owner != 0 && IsWindowVisible(owner) ? IdOf(owner) : null, flags, monitor) { Desktop = desk };
    }

    public static Rect Bounds(nint h)
    {
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, 16) != 0) GetWindowRect(h, out r);
        return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    /// <summary>The handle still names a window (minimized or not).</summary>
    public static bool Exists(nint h) => IsWindow(h);

    /// <summary>Where the window is right now; null when it is gone or minimized (nothing of it can be clicked).</summary>
    public static Rect? LiveBounds(nint h) => IsWindow(h) && !IsIconic(h) ? Bounds(h) : null;

    /// <summary>Restored rect of a (minimized) window in screen coordinates; null when the placement cannot be read.</summary>
    public Rect? RestoredBounds(nint h)
    {
        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(h, ref wp)) return null;
        var r = ToRect(wp.rcNormalPosition);
        return r.IsEmpty ? null : QuietRead.Restored(r, (wp.flags & WPF_RESTORETOMAXIMIZED) != 0, Displays.Current().Monitors);
    }

    /// <summary>A UWP frame still hosts its CoreWindow; Windows detaches it while the app is suspended (minimized).</summary>
    public static bool HostsCoreWindow(nint frame)
    {
        bool found = false;
        EnumChildWindows(frame, (c, _) => !(found = ClassName(c) == "Windows.UI.Core.CoreWindow"), 0);
        return found;
    }

    /// <summary>UWP apps live inside ApplicationFrameHost; report the real app (calculatorapp, systemsettings…).</summary>
    string? HostedAppName(nint frame)
    {
        string? found = null;
        EnumChildWindows(frame, (c, _) =>
        {
            if (ClassName(c) == "Windows.UI.Core.CoreWindow")
            {
                GetWindowThreadProcessId(c, out uint p);
                found = ProcessInfo(p).Name;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    public (string Name, bool Elevated) ProcessInfo(uint pid)
    {
        string name = "?";
        bool elevated = false;
        long started = 0;
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != 0)
        {
            try
            {
                if (GetProcessTimes(h, out started, out _, out _, out _) && _procs.TryGet(pid, started, out var cached)) return cached;
                var sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (QueryFullProcessImageNameW(h, 0, sb, ref size))
                    name = Path.GetFileNameWithoutExtension(sb.ToString()).ToLowerInvariant();
                if (OpenProcessToken(h, TOKEN_QUERY, out var tok))
                {
                    if (GetTokenInformation(tok, TokenElevation, out int el, 4, out _)) elevated = el != 0 && !SelfElevated;
                    CloseHandle(tok);
                }
                else elevated = !SelfElevated; // token unreadable from medium IL: treat as elevated
            }
            finally { CloseHandle(h); }
        }
        var v = (name, elevated);
        if (name != "?" && started != 0) _procs.Set(pid, started, v); // without a start time a reused PID could not be told apart
        return v;
    }

    static readonly bool SelfElevated =
        new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    /// <summary>
    /// The OS verdict (no message processing for ~5 s). A short WM_NULL probe gave false alarms: the app's UI thread
    /// is legitimately busy while it answers our own UI Automation requests.
    /// </summary>
    public bool IsHung(nint h) => IsHungAppWindow(h);

    public static nint WindowAt(int x, int y) => GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), GA_ROOT);

    /// <summary>
    /// <see cref="HitTest"/> facts for a real click at (x, y) on <paramref name="target"/>, taken right before the button
    /// goes down. Null when the click reaches it; else the error code and reason (<paramref name="name"/> names windows).
    /// </summary>
    const long ClickThrough = 0x80000 | 0x20; // WS_EX_LAYERED | WS_EX_TRANSPARENT

    public static (string Code, string Reason)? HitCheck(nint target, int x, int y, Func<nint, string> name)
    {
        target = GetAncestor(target, GA_ROOT) is var r and not 0 ? r : target;
        uint tid = GetWindowThreadProcessId(target, out _);
        bool Own(nint h)
        {
            if (h == 0) return false;
            for (nint o = h; o != 0; o = GetWindow(o, GW_OWNER))
                if (o == target) return true;
            return GetWindowThreadProcessId(h, out _) == tid; // its menus and popups
        }
        var root = WindowAt(x, y);
        nint cover = 0;
        for (nint h = GetWindow(target, GW_HWNDPREV); h != 0 && cover == 0; h = GetWindow(h, GW_HWNDPREV))
        {
            if (!IsWindowVisible(h) || IsIconic(h) || Own(h)) continue;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) continue;
            // Layered and transparent (a GPU or screen-dimmer overlay): input passes through it by design.
            if ((GetWindowLongPtrW(h, GWL_EXSTYLE) & ClickThrough) == ClickThrough) continue;
            if (Bounds(h).Contains(x, y)) cover = h;
        }
        var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        bool gui = tid != 0 && GetGUIThreadInfo(tid, ref gti);
        var cls = new StringBuilder(16);
        if (root != 0) GetClassNameW(root, cls, cls.Capacity);
        var facts = new HitTest.Facts(root, root != 0 && IsWindowEnabled(root), cover,
            MenuMode: gui && (gti.flags & (GUI_INMENUMODE | GUI_POPUPMENUMODE)) != 0,
            MenuAtPoint: cls.ToString() == "#32768",
            MoveSize: gui && (gti.flags & GUI_INMOVESIZE) != 0,
            // An open menu gives the capture to the window owning it, not to the menu at the point: only outside
            // menu mode does a capture elsewhere mean a press or drag in progress.
            ForeignCapture: gui && (gti.flags & (GUI_INMENUMODE | GUI_POPUPMENUMODE)) == 0
                && gti.hwndCapture != 0 && GetAncestor(gti.hwndCapture, GA_ROOT) != root);
        return HitTest.Decide(facts, Own, name);
    }

    /// <summary>Milliseconds since the last input of any kind (system-wide).</summary>
    public static long IdleMs()
    {
        var info = new LASTINPUTINFO { cbSize = 8 };
        return GetLastInputInfo(ref info) ? (uint)Environment.TickCount - info.dwTime : 0;
    }

    /// <summary>The system's last input (any process, any origin) on the TickCount64 timeline; long.MinValue if unknown.</summary>
    public static long LastInputTick()
    {
        var info = new LASTINPUTINFO { cbSize = 8 };
        // A failed call must not read as "input just now": the user would look active and every burst would wait.
        return GetLastInputInfo(ref info) ? Environment.TickCount64 - ((uint)Environment.TickCount - info.dwTime) : long.MinValue;
    }

    public static nint Foreground() => GetAncestor(GetForegroundWindow(), GA_ROOT);

    /// <summary>A window of UCA's own process (its tray host, the confirmation dialog): never a target, never the user's.</summary>
    public static bool IsOwn(nint h) => h != 0 && GetWindowThreadProcessId(h, out uint pid) != 0 && pid == (uint)Environment.ProcessId;

    public static bool IsVisible(nint h) => IsWindowVisible(h);

    public static bool IsMinimized(nint h) => IsIconic(h);

    public static bool IsTopmost(nint h) => (GetWindowLongPtrW(h, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    public static (int X, int Y) CursorPos() => GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);

    /// <summary>The process of a window (0 once it is gone).</summary>
    public static int PidOf(nint h)
    {
        GetWindowThreadProcessId(h, out uint pid);
        return (int)pid;
    }

    /// <summary>The current virtual desktop, 1-based; 0 with one desktop or when it cannot be told.</summary>
    public static int CurrentDesk() => VirtualDesktopProbe.CurrentDesk();

    /// <summary>
    /// The window Windows would activate after <paramref name="h"/>: the next visible, not minimized, not cloaked app
    /// window below it (not a tool window, not UCA's own); 0 when none.
    /// </summary>
    public static nint NextUsable(nint h)
    {
        for (nint w = GetWindow(h, 2 /* GW_HWNDNEXT */); w != 0; w = GetWindow(w, 2))
        {
            if (!IsWindowVisible(w) || IsIconic(w) || IsOwn(w) || GetWindow(w, GW_OWNER) != 0) continue;
            if ((GetWindowLongPtrW(w, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) continue;
            if (DwmGetWindowAttribute(w, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) continue;
            if (GetWindowTextLengthW(w) == 0) continue;
            return w;
        }
        return 0;
    }

    /// <summary>
    /// Whether the user's default desktop takes input now. False while locked or on a secure desktop (UAC,
    /// Ctrl+Alt+Del): OpenInputDesktop is denied from there, and SendInput would reach nothing.
    /// </summary>
    public static unsafe bool OnInputDesktop()
    {
        var d = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (d == 0) return false;
        try
        {
            char* name = stackalloc char[64];
            return GetUserObjectInformationW(d, UOI_NAME, name, 64 * sizeof(char), out _)
                && System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name).Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(d); }
    }

    public static bool ButtonsSwapped() => GetSystemMetrics(SM_SWAPBUTTON) != 0;

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    /// <summary>Windows' battery saver (energy saver) is on.</summary>
    public static bool BatterySaver() => GetSystemPowerStatus(out var s) && s.SystemStatusFlag == 1;

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    static long _notifAt = long.MinValue / 2; // never queried (MinValue itself would overflow the age check)
    static int _notif = (int)UserNotification.AcceptsNotifications;

    /// <summary>A full-screen game, video or presentation, or a screen saver (SHQueryUserNotificationState, cached 1 s).</summary>
    public static UserNotification Notification()
    {
        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _notifAt) >= 1000)
        {
            Volatile.Write(ref _notif, SHQueryUserNotificationState(out int s) == 0 ? s : (int)UserNotification.Unknown);
            Volatile.Write(ref _notifAt, now);
        }
        return (UserNotification)Volatile.Read(ref _notif);
    }

    /// <summary>
    /// A visible, uncloaked window through which the user enters text (on-screen or touch keyboard, voice typing, IME
    /// candidates), named by <see cref="Presence.InputHelperName"/>; null when there is none.
    /// </summary>
    public string? InputHelperVisible()
    {
        string? found = null;
        var screen = VirtualScreen();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return true;
            // Parked off-screen or collapsed while unused: not in the user's way.
            if (!GetWindowRect(h, out var r) || r.Right - r.Left < 8 || r.Bottom - r.Top < 8
                || r.Right <= screen.X || r.Left >= screen.X + screen.W || r.Bottom <= screen.Y || r.Top >= screen.Y + screen.H) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == _ownPid) return true;
            string cls = ClassName(h), app = ProcessInfo(pid).Name;
            // Named with what matched, so a misfire can be told from the message.
            found = Presence.InputHelperName(cls, app) is { } name ? $"{name} ({cls}, {app})" : null;
            return found is null;
        }, 0);
        return found;
    }

    /// <summary>The live SPI_GETFOREGROUNDLOCKTIMEOUT (ms), or -1: how long user input blocks other apps' focus grabs.</summary>
    public static long ForegroundLockTimeout() => SystemParametersInfoW(SPI_GETFOREGROUNDLOCKTIMEOUT, 0, out var ms, 0) ? ms : -1;

    /// <summary>
    /// The live SPI_GETACTIVEWINDOWTRACKING (focus follows the mouse). Unknown counts as on: a live cursor would then
    /// activate the windows it crosses, so the safe answer is to hold it.
    /// </summary>
    public static bool ActiveWindowTracking() => !SystemParametersInfoW(SPI_GETACTIVEWINDOWTRACKING, 0, out var on, 0) || on != 0;

    public static Rect VirtualScreen() => new(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));

    public static bool IsForeground(nint h) => GetAncestor(GetForegroundWindow(), GA_ROOT) == GetAncestor(h, GA_ROOT);

    /// <summary>Every <see cref="Activate"/> outcome, for the disturbance ledger (raised on the calling thread).</summary>
    public event Action<nint, ActivationPath>? Activated;

    /// <summary>Brings a window to the foreground despite the foreground lock; verifies the result.</summary>
    /// <returns>The step that worked (the costlier ones are the ones the user can notice).</returns>
    public ActivationPath Activate(nint h, InputService input)
    {
        var path = ActivateCore(h, input);
        Activated?.Invoke(h, path);
        if (path == ActivationPath.Fail)
            throw new UcaException(ErrorCodes.FocusLost, $"could not bring {IdOf(h)} to the foreground", retryable: true);
        return path;
    }

    readonly List<nint> _restored = [];

    /// <summary>Windows activation restored from minimized since the last call (a burst's wrap-up puts them back).</summary>
    public List<nint> TakeRestored()
    {
        lock (_restored)
        {
            var l = new List<nint>(_restored);
            _restored.Clear();
            return l;
        }
    }

    readonly List<(nint Window, nint Below)> _raised = [];

    /// <summary>
    /// Before a window is brought up: the nearest ordinary (not topmost) visible window above it, so a burst's wrap-up
    /// can put it back in its place and leave the user's stack of windows as it was.
    /// </summary>
    void RememberPlace(nint h)
    {
        if (IsForeground(h)) return;
        nint below = 0;
        for (nint p = GetWindow(h, GW_HWNDPREV); p != 0 && below == 0; p = GetWindow(p, GW_HWNDPREV))
            if (IsWindowVisible(p) && !IsIconic(p) && (GetWindowLongPtrW(p, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0 && !Owns(h, p)
                && !(DwmGetWindowAttribute(p, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0))
                below = p;
        lock (_raised) if (!_raised.Exists(r => r.Window == h)) _raised.Add((h, below));
    }

    /// <summary>The window is owned by <paramref name="owner"/>, directly or through other owned windows.</summary>
    static bool Owns(nint owner, nint w)
    {
        for (int i = 0; i < 16 && (w = GetWindow(w, GW_OWNER)) != 0; i++)
            if (w == owner) return true;
        return false;
    }

    /// <summary>Windows activation brought up since the last call, each with the window it was under.</summary>
    public List<(nint Window, nint Below)> TakeRaised()
    {
        lock (_raised)
        {
            var l = new List<(nint, nint)>(_raised);
            _raised.Clear();
            return l;
        }
    }

    /// <summary>Back under the window it was under, without activating anything (never into the topmost band).</summary>
    public static void PutBack(nint h, nint below)
    {
        if (below == 0 || !IsWindow(below) || (GetWindowLongPtrW(below, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0) return;
        SetWindowPos(h, below, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>The window is in front, or owns the window in front (its dialog).</summary>
    public static bool IsFrontOrOwnsFront(nint h)
    {
        var fg = GetForegroundWindow();
        return fg != 0 && (GetAncestor(fg, GA_ROOT) == h || GetAncestor(fg, GA_ROOTOWNER) == h);
    }

    /// <summary>The window takes input (false: a modal dialog of it is open).</summary>
    public static bool IsEnabled(nint h) => IsWindowEnabled(h);

    /// <summary>Back to the taskbar without taking the focus: a window UCA restored only to act on it.</summary>
    public static void Reminimize(nint h)
    {
        if (!IsIconic(h) && IsWindowVisible(h)) ShowWindow(h, SW_SHOWMINNOACTIVE);
    }

    ActivationPath ActivateCore(nint h, InputService input)
    {
        // UCA's hidden windows must never be restored or brought up (one taken for the user's would sit invisible in front).
        if (IsOwn(h)) return ActivationPath.Fail;
        RememberPlace(h);
        if (IsIconic(h))
        {
            ShowWindow(h, SW_RESTORE);
            lock (_restored) if (!_restored.Contains(h)) _restored.Add(h);
        }
        if (IsForeground(h)) return ActivationPath.None;
        var (plain, alt) = ActivationPlan.Choose(input.OwnsLastInput, ModifierDown());
        if (plain)
        {
            SetForegroundWindow(h);
            if (WaitForeground(h, 60)) return ActivationPath.Plain;
            StopFlash(h); // the refusal started a taskbar flash the user would see
        }

        // Holding Alt lifts the foreground lock (same mechanism Alt+Tab relies on). A lone Alt tap, though, puts the
        // window that gets its release into menu mode (Save As dialog: the next Enter opens the address bar instead
        // of saving). An unassigned key between down and up masks it (AutoHotkey's menu-mask key). Not when the user
        // already holds Alt (their own press is the one in effect), nor while they hold Shift, Ctrl or Win.
        if (alt)
        {
            input.KeyDownUp(0x12, down: true);
            try
            {
                Mask(input); // the window losing the foreground sees Alt+mask, not a lone Alt
                SetForegroundWindow(h);
                BringWindowToTop(h);
                // The release goes to the new foreground thread, which never saw the press: mask it there too, or
                // that window takes the release as an Alt tap (live: Save As then ignored the next Enter).
                if (WaitForeground(h, 60)) Mask(input);
            }
            finally { input.KeyDownUp(0x12, down: false); }
            if (WaitForeground(h, 250)) { StopFlash(h); return ActivationPath.Alt; }
        }

        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _), me = GetCurrentThreadId();
        if (AttachThreadInput(me, fgThread, true))
        {
            try { BringWindowToTop(h); SetForegroundWindow(h); }
            finally { AttachThreadInput(me, fgThread, false); }
        }
        StopFlash(h);
        return WaitForeground(h, 250) ? ActivationPath.Attach : ActivationPath.Fail;
    }

    static bool ModifierDown() =>
        InputService.IsDown(0x10) || InputService.IsDown(0x11) || InputService.IsDown(0x12) || InputService.IsDown(0x5B) || InputService.IsDown(0x5C);

    /// <summary>Unassigned virtual key (0xE8): pressing it means nothing to any app, but it breaks a lone Alt tap.</summary>
    const ushort MenuMaskKey = 0xE8;

    static void Mask(InputService input)
    {
        input.KeyDownUp(MenuMaskKey, down: true);
        input.KeyDownUp(MenuMaskKey, down: false);
    }

    /// <summary>
    /// Keeps the user's window above everything while another window takes keyboard focus behind it. Only ordinary
    /// app windows that are not topmost already; false = not pinned (the caller then has nothing to undo).
    /// </summary>
    public bool PinOnTop(nint h, WindowInfo w)
    {
        if (w is not { Kind: "app" or "dialog" } || w.ClassName is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            || w.Has(WindowFlags.Topmost) || w.Has(WindowFlags.Minimized) || w.Has(WindowFlags.Elevated)) return false;
        return SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void Unpin(nint h) => SetWindowPos(h, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    public static void Raise(nint h) => BringWindowToTop(h);

    /// <summary>
    /// Makes a window's own process see it as moved without changing what the user sees: Chromium recomputes whether
    /// its window is covered on such events, not on a change of z-order made by another process. step 0: a frame
    /// change in place; step 1: one pixel right and back (a maximized or minimized window is left alone).
    /// </summary>
    public static void Nudge(nint h, int step)
    {
        const uint SWP_FRAMECHANGED = 0x20;
        if (step == 0) { SetWindowPos(h, 0, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED); return; }
        if (IsIconic(h) || IsZoomed(h) || !GetWindowRect(h, out var r)) return;
        SetWindowPos(h, 0, r.Left + 1, r.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        SetWindowPos(h, 0, r.Left, r.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    static bool WaitForeground(nint h, int ms)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            if (IsForeground(h)) return true;
            Thread.Sleep(10);
        } while (sw.ElapsedMilliseconds < ms);
        return IsForeground(h);
    }

    public void WindowOp(nint h, string op, int? x, int? y, int? w, int? hgt)
    {
        switch (op)
        {
            case "minimize": ShowWindow(h, SW_SHOWMINNOACTIVE); break; // never pulls focus away from the user
            case "maximize": ShowWindow(h, SW_MAXIMIZE); break;
            case "restore": ShowWindow(h, SW_SHOWNOACTIVATE); break;
            case "close": PostMessageW(h, WM_CLOSE, 0, 0); break;
            case "move" or "resize":
            {
                // SetWindowPos works on the outer rect; DWM frame bounds exclude the invisible resize border.
                GetWindowRect(h, out var outer);
                var vis = Bounds(h);
                int dl = vis.X - outer.Left, dt = vis.Y - outer.Top;
                int dr = outer.Right - vis.Right, db = outer.Bottom - vis.Bottom;
                if (IsZoomed(h) || IsIconic(h)) ShowWindow(h, SW_RESTORE);
                int nx = (x ?? vis.X) - dl, ny = (y ?? vis.Y) - dt;
                int nw = (w ?? vis.W) + dl + dr, nh = (hgt ?? vis.H) + dt + db;
                SetWindowPos(h, 0, nx, ny, nw, nh, SWP_NOZORDER | SWP_NOACTIVATE);
                break;
            }
            default: throw new UcaException(ErrorCodes.BadArgs, $"unknown window op '{op}' (minimize|maximize|restore|close|move|resize)");
        }
    }

    // ---- Launch ------------------------------------------------------------------------------------------------

    List<(string Name, string Path)>? _apps;
    DateTime _appsAt;

    /// <summary>Start menu apps (Win32 + UWP) as Explorer sees them in shell:AppsFolder.</summary>
    public List<(string Name, string Path)> InstalledApps(bool refresh = false)
    {
        if (_apps is not null && !refresh && DateTime.UtcNow - _appsAt < TimeSpan.FromMinutes(10)) return _apps;
        List<(string, string)>? done = null;
        var t = new Thread(() =>
        {
            // An exception on this raw thread would end the daemon (Explorer restarting, shell not running).
            try
            {
                var list = new List<(string, string)>();
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null) return;
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                foreach (dynamic item in folder.Items())
                    list.Add(((string)item.Name, (string)item.Path));
                Volatile.Write(ref done, list);
            }
            catch (Exception) { /* no Start-menu names this time: paths and PATH commands still work */ }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        // A slow shell keeps filling its own list after we give up: never hand that list out or cache it.
        if (!t.Join(TimeSpan.FromSeconds(10)) || Volatile.Read(ref done) is not { } apps) return _apps ?? [];
        _apps = apps;
        _appsAt = DateTime.UtcNow;
        return apps;
    }

    /// <summary>
    /// What launching <paramref name="app"/> will start (path, PATH command, Start-menu display name or AUMID). Called
    /// outside bursts: the Start-menu enumeration can take seconds, and the risk gate must judge this same plan.
    /// </summary>
    public LaunchPlan ResolveLaunch(string app, string? args) =>
        LaunchResolver.Resolve(app, args, () => InstalledApps(), ResolveOnPath, p => File.Exists(p) ? Path.GetFullPath(p) : null);

    /// <summary>
    /// Starts a resolved plan, then waits for a new (or newly focused) top-level window. Returns null if nothing showed
    /// up within the timeout, or once <paramref name="keepWaiting"/> says the burst's shield cannot hold any longer.
    /// </summary>
    public WindowInfo? Launch(LaunchPlan plan, int timeoutMs, Func<bool>? keepWaiting = null)
    {
        var before = new HashSet<long>(List().Select(w => w.Handle));
        var fgBefore = GetForegroundWindow();
        var expectedName = plan.App;
        if (plan.AppsFolder)
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{plan.Target}") { UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo(plan.Target, plan.Args ?? "") { UseShellExecute = true });

        var sw = Stopwatch.StartNew();
        WindowInfo? fallback = null;
        while (sw.ElapsedMilliseconds < timeoutMs && keepWaiting?.Invoke() != false)
        {
            Thread.Sleep(50);
            var now = List();
            var fresh = now.Where(w => !before.Contains(w.Handle)).ToList();
            var best = fresh.FirstOrDefault(w => w.App == expectedName) ?? fresh.FirstOrDefault(w => w.Kind == "app");
            if (best is not null) return WaitTitled(best);
            var fg = GetForegroundWindow();
            if (fg != fgBefore && fg != 0)
                fallback = now.FirstOrDefault(w => w.Handle == GetAncestor(fg, GA_ROOT));
            if (fallback is not null && sw.ElapsedMilliseconds > 1500) return fallback; // single-instance app re-focused
        }
        return fallback;
    }

    WindowInfo WaitTitled(WindowInfo w)
    {
        // Fresh windows often get their title a few ms after showing.
        for (int i = 0; i < 20 && string.IsNullOrEmpty(w.Title); i++)
        {
            Thread.Sleep(25);
            w = Describe((nint)w.Handle) ?? w;
        }
        return w;
    }

    /// <summary>The file a bare command name starts (PATH + PATHEXT, as the shell resolves it), or null.</summary>
    public static string? ResolveOnPath(string cmd)
    {
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';');
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var p = Path.Combine(dir.Trim(), cmd + ext.ToLowerInvariant());
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }
}
