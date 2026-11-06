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
        public long StartSeq, StartTick;
        public (int X, int Y) Cursor;
    }

    /// <summary>Marks the start of this call's screen probe (after <see cref="BeginCallLedger"/>, in the same flow).</summary>
    public void BeginCallProbe()
    {
        if (Ledger.Value is not { } c) return;
        (c.StartSeq, c.StartTick, c.Cursor) = (Changes.Seq, Environment.TickCount64, WindowService.CursorPos());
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

    void NoteActivation(ActivationPath p)
    {
        if (Ledger.Value?.Dist is { } d) d.NoteActivation(p); // activations outside a burst step are not a disturbance record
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
    }

    /// <summary>Moves the step's disturbance record into its journal entry; the next step starts a fresh one.</summary>
    void TakeStepLedger(Dictionary<string, object?> e)
    {
        if (Ledger.Value is not { Dist: { } d } c) return;
        d.FlashSeen = Ui.Flashes - c.FlashBase;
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
        e["win"] = c.Win;
        e["app"] = c.App;
        if (c.StartTick == 0) return;
        // With the user idle, any foreground change, topmost window or cursor move during the call was UCA's doing.
        var p = CallProbe.Of(Changes.Since(c.StartSeq), c.StartTick, Monitor.LastInputTick, c.Cursor, WindowService.CursorPos());
        if (!p.Quiet) return;
        if (p.Foreground > 0) e["fg_changes"] = p.Foreground;
        if (p.Topmost > 0) e["topmost_shown"] = p.Topmost;
        if (p.CursorMoved) e["cursor_moved"] = true;
    }
}
