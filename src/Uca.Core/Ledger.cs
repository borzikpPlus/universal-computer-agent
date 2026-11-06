namespace Uca.Core;

/// <summary>How visible a burst is to the user, least to most; a step reports the most visible one it ran.</summary>
public enum BurstTier : byte
{
    None,
    /// <summary>A background pattern action: keys held, nothing should move on screen.</summary>
    Quiet,
    /// <summary>Keyboard burst: the target takes focus behind the user's pinned window.</summary>
    Keys,
    /// <summary>A covered window read in front for a moment.</summary>
    Peek,
    /// <summary>The target in front: real mouse, launch, window ops, or a keyboard burst that needed the mouse.</summary>
    Front,
}

/// <summary>Which step of <c>WindowService.Activate</c> got the window to the foreground, cheapest first.</summary>
public enum ActivationPath : byte
{
    /// <summary>Already in front: nothing done.</summary>
    None,
    /// <summary>A plain SetForegroundWindow.</summary>
    Plain,
    /// <summary>With Alt held (lifts the foreground lock; may trigger menu mode).</summary>
    Alt,
    /// <summary>With AttachThreadInput to the foreground thread.</summary>
    Attach,
    /// <summary>Nothing worked.</summary>
    Fail,
}

/// <summary>
/// What a step cost the user, as numbers and enums only: never text, titles or keystrokes. Filled by the bursts of one
/// step (a step may run several, e.g. a half-applied SetValue undone and then typed), journaled with the step.
/// </summary>
public sealed class DisturbanceRecord
{
    /// <summary>Every key <see cref="WriteTo"/> writes, in order: the journal schema, kept stable for the report.</summary>
    public static readonly string[] Keys =
    [
        "tier", "bursts", "idle_wait_ms", "hold_ms", "shield", "held", "replayed", "dropped_keys", "dropped_mouse", "overflow",
        "act_path", "activations", "flash_seen", "flash_ours", "giveback_ms", "giveback_ok", "peek", "cursor_restored", "clipboard_swap",
    ];

    public BurstTier Tier { get; private set; }
    public int Bursts { get; private set; }
    public long IdleWaitMs { get; set; }
    public long HoldMs { get; private set; }
    /// <summary>All if any burst held the mouse too; KeysOnly if all held keys only; null without a shield.</summary>
    public ShieldMode? Shield { get; private set; }
    public int Held { get; private set; }
    public int Replayed { get; private set; }
    /// <summary>Held key/button presses not replayed (their window could not be given back): lost to the user.</summary>
    public int DroppedKeys { get; private set; }
    public int DroppedMouse { get; private set; }
    /// <summary>Events beyond the shield's buffer: neither kept nor let through.</summary>
    public int Overflow { get; private set; }
    /// <summary>The costliest activation path of the step (Fail beats Attach beats Alt...); null if nothing was activated.</summary>
    public ActivationPath? ActPath { get; private set; }
    public int Activations { get; private set; }
    /// <summary>
    /// Taskbar flashes (HSHELL_FLASH) from any app while the step ran: other apps' notifications and parallel calls
    /// count too. <see cref="FlashOurs"/> is the part UCA caused.
    /// </summary>
    public int FlashSeen { get; set; }
    /// <summary>
    /// Of <see cref="FlashSeen"/>, the flashes of a window UCA tried to bring to the front in the call so far (a refused
    /// focus request: the target, or the user's window on give-back) or of a window of an app the call worked on (its own
    /// request from behind, a launched app's first window). An upper bound: unrelated notifications of those apps count
    /// too, the user's own app included (a messenger they were in). UCA's own windows are left out: the confirmation
    /// dialog asks for attention on purpose.
    /// </summary>
    public int FlashOurs { get; set; }

    /// <summary>How many of the flashed windows count for <see cref="FlashOurs"/>.</summary>
    public static int Ours(IEnumerable<long> flashed, IReadOnlySet<long> activated, IReadOnlySet<int> pids, Func<long, int> pidOf, Func<long, bool> isOwn) =>
        flashed.Count(h => h != 0 && !isOwn(h) && (activated.Contains(h) || pids.Contains(pidOf(h))));
    public long GiveBackMs { get; private set; }
    /// <summary>Whether every give-back left the user's window in front; null if none was needed.</summary>
    public bool? GiveBackOk { get; private set; }
    public int Peek { get; private set; }
    /// <summary>Whether the cursor ended where the user left it; null if no burst moved it.</summary>
    public bool? CursorRestored { get; private set; }
    public bool ClipboardSwap { get; set; }

    public void BeginBurst(BurstTier tier)
    {
        Bursts++;
        Raise(tier);
        if (tier == BurstTier.Peek) Peek++;
    }

    /// <summary>A keyboard burst that needed the real mouse: the target came to the front after all.</summary>
    public void Raise(BurstTier tier) { if (tier > Tier) Tier = tier; }

    /// <summary>One shield ended: what was held, what went back to the user, what was lost (non-release events only).</summary>
    public void NoteShield(ShieldMode mode, long holdMs, ShieldResult r, IReadOnlyList<RawInput> replayed)
    {
        Shield = Shield is { } prev && prev > mode ? prev : mode; // the strongest shield of the step (weakest first)
        HoldMs += Math.Max(0, holdMs);
        Held += r.Held.Count;
        Replayed += replayed.Count;
        Overflow += r.OverflowDropped;
        // ForReplay keeps everything or only the releases: when it filtered, every press it left out is a lost one.
        if (replayed.Count < r.Held.Count)
            foreach (var e in r.Held)
            {
                if (e.IsRelease) continue;
                if (e.Keyboard) DroppedKeys++;
                else DroppedMouse++;
            }
    }

    public void NoteActivation(ActivationPath p)
    {
        Activations++;
        if (ActPath is null || p > ActPath) ActPath = p;
    }

    public void NoteGiveBack(long ms, bool ok)
    {
        GiveBackMs += Math.Max(0, ms);
        GiveBackOk = (GiveBackOk ?? true) && ok;
    }

    public void NoteCursor(bool restored) => CursorRestored = (CursorRestored ?? true) && restored;

    /// <summary>Adds the record to a journal entry. Absent facts are written as null: every entry carries the whole schema.</summary>
    public void WriteTo(IDictionary<string, object?> e)
    {
        e["tier"] = Name(Tier);
        e["bursts"] = Bursts;
        e["idle_wait_ms"] = IdleWaitMs;
        e["hold_ms"] = HoldMs;
        e["shield"] = Shield switch { ShieldMode.Full => "all", ShieldMode.KeysAndButtons => "keys_buttons", ShieldMode.Keys => "keys", _ => null };
        e["held"] = Held;
        e["replayed"] = Replayed;
        e["dropped_keys"] = DroppedKeys;
        e["dropped_mouse"] = DroppedMouse;
        e["overflow"] = Overflow;
        e["act_path"] = ActPath is { } p ? Name(p) : null;
        e["activations"] = Activations;
        e["flash_seen"] = FlashSeen;
        e["flash_ours"] = FlashOurs;
        e["giveback_ms"] = GiveBackOk is null ? null : GiveBackMs;
        e["giveback_ok"] = GiveBackOk;
        e["peek"] = Peek;
        e["cursor_restored"] = CursorRestored;
        e["clipboard_swap"] = ClipboardSwap;
    }

    public static string Name(BurstTier t) => t switch
    {
        BurstTier.Quiet => "quiet", BurstTier.Keys => "keys", BurstTier.Peek => "peek", BurstTier.Front => "front", _ => "none",
    };

    public static string Name(ActivationPath p) => p switch
    {
        ActivationPath.Plain => "plain", ActivationPath.Alt => "alt", ActivationPath.Attach => "attach", ActivationPath.Fail => "fail",
        _ => "none",
    };
}

/// <summary>How a wait spent its time: checks are work on the target app's UI thread.</summary>
public sealed class WaitStats
{
    public static readonly string[] Keys = ["checks", "check_ms", "wakes_event", "wakes_poll", "wakes_dom", "wake"];

    public int Checks { get; private set; }
    public long CheckMs { get; private set; }
    public int WakesEvent { get; private set; }
    public int WakesPoll { get; private set; }
    /// <summary>Of the event wakes, those a watched tab's DOM change caused (P3.T10b).</summary>
    public int WakesDom { get; private set; }
    /// <summary>What woke the deciding check: first (met at once), event, dom, poll, stable (quiet-wait), timeout.</summary>
    public string Wake { get; private set; } = "first";

    public void NoteCheck(long ms) { Checks++; CheckMs += Math.Max(0, ms); }

    public void NoteWake(bool byEvent, bool dom = false)
    {
        if (byEvent) WakesEvent++;
        else WakesPoll++;
        if (dom) WakesDom++;
        Wake = dom ? "dom" : byEvent ? "event" : "poll";
    }

    public void End(string wake) => Wake = wake;

    /// <summary>Several waits in one step or call (run plans) add up; the last one's wake source stands.</summary>
    public void Add(WaitStats o)
    {
        Checks += o.Checks;
        CheckMs += o.CheckMs;
        WakesEvent += o.WakesEvent;
        WakesPoll += o.WakesPoll;
        WakesDom += o.WakesDom;
        Wake = o.Wake;
    }

    public void WriteTo(IDictionary<string, object?> e)
    {
        e["checks"] = Checks;
        e["check_ms"] = CheckMs;
        e["wakes_event"] = WakesEvent;
        e["wakes_poll"] = WakesPoll;
        e["wakes_dom"] = WakesDom;
        e["wake"] = Wake;
    }
}
