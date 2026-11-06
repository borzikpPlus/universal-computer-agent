namespace Uca.Core;

/// <summary>
/// P2.T19 (approved 2026-11-06: one hold of at most 2 s rather than several short ones with a focus flip each): the
/// steps of a plan that work in one app share one burst. The first opens it (the wait for the user's pause, the shield,
/// the pin); the next ones join it without a give-back in between, so a menu or hover UI the step before opened is
/// still there for the next click or read. Its wrap-up (focus back, cursor back, replay) runs once, when it closes.
/// It closes before a step in another app or one that does not merge (launch, window ops, browser tab actions, a
/// confirmation dialog), before a sleep or a wait that has to wait, after a failed step, at the plan's end, and once
/// it is <see cref="MaxHoldMs"/> old or its shield could no longer cover the wrap-up. One plan runs at a time (the
/// lease): no locking here.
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
        /// <summary>Joined, but the burst still has the user's window pinned and this step needs the real mouse: the
        /// host unpins it and brings the target up first (as a keyboard burst that turns to the mouse does).</summary>
        WithMouse,
    }

    /// <param name="ShieldLeftMs">The open shield's ms left after a heartbeat; 0 once it expired or Esc ended it,
    /// long.MaxValue when none is open.</param>
    /// <param name="UserChose">The user picked a window themselves since the burst began.</param>
    /// <param name="Stop">Esc, control switched off, or an approved act to re-check: nothing joins.</param>
    /// <param name="Pinned">The burst still holds the user's window pinned on top (a keyboard burst).</param>
    public readonly record struct Facts(long Now, long ShieldLeftMs, bool UserChose = false, bool Stop = false, bool Pinned = false);

    T? _open;
    int _pid;
    long _openedAt;

    /// <summary>A plan is running (set under the lease): bursts of steps that merge stay open for the next step.</summary>
    public bool Planning { get; set; }

    /// <summary>The burst kept open between steps, null when none.</summary>
    public T? Current => _open;

    bool Holds(Facts f) =>
        f.Now - _openedAt < MaxHoldMs && f.ShieldLeftMs >= ShieldState.WrapUpMs && f.ShieldLeftMs != long.MaxValue && !f.UserChose && !f.Stop;

    /// <summary>Before each plan step: a burst that is too old or should stop closes here, and before a sleep.</summary>
    public void BeforeStep(bool sleeps, Facts f)
    {
        if (_open is not null && (sleeps || !Holds(f))) Close();
    }

    /// <summary>A step needs a burst: joins the open one when it is in the same app and the burst still holds.</summary>
    /// <param name="pid">The step's app (its window's process), 0 when it has none (a browser tab action).</param>
    /// <param name="mergeable">The kind of step that may share a burst (input on a window; not launch, window ops, peeks).</param>
    /// <param name="keyboard">The step needs only the keyboard.</param>
    public Join TryJoin(int pid, bool mergeable, bool keyboard, Facts f)
    {
        if (_open is null) return Join.No;
        if (Planning && mergeable && pid != 0 && pid == _pid && Holds(f))
            return f.Pinned && !keyboard ? Join.WithMouse : Join.Yes;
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
