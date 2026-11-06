using System.Text.Json;
using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// P2.T19 (approved 2026-11-06: one hold of at most 2 s rather than several short ones with a focus flip each): the
/// steps of a plan that work in one app share one burst. The first opens it (the wait for the user's pause, the shield,
/// the pin); the next ones join it without a give-back in between, so a menu or hover UI the step before opened is
/// still there for the next click or read. Its wrap-up (focus back, cursor back, replay) runs once, when it closes.
/// It stays open only into a next step that may join it (<see cref="PlanSteps.MayJoin"/>: nothing else runs while the
/// user's input is held), and closes before a step in another app, before any other kind of step, before a
/// confirmation dialog or a wait that has to wait, after a failed step, at the plan's end, and once it is
/// <see cref="MaxHoldMs"/> old or its shield could no longer cover the wrap-up. One plan runs at a time (the lease): no
/// locking here.
/// </summary>
/// <typeparam name="T">The host's open-burst state, handed back to <c>close</c> for its wrap-up.</typeparam>
public sealed class PlanBursts<T>(Action<T> close) where T : class
{
    /// <summary>The user's choice: a merged burst takes no new step once it has held their input this long.</summary>
    public const int MaxHoldMs = 2000;

    public enum Join
    {
        /// <summary>Not joined: any open burst was closed, the step opens its own.</summary>
        No,
        Yes,
        /// <summary>Joined, but this step needs the real mouse and the burst is a keyboard one (the user's window pinned,
        /// or their cursor live): the host takes the mouse and brings the target up first, as a keyboard burst that
        /// turns to the mouse does.</summary>
        WithMouse,
    }

    /// <param name="ShieldLeftMs">The open shield's ms left after a heartbeat; 0 once it expired or Esc ended it,
    /// long.MaxValue when none is open.</param>
    /// <param name="UserChose">The user picked a window themselves since the burst began.</param>
    /// <param name="Stop">Esc, control switched off, or an approved act to re-check: nothing joins.</param>
    /// <param name="Pinned">The burst still holds the user's window pinned on top (a keyboard burst).</param>
    /// <param name="MouseHeld">Its shield holds the user's mouse too (false: a keyboard burst, their cursor live).</param>
    public readonly record struct Facts(long Now, long ShieldLeftMs, bool UserChose = false, bool Stop = false, bool Pinned = false,
        bool MouseHeld = true);

    T? _open;
    int _pid;
    long _openedAt;

    /// <summary>A plan is running (set under the lease): bursts of steps that merge stay open for the next step.</summary>
    public bool Planning { get; set; }

    /// <summary>The burst kept open between steps, null when none.</summary>
    public T? Current => _open;

    bool Holds(Facts f) =>
        f.Now - _openedAt < MaxHoldMs && f.ShieldLeftMs >= ShieldState.WrapUpMs && f.ShieldLeftMs != long.MaxValue && !f.UserChose && !f.Stop;

    /// <summary>Before each plan step: a burst closes unless the step may join it and the burst still holds.</summary>
    /// <param name="closes">The step is not one that may join (<see cref="PlanSteps.MayJoin"/>).</param>
    public void BeforeStep(bool closes, Facts f)
    {
        if (_open is not null && (closes || !Holds(f))) Close();
    }

    /// <summary>A step needs a burst: joins the open one when it is in the same app and the burst still holds.</summary>
    /// <param name="pid">The step's app (its window's process), 0 when it has none (a browser tab action).</param>
    /// <param name="mergeable">The kind of step that may share a burst (input on a window; not launch, window ops, peeks).</param>
    /// <param name="keyboard">The step needs only the keyboard.</param>
    public Join TryJoin(int pid, bool mergeable, bool keyboard, Facts f)
    {
        if (_open is null) return Join.No;
        if (Planning && mergeable && pid != 0 && pid == _pid && Holds(f))
            return !keyboard && (f.Pinned || !f.MouseHeld) ? Join.WithMouse : Join.Yes;
        Close();
        return Join.No;
    }

    /// <summary>
    /// A step's own burst went well: kept open for the next step instead of closed. False (the host closes it now)
    /// outside a plan or for a step that does not merge.
    /// </summary>
    /// <param name="openedAt">When its shield began: the hold is counted from there.</param>
    public bool Keep(T burst, int pid, bool mergeable, long openedAt)
    {
        if (!Planning || !mergeable || pid == 0) return false;
        if (_open is not null && !ReferenceEquals(_open, burst)) Close(); // never two: the older one wraps up first
        (_open, _pid, _openedAt) = (burst, pid, openedAt);
        return true;
    }

    /// <summary>Wraps the open burst up (a failed step, a wait, a dialog, the plan's end). Nothing when none is open.</summary>
    public void Close()
    {
        if (_open is not { } b) return;
        _open = null; // before the wrap-up: one that throws is never wrapped up twice
        close(b);
    }
}

/// <summary>P2.T19: which plan steps may run inside a burst the step before left open.</summary>
public static partial class PlanSteps
{
    static readonly HashSet<string> Input =
    [
        "click", "double_click", "right_click", "hover", "toggle", "expand", "collapse", "select", "invoke",
        "type", "set_value", "key", "scroll", "drag",
    ];

    /// <summary>Keys the plan runner handles before it looks at an action: such a step is a wait, sleep, branch, loop or read.</summary>
    static readonly string[] OtherKinds = ["wait", "sleepMs", "if", "retry", "foreach", "read", "set"];

    /// <summary>
    /// An input act on a window it names by ref, or on the session's window: a literal action of those that take the real
    /// mouse or keyboard for a moment. Its target must be found at once while the burst holds the user's input, so not a
    /// query or window selector (a search can take seconds), a capture or OCR ref, a browser tab (its DOM path), nor a
    /// ${var}; and not a read, wait, sleep, branch or loop, launch, window op, focus, navigate or eval.
    /// </summary>
    public static bool MayJoin(JsonElement step)
    {
        if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("action", out var a) || a.ValueKind != JsonValueKind.String
            || !Input.Contains(a.GetString()!))
            return false;
        foreach (var k in OtherKinds)
            if (step.TryGetProperty(k, out _)) return false;
        if (step.TryGetProperty("query", out _) || step.TryGetProperty("window", out _)) return false;
        if (!step.TryGetProperty("target", out var t) || t.ValueKind == JsonValueKind.Null) return true;
        return t.ValueKind == JsonValueKind.String && WindowRef().IsMatch(t.GetString()!);
    }

    /// <summary>The window ref a step that may join names ("w5" of "w5.e3"), null when it names none (the session's window).</summary>
    public static string? WindowOf(JsonElement step) =>
        step.ValueKind == JsonValueKind.Object && step.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String
        && WindowRef().Match(t.GetString()!) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>A step keeps its burst open for the next one only when that one may join and the step waits for nothing itself.</summary>
    public static bool KeepsFor(JsonElement step, JsonElement? next) =>
        next is { } n && MayJoin(n) && !(step.ValueKind == JsonValueKind.Object && step.TryGetProperty("expect", out var e) && e.ValueKind != JsonValueKind.Null);

    [GeneratedRegex(@"^(w\d+)(\.e\d+)?$")]
    private static partial Regex WindowRef();
}
