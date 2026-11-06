using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// The disturbance and latency ledger: what each step cost the user and what each call cost, as numbers and enums in
/// the journal (never text). State lives per tool call (an async-local), so parallel calls never mix their numbers.
/// </summary>
public sealed partial class Agent
{
    sealed class CallLedger
    {
        public DisturbanceRecord? Dist;
        public int FlashBase;
        public WaitStats? Wait;
        public string? Win, App;
        // P0.T3b: where the call started, to tell what it changed on the screen by itself.
        public long StartSeq, StartTick, StartsBefore;
        public bool Alone;
        public (int X, int Y) Cursor;
        /// <summary>Processes whose windows this call worked on.</summary>
        public readonly HashSet<int> Pids = [];
        /// <summary>Windows this call tried to bring to the front (targets, and the user's on give-back).</summary>
        public readonly HashSet<long> Activated = [];
        /// <summary>P2.T19: bursts this call opened (each one focus flip and give-back) and steps that joined an open one.</summary>
        public int Flips, Merged;
        /// <summary>Windows a fresh view was given for in this call (P1.T8: once each).</summary>
        public readonly HashSet<nint> Viewed = [];
    }

    /// <summary>Processes this call works on without a window of theirs in hand (a browser, for input into a tab).</summary>
    static void NotePids(IEnumerable<int> pids)
    {
        if (Ledger.Value is { } c) c.Pids.UnionWith(pids);
    }

    /// <summary>False when this tool call already showed a fresh view of the window (true outside a call).</summary>
    static bool NoteViewed(nint hwnd) => Ledger.Value is not { } c || c.Viewed.Add(hwnd);

    /// <summary>Marks the start of this call's screen probe (after <see cref="BeginCallLedger"/>, in the same flow).</summary>
    public void BeginCallProbe()
    {
        if (Ledger.Value is not { } c) return;
        (c.StartSeq, c.StartTick, c.Cursor) = (Changes.Seq, Environment.TickCount64, WindowService.CursorPos());
        // Before this call's CallStarted: no other call may run now, nor start until this one ends.
        (c.StartsBefore, c.Alone) = (Interlocked.Read(ref _callStarts), Volatile.Read(ref _callsInFlight) == 0);
    }

    static readonly AsyncLocal<CallLedger?> Ledger = new();

    /// <summary>Starts this call's ledger; must run in the call's own async flow before any work (see McpTools.Call).</summary>
    public static void BeginCallLedger() => Ledger.Value = new CallLedger();

    /// <summary>The current step's record, started on its first burst. Outside a tool call (dev commands) a throwaway one.</summary>
    DisturbanceRecord Dist()
    {
        if (Ledger.Value is not { } c) return new DisturbanceRecord();
        if (c.Dist is null)
        {
            c.Dist = new DisturbanceRecord();
            c.FlashBase = Ui.Flashes;
        }
        return c.Dist;
    }

    void NoteActivation(nint h, ActivationPath p)
    {
        if (Ledger.Value is not { } c) return;
        c.Activated.Add(h);
        c.Dist?.NoteActivation(p); // activations outside a burst step are not a disturbance record
    }

    void NoteWait(WaitStats w)
    {
        if (Ledger.Value is not { } c) return;
        if (c.Wait is null) c.Wait = w;
        else c.Wait.Add(w);
    }

    /// <summary>The window this call worked on, for per-app cost in the report (ref and process name only).</summary>
    static void NoteWindow(WindowInfo? w)
    {
        if (w is null || Ledger.Value is not { } c) return;
        c.Win = w.Id;
        c.App = w.App;
        c.Pids.Add(w.Pid);
    }

    /// <summary>Moves the step's disturbance record into its journal entry; the next step starts a fresh one.</summary>
    void TakeStepLedger(Dictionary<string, object?> e)
    {
        if (Ledger.Value is not { Dist: { } d } c) return;
        var (now, flashed) = Ui.FlashedSince(c.FlashBase);
        d.FlashSeen = now - c.FlashBase;
        if (d.FlashSeen > 0)
            d.FlashOurs = DisturbanceRecord.Ours(flashed.Select(h => (long)h), c.Activated, c.Pids,
                h => WindowService.PidOf((nint)h), h => WindowService.IsOwn((nint)h));
        d.WriteTo(e);
        c.Dist = null;
    }

    /// <summary>What is left for the call entry: waits, the window worked on, and bursts no step logged.</summary>
    public void TakeCallLedger(Dictionary<string, object?> e)
    {
        if (Ledger.Value is not { } c) return;
        TakeStepLedger(e);
        c.Wait?.WriteTo(e);
        c.Wait = null;
        if (c.Flips + c.Merged > 0) (e["flips"], e["merged"]) = (c.Flips, c.Merged);
        e["win"] = c.Win;
        e["app"] = c.App;
        if (c.StartTick == 0) return;
        // A call that ran alongside another (subagents, parallel reads, another session) cannot tell whose changes these were.
        if (!c.Alone || Interlocked.Read(ref _callStarts) != c.StartsBefore + 1) return;
        // With the user idle, a foreground change or a topmost window of a process this call worked on, or a cursor
        // move, was UCA's doing.
        var p = CallProbe.Of(Changes.Since(c.StartSeq), c.StartTick, Monitor.LastInputTick, c.Cursor, WindowService.CursorPos(), c.Pids);
        if (!p.Quiet) return;
        if (p.Foreground > 0) e["fg_changes"] = p.Foreground;
        if (p.Topmost > 0) e["topmost_shown"] = p.Topmost;
        if (p.CursorMoved) e["cursor_moved"] = true;
    }
}
