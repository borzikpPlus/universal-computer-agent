using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>
/// `uca dev elements` (P1.T19, read-only, nothing shown): the element WinEvents the daemon watches for a process,
/// counted for a few seconds on a thread of its own, and how many the client-object filter keeps.
/// </summary>
public static class ElementEventsProbe
{
    public static string Run(int pid, int seconds)
    {
        var counts = new Dictionary<uint, (int All, int Client)>();
        int installed = 0;
        var t = new Thread(() =>
        {
            WinEventProc proc = (_, ev, _, idObject, _, _, _) =>
            {
                var (a, c) = counts.GetValueOrDefault(ev);
                counts[ev] = (a + 1, c + (idObject == OBJID_CLIENT ? 1 : 0));
            };
            uint[] evs = [EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_VALUECHANGE, EVENT_OBJECT_REORDER, EVENT_OBJECT_STATECHANGE, EVENT_OBJECT_LIVEREGIONCHANGED];
            var hooks = evs.Select(ev => SetWinEventHook(ev, ev, 0, proc, (uint)pid, 0, WINEVENT_OUTOFCONTEXT)).ToList();
            installed = hooks.Count(h => h != 0);
            var until = Environment.TickCount64 + seconds * 1000L;
            while (Environment.TickCount64 < until)
            {
                while (PeekMessageW(out var msg, 0, 0, 0, 1)) { TranslateMessage(ref msg); DispatchMessageW(ref msg); }
                Thread.Sleep(10);
            }
            foreach (var h in hooks) UnhookWinEvent(h);
            GC.KeepAlive(proc);
        }) { IsBackground = true };
        t.Start();
        t.Join();
        var sb = new System.Text.StringBuilder($"{installed}/5 hooks, {seconds} s:\n");
        foreach (var (ev, (a, c)) in counts.OrderBy(kv => kv.Key)) sb.Append($"  0x{ev:X4}: {a} events, {c} on the client object\n");
        if (counts.Count == 0) sb.Append("  no events (nothing changed in it meanwhile?)\n");
        return sb.ToString();
    }
}
