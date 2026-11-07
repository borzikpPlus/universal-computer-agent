using System.Diagnostics;
using System.Text;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>One app S9 launches: how to start it, how to know its new window, and whether to end its process after.</summary>
/// <param name="IsIts">Process name and class name of a new top-level window: whether it is this launch's.</param>
/// <param name="Kill">End the started process instead of closing the window (UCA's own fixtures only).</param>
public sealed record LaunchCase(string Name, string File, string Args, Func<string, string, bool> IsIts, bool Kill = false);

/// <summary>
/// `uca dev launches` (spike S9): does an app launched from a background process (no burst, no hold) come in front by
/// itself, and where does its window end up? Before each launch a "user" window is put in front. For 4 s the foreground
/// and new windows are logged (global WinEvents); then the new window is closed. Each trial also records whose input was
/// last: UCA's own (the activation it just made) or someone else's (the user typing), since Windows grants the
/// foreground by that. Windows show: run it only while the user is away, or with them watching for the "user" case.
/// </summary>
public static class LaunchBench
{
    readonly record struct Trial(bool Found, bool TookFocus, bool FrontAtEnd, bool AboveUser, long WindowMs, bool OwnLast);

    public static string Run(WindowService windows, InputService input, nint user, IReadOnlyList<LaunchCase> cases, int trials)
    {
        var events = new List<(long T, uint Ev, nint Root)>();
        using var stop = new ManualResetEventSlim();
        var hookThread = new Thread(() =>
        {
            WinEventProc proc = (_, ev, hwnd, idObject, idChild, _, _) =>
            {
                if (hwnd == 0 || idObject != 0 || idChild != 0) return;
                var root = GetAncestor(hwnd, GA_ROOT);
                if (ev == EVENT_OBJECT_SHOW && root != hwnd) return; // top-level windows only
                lock (events) events.Add((Environment.TickCount64, ev, root));
            };
            var h1 = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, proc, 0, 0, WINEVENT_OUTOFCONTEXT);
            var h2 = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, 0, proc, 0, 0, WINEVENT_OUTOFCONTEXT);
            while (!stop.IsSet)
            {
                while (PeekMessageW(out var msg, 0, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessageW(ref msg); }
                Thread.Sleep(5);
            }
            UnhookWinEvent(h1);
            UnhookWinEvent(h2);
            GC.KeepAlive(proc);
        }) { IsBackground = true, Name = "launches-hooks" };
        hookThread.Start();
        Thread.Sleep(200);
        var sb = new StringBuilder($"foreground lock timeout {WindowService.ForegroundLockTimeout()} ms\n");
        try
        {
            foreach (var c in cases)
            {
                var results = new List<Trial>();
                for (int i = 0; i < trials; i++) results.Add(One(windows, input, user, c, events));
                sb.Append(Summary(c.Name, results));
            }
        }
        finally
        {
            stop.Set();
            hookThread.Join(2000);
        }
        return sb.ToString();
    }

    static Trial One(WindowService windows, InputService input, nint user, LaunchCase c, List<(long T, uint Ev, nint Root)> events)
    {
        try { windows.Activate(user, input); } catch (Uca.Core.UcaException) { }
        Thread.Sleep(400);
        var before = TopLevel();
        long sys = WindowService.LastInputTick();
        bool ownLast = sys <= InputService.LastOwnInputTick + 250;
        lock (events) events.Clear();
        long t0 = Environment.TickCount64;
        Process? p = null;
        try { p = Process.Start(new ProcessStartInfo(c.File, c.Args) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return default; }
        nint win = 0;
        long winMs = -1;
        bool tookFocus = false;
        while (Environment.TickCount64 - t0 < 4000)
        {
            Thread.Sleep(20);
            List<(long T, uint Ev, nint Root)> seen;
            lock (events) seen = [.. events];
            foreach (var (t, ev, root) in seen)
            {
                if (before.Contains(root) || !Its(c, root)) continue;
                if (win == 0) { win = root; winMs = t - t0; }
                if (ev == EVENT_SYSTEM_FOREGROUND) tookFocus = true;
            }
        }
        bool frontAtEnd = win != 0 && WindowService.Foreground() == win;
        bool above = win != 0 && Above(win, user);
        // Closed again: the fixture ends its own process; an app's window gets WM_CLOSE (its other windows stay).
        if (c.Kill)
        {
            try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        else if (win != 0) PostMessageW(win, WM_CLOSE, 0, 0);
        for (int k = 0; k < 50 && win != 0 && IsWindow(win); k++) Thread.Sleep(40);
        p?.Dispose();
        return new Trial(win != 0, tookFocus, frontAtEnd, above, winMs, ownLast);
    }

    static bool Its(LaunchCase c, nint root)
    {
        if (!IsWindowVisible(root)) return false;
        GetWindowThreadProcessId(root, out uint pid);
        string name;
        try { using var pr = Process.GetProcessById((int)pid); name = pr.ProcessName; }
        catch (ArgumentException) { return false; }
        return c.IsIts(name.ToLowerInvariant(), ClassName(root)) || c.IsIts(name.ToLowerInvariant(), "title:" + WindowText(root));
    }

    static HashSet<nint> TopLevel()
    {
        var set = new HashSet<nint>();
        EnumWindows((h, _) => { set.Add(h); return true; }, 0);
        return set;
    }

    /// <summary>Whether <paramref name="w"/> is above <paramref name="user"/> in the z-order.</summary>
    static bool Above(nint w, nint user)
    {
        for (nint p = GetWindow(user, GW_HWNDPREV); p != 0; p = GetWindow(p, GW_HWNDPREV))
            if (p == w) return true;
        return false;
    }

    static string Summary(string name, List<Trial> rs)
    {
        var sb = new StringBuilder();
        foreach (var own in new[] { true, false })
        {
            var g = rs.Where(r => r.OwnLast == own).ToList();
            if (g.Count == 0) continue;
            var found = g.Where(r => r.Found).ToList();
            var ms = found.Select(r => r.WindowMs).Order().ToList();
            sb.Append($"{name} ({(own ? "UCA's input last" : "someone else's input last")}): {g.Count} launches, window in {found.Count}" +
                      (found.Count > 0 ? $" (p50 {ms[ms.Count / 2]} ms)" : "") +
                      $"; took the focus {found.Count(r => r.TookFocus)}, in front at the end {found.Count(r => r.FrontAtEnd)}, " +
                      $"above the user's window {found.Count(r => r.AboveUser)}; behind {found.Count(r => !r.AboveUser && !r.FrontAtEnd)}\n");
        }
        return sb.ToString();
    }
}
