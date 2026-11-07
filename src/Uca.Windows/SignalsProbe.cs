using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Uca.Core;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>
/// `uca dev signals` (spike S5, read-only, nothing shown or typed): for one window of any app, which of its changes
/// arrive as a signal UCA could wake on, per window state. Process-scoped WinEvents and UI Automation events (structure,
/// name/value, text, live region, notification) are logged on threads of their own while the window is polled; a poll
/// whose content differs from the previous one is a change (<see cref="SignalCoverage"/>). The poll period adapts to the
/// read's cost (3× it, at least 250 ms), so a big tree is not read back to back.
/// </summary>
public static class SignalsProbe
{
    static readonly uint[] WinEvents =
    [
        EVENT_OBJECT_CREATE, EVENT_OBJECT_DESTROY, EVENT_OBJECT_SHOW, EVENT_OBJECT_HIDE, EVENT_OBJECT_REORDER,
        EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_VALUECHANGE, EVENT_OBJECT_STATECHANGE, EVENT_OBJECT_LIVEREGIONCHANGED,
        0x8014, // EVENT_OBJECT_TEXTSELECTIONCHANGED
        0x8015, // EVENT_OBJECT_CONTENTSCROLLED
    ];

    const int UIA_Text_TextChangedEventId = 20015, UIA_LiveRegionChangedEventId = 20024;
    const int UIA_NamePropertyId = 30005, UIA_ValueValuePropertyId = 30045;

    public static string Run(UiaService uia, nint hwnd, int pid, int seconds)
    {
        var winTicks = new List<long>();
        var uiaTicks = new List<long>();
        using var stop = new ManualResetEventSlim();
        int winHooks = 0;
        string uiaState = "";

        var winThread = new Thread(() =>
        {
            WinEventProc proc = (_, _, _, _, _, _, _) => { lock (winTicks) winTicks.Add(Environment.TickCount64); };
            var hooks = WinEvents.Select(ev => SetWinEventHook(ev, ev, 0, proc, (uint)pid, 0, WINEVENT_OUTOFCONTEXT)).ToList();
            winHooks = hooks.Count(h => h != 0);
            while (!stop.IsSet)
            {
                while (PeekMessageW(out var msg, 0, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessageW(ref msg); }
                Thread.Sleep(5);
            }
            foreach (var h in hooks) UnhookWinEvent(h);
            GC.KeepAlive(proc);
        }) { IsBackground = true, Name = "signals-winevent" };

        // UI Automation event handlers are called on UIA's own threads; registration from an MTA thread of its own.
        var uiaThread = new Thread(() =>
        {
            IUIAutomation? auto = null;
            try
            {
                auto = new CUIAutomation8();
                var root = auto.ElementFromHandle(hwnd);
                var sink = new Sink(uiaTicks);
                var parts = new List<string>();
                void Try(string what, Action add)
                {
                    try { add(); parts.Add(what); }
                    catch (COMException ex) { parts.Add($"{what} failed 0x{ex.HResult:X8}"); }
                }
                Try("structure", () => auto.AddStructureChangedEventHandler(root, TreeScope.TreeScope_Subtree, null, sink));
                Try("name/value", () => auto.AddPropertyChangedEventHandler(root, TreeScope.TreeScope_Subtree, null, sink, [UIA_NamePropertyId, UIA_ValueValuePropertyId]));
                Try("text", () => auto.AddAutomationEventHandler(UIA_Text_TextChangedEventId, root, TreeScope.TreeScope_Subtree, null, sink));
                Try("live region", () => auto.AddAutomationEventHandler(UIA_LiveRegionChangedEventId, root, TreeScope.TreeScope_Subtree, null, sink));
                if (auto is IUIAutomation5 a5) Try("notification", () => a5.AddNotificationEventHandler(root, TreeScope.TreeScope_Subtree, null, sink));
                uiaState = string.Join(", ", parts);
                stop.Wait();
            }
            catch (COMException ex) { uiaState = $"UI Automation events unavailable (0x{ex.HResult:X8})"; }
            finally
            {
                try { auto?.RemoveAllEventHandlers(); } catch (COMException) { }
            }
        }) { IsBackground = true, Name = "signals-uia" };
        uiaThread.SetApartmentState(ApartmentState.MTA);
        winThread.Start();
        uiaThread.Start();

        var polls = new List<SignalPoll>();
        long until = Environment.TickCount64 + seconds * 1000L, prev = 0;
        Thread.Sleep(500); // the hooks and handlers in place before the first poll
        while (Environment.TickCount64 < until)
        {
            long t0 = Environment.TickCount64;
            long print;
            try { print = SignalCoverage.Fingerprint(uia.Snapshot(hwnd)); }
            catch (UcaException) { print = prev; } // a busy or closed window: no change seen
            long t1 = Environment.TickCount64;
            polls.Add(new SignalPoll(t0, t1, polls.Count > 0 && print != prev, State(hwnd)));
            prev = print;
            long wait = Math.Max(250, 3 * (t1 - t0)) - (Environment.TickCount64 - t0);
            if (wait > 0) Thread.Sleep((int)Math.Min(wait, Math.Max(0, until - Environment.TickCount64)));
        }
        stop.Set();
        winThread.Join(2000);
        uiaThread.Join(5000);
        List<long> w, u;
        lock (winTicks) w = [.. winTicks];
        lock (uiaTicks) u = [.. uiaTicks];
        return $"WinEvents: {winHooks}/{WinEvents.Length} hooks; UI Automation: {uiaState}\n" +
               SignalCoverage.Report(polls, new Dictionary<string, IReadOnlyList<long>> { ["winevent"] = w, ["uia"] = u });
    }

    /// <summary>The window's state for this poll: in front, visible at its centre, covered there, minimized, hidden, elsewhere.</summary>
    static SignalState State(nint hwnd)
    {
        if (!IsWindowVisible(hwnd)) return SignalState.Hidden;
        if (IsIconic(hwnd)) return SignalState.Minimized;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return SignalState.OtherDesktop;
        if (WindowService.IsForeground(hwnd)) return SignalState.Front;
        if (!GetWindowRect(hwnd, out var r)) return SignalState.Covered;
        return WindowService.WindowAt((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2) == hwnd ? SignalState.Visible : SignalState.Covered;
    }

    [ComVisible(true)]
    sealed class Sink(List<long> ticks) : IUIAutomationStructureChangedEventHandler, IUIAutomationPropertyChangedEventHandler,
        IUIAutomationEventHandler, IUIAutomationNotificationEventHandler
    {
        void Note() { lock (ticks) ticks.Add(Environment.TickCount64); }
        public void HandleStructureChangedEvent(IUIAutomationElement sender, StructureChangeType changeType, int[] runtimeId) => Note();
        public void HandlePropertyChangedEvent(IUIAutomationElement sender, int propertyId, object newValue) => Note();
        public void HandleAutomationEvent(IUIAutomationElement sender, int eventId) => Note();
        public void HandleNotificationEvent(IUIAutomationElement sender, NotificationKind NotificationKind, NotificationProcessing NotificationProcessing,
            string displayString, string activityId) => Note();
    }
}
