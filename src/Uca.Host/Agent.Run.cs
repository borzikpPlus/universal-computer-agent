using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Uca.Core;

namespace Uca.Host;

/// <summary>
/// Local plan execution: everything that does not need a decision runs here, without model round trips.
/// Steps: act args | {wait,timeoutMs} | {sleepMs} | {if,then,else,waitMs} | {retry,steps,delayMs} |
/// {foreach:{target|window+query},steps,max} | {read:{target|window+query},prop?,as} | {set:{name:value}}.
/// Strings may use ${name} from args/read/set (${item} in foreach).
/// </summary>
public sealed partial class Agent
{
    const int MaxExecutedSteps = 500, MaxDepth = 4, MaxWaitMs = 300_000, MaxPlanMs = 600_000;

    sealed class RunCtx
    {
        public readonly Dictionary<string, string> Vars = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Assigned = new(StringComparer.OrdinalIgnoreCase);
        public readonly StringBuilder Out = new();
        public int Ok, Executed;
        public string? FailedAt;
        public bool StopOnError = true;
        /// <summary>The user said no or took over (or UCA itself failed): nothing more runs, retry and stopOnError:false included.</summary>
        public bool Halt;
        /// <summary>The top-level step running (1-based) and whether it got past its start checks.</summary>
        public int TopStep;
        public bool TopRan;
        /// <summary>By step JSON pointer: what a step with a session ref acted on, for workflow save (shared with retries).</summary>
        public Dictionary<string, Locator> Located = [];
        /// <summary>Pointers of confirmed steps with no window of their own to pin a title on (shared with retries).</summary>
        public HashSet<string> Unpinned = [];
        /// <summary>The highest risk acted at since a foreach started its body (R3 pins the foreach window's title).</summary>
        public Risk MaxRisk;
        /// <summary>A retry attempt's steps: their errors get no fresh view (an attempt's output is not shown).</summary>
        public bool InRetry;
    }

    static bool IsStop(string code) => code is ErrorCodes.PausedByUser or ErrorCodes.UserActive or ErrorCodes.Disabled
        or ErrorCodes.ConfirmationDenied or ErrorCodes.ConfirmationTimeout;

    public async Task<string> Run(Session s, JsonElement a, IProgress<(int Done, int Total)>? progress, CancellationToken ct,
        IReadOnlyDictionary<string, string>? args = null, string? title = null)
    {
        if (A.Arr(a, "steps") is not { } stepsEl)
            throw new UcaException(ErrorCodes.BadArgs, "run needs steps: [...]");
        var steps = stepsEl.EnumerateArray().ToList();
        if (steps.Count is 0 or > 200) throw new UcaException(ErrorCodes.BadArgs, "steps must contain 1..200 items");
        var rc = new RunCtx { StopOnError = A.Bool(a, "stopOnError", dflt: true) };
        if (args is not null) foreach (var (k, v) in args) rc.Vars[k] = v;
        if (A.Obj(a, "vars") is { } vars) foreach (var p in vars.EnumerateObject()) rc.Vars[p.Name] = p.Value.ToString();
        var sw = Stopwatch.StartNew();

        if (!await _lease.WaitAsync(TimeSpan.FromSeconds(20), ct))
            throw new UcaException(ErrorCodes.Busy, "another UCA action is running", retryable: true);
        bool stopped = false;
        NoteUserWindow();
        _userStopped = false;
        Plan.Planning = true; // steps in one app share a burst (P2.T19)
        // One plan holds UCA for everyone: it gets 10 minutes in total, however its waits and retries add up.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxPlanMs);
        try
        {
            stopped = !await ExecSteps(s, steps, rc, "", "", 0, progress, limit.Token);
            // Which steps never ran, so the agent replans from there instead of guessing (P1.T8): from the step where the
            // plan stopped (not the first failure: stopOnError:false runs on), itself included when it never started.
            int from = rc.TopRan ? rc.TopStep + 1 : rc.TopStep;
            if (stopped && rc.TopStep > 0 && from <= steps.Count)
                rc.Out.Append(from == steps.Count ? $"not executed: step {from}\n" : $"not executed: steps {from}-{steps.Count}\n");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            rc.Out.Append($"TIMEOUT: the plan ran longer than {MaxPlanMs / 60_000} min; the rest was not run\n");
            stopped = true;
        }
        catch (OperationCanceledException) { rc.Out.Append("CANCELLED\n"); stopped = true; }
        finally
        {
            try { ClosePlan(rc.Out); } // the plan's last burst wraps up before its effects are read
            finally
            {
                Plan.Planning = false;
                NoteUserWindow(end: true);
                _lease.Release();
            }
        }

        // A plan that typed into a password field is not kept: "workflow save fromLastRun" would store the password.
        if (rc.FailedAt is null && !stopped) s.LastRun = s.Secret ? null : new(stepsEl.Clone(), rc.Located, [.. rc.Unpinned]);
        var head = rc.FailedAt is null && !stopped
            ? $"{title ?? "run"} ok {rc.Ok}/{rc.Executed} {sw.ElapsedMilliseconds}ms\n"
            : $"{title ?? "run"} FAILED at step {rc.FailedAt ?? "?"} ({rc.Ok}/{rc.Executed} ok) {sw.ElapsedMilliseconds}ms\n";
        // A var a foreach body set as "item" is gone once the loop gave the outer item back: skipped, not thrown on.
        if (rc.Assigned.Where(rc.Vars.ContainsKey).ToList() is { Count: > 0 } shown)
            rc.Out.Append("vars: ").Append(string.Join(", ", shown.Select(k => $"{k}=\"{Format.Fence(Format.Clip(rc.Vars[k], 60))}\""))).Append('\n');
        try { rc.Out.Append(await Effects(s, ct)); }
        finally { MinimizeRestored(); } // after the effects were read: a minimized window shows none
        return head + rc.Out + SafeDelta(s);
    }

    /// <summary>Returns false when execution must stop (failure with stopOnError, or the user took over).</summary>
    /// <param name="ptr">JSON pointer of this step list in the plan ("" for the top, "/2/then" for an if's branch).</param>
    async Task<bool> ExecSteps(Session s, List<JsonElement> steps, RunCtx rc, string prefix, string ptr, int depth,
        IProgress<(int, int)>? progress, CancellationToken ct)
    {
        if (depth > MaxDepth) throw new UcaException(ErrorCodes.BadArgs, $"steps nested deeper than {MaxDepth}");
        for (int i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var no = prefix + (i + 1);
            var at = $"{ptr}/{i}";
            var raw = steps[i];
            if (depth == 0) (rc.TopStep, rc.TopRan) = (i + 1, false);
            if (++rc.Executed > MaxExecutedSteps)
            {
                rc.Out.Append(no).Append(" ERR ").Append(ErrorCodes.BadArgs).Append($": more than {MaxExecutedSteps} steps executed; stopped\n");
                rc.FailedAt ??= no;
                rc.Halt = true;
                return false;
            }
            try
            {
                var st = Substitute(steps[i], rc.Vars);
                // An open burst ends before any step that may not join it, and once it is 2 s old or should stop (P2.T19).
                // First: an Esc during it is known (its wrap-up says so) before the check below.
                Plan.BeforeStep(closes: !PlanSteps.MayJoin(st), PlanFacts());
                if (_userStopped)
                    throw new UcaException(ErrorCodes.PausedByUser, "the user pressed Esc during an earlier step; the rest of the plan was not run");
                if (Ui.ControlDisabled)
                    throw new UcaException(ErrorCodes.Disabled, "the user disabled computer control (tray / Ctrl+Alt+Esc); ask them to re-enable");
                if (depth == 0) rc.TopRan = true;
                if (A.Obj(st, "wait") is { } cond)
                {
                    var w0 = Stopwatch.StartNew();
                    await WaitFor(s, cond, Math.Clamp(A.Int(st, "timeoutMs") ?? 5000, 0, MaxWaitMs), ct, firstMiss: ClosePlanQuiet);
                    rc.Out.Append(no).Append(" ok wait ").Append(w0.ElapsedMilliseconds).Append("ms\n");
                }
                else if (A.Int(st, "sleepMs") is int ms)
                {
                    await Task.Delay(Math.Clamp(ms, 0, 10_000), ct);
                    rc.Out.Append(no).Append(" ok sleep\n");
                }
                else if (A.Obj(st, "if") is { } ifCond)
                {
                    bool yes = await Holds(s, ifCond, Math.Clamp(A.Int(st, "waitMs") ?? 0, 0, MaxWaitMs), ct);
                    var branch = A.Get(st, yes ? "then" : "else");
                    rc.Out.Append(no).Append(yes ? " if → then\n" : " if → else\n");
                    if (branch is { ValueKind: JsonValueKind.Array } b &&
                        !await ExecSteps(s, b.EnumerateArray().ToList(), rc, no + ".", $"{at}/{(yes ? "then" : "else")}", depth + 1, null, ct))
                        return false;
                }
                else if (A.Int(st, "retry") is int tries && A.Get(st, "steps") is { ValueKind: JsonValueKind.Array } group)
                {
                    if (!await Retry(s, group.EnumerateArray().ToList(), Math.Clamp(tries, 1, 10), A.Int(st, "delayMs") ?? 500, rc, no, at, depth, ct))
                        return false;
                }
                else if (A.Get(st, "foreach") is { ValueKind: JsonValueKind.Object } each && A.Get(st, "steps") is { ValueKind: JsonValueKind.Array } body)
                {
                    // One step per item instead of one turn each (P3.T9), bounded like read all.
                    if (!await ForEach(s, each, body.EnumerateArray().ToList(), Math.Clamp(A.Int(st, "max") ?? MaxReadAll, 1, MaxReadAll), rc, no, at,
                            (w, risk) => Note(rc, at, raw, w, null, risk), depth, ct))
                        return false;
                }
                else if (A.Get(st, "read") is { ValueKind: JsonValueKind.Object } what && (A.Str(st, "as") is not null || A.Bool(st, "show")))
                {
                    var name = A.Str(st, "as");
                    var prop = A.Str(st, "prop") ?? "value";
                    // all:true: every element the query matches, in one step instead of one turn each (P3.T9).
                    var values = A.Bool(st, "all")
                        ? ReadAll(s, what, prop, Math.Clamp(A.Int(st, "max") ?? MaxReadAll, 1, MaxReadAll), w => Note(rc, at, raw, w, null, Risk.R1))
                        : [await ReadValue(s, what, prop, ct, t => Note(rc, at, raw, t.Window, (t.Picked ?? t.Element)?.Node, Risk.R1))];
                    // Not newline-joined: ${x} in a later type would press Enter between items (send a message, submit).
                    var value = string.Join(" | ", values);
                    if (name is not null)
                    {
                        rc.Vars[name] = value;
                        rc.Assigned.Add(name);
                    }
                    rc.Out.Append(no).Append(" ok read");
                    if (A.Bool(st, "all")) rc.Out.Append(' ').Append(values.Count).Append(" item(s)");
                    if (name is not null && !A.Bool(st, "show")) rc.Out.Append(' ').Append(name).Append("=\"").Append(Format.Fence(Format.Clip(value, 60))).Append('"');
                    else if (name is not null) rc.Out.Append(" as ").Append(name);
                    rc.Out.Append('\n');
                    // show:true: what was read, for the model to see (app text: fenced as untrusted).
                    if (A.Bool(st, "show"))
                        rc.Out.Append(Format.Untrusted("ui", Format.ClipBlock(A.Bool(st, "all") ? string.Concat(values.Select(v => "- " + v.Replace("\r", "").Replace('\n', ' ') + "\n")) : value + "\n", MaxShowChars)));
                }
                else if (A.Obj(st, "set") is { } set)
                {
                    foreach (var p in set.EnumerateObject()) { rc.Vars[p.Name] = p.Value.ToString(); rc.Assigned.Add(p.Name); }
                    rc.Out.Append(no).Append(" ok set\n");
                }
                else
                {
                    // Its burst may stay open only for a next step that joins it, and when it waits for nothing itself (P2.T19).
                    bool keeps = PlanSteps.KeepsFor(st, i + 1 < steps.Count ? steps[i + 1] : null);
                    (_keepForNext, _keepSession) = (keeps ? steps[i + 1] : null, keeps ? s : null);
                    try
                    {
                        rc.Out.Append(no).Append(' ')
                            .Append(await ActCore(s, st, leaseHeld: true, ct, (t, risk) => Note(rc, at, raw, t.Window, (t.Picked ?? t.Element)?.Node, risk), noView: rc.InRetry))
                            .Append('\n');
                    }
                    finally { (_keepForNext, _keepSession) = (null, null); }
                }
                rc.Ok++;
            }
            catch (UcaException ex)
            {
                ClosePlan(rc.Out); // a failed step ends the burst (P2.T19)
                rc.Out.Append(no).Append(" ERR ").Append(ex.Code).Append(": ").Append(ex.Message).Append('\n');
                if (ex.Context is not null) rc.Out.Append("  ctx: ").Append(ex.Context).Append('\n');
                if (ex.View is not null) rc.Out.Append(ex.View);
                rc.FailedAt ??= no;
                if (IsStop(ex.Code)) rc.Halt = true;
                if (rc.StopOnError || rc.Halt) return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A bug or bad input deep inside: keep the report of what already ran (a sent message must not be
                // re-sent because the result said only "INTERNAL"), then stop.
                Host.Log.Error(ex, $"run step {no}");
                ClosePlan(rc.Out);
                rc.Out.Append(no).Append(" ERR ").Append(ErrorCodes.Internal).Append(": ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
                rc.FailedAt ??= no;
                rc.Halt = true;
                return false;
            }
            if (depth == 0) progress?.Report((i + 1, steps.Count));
        }
        return true;
    }

    /// <summary>
    /// Wraps a plan's open burst up (P2.T19). A failure there (a replay refused on a locked desktop) is reported in the
    /// plan's output, never thrown over it: the steps that already ran (a sent message) must still be shown.
    /// </summary>
    void ClosePlan(StringBuilder? report)
    {
        try { Plan.Close(); }
        catch (Exception ex)
        {
            if (ex is UcaException u0) Host.Log.Write($"plan burst wrap-up: {u0.Code} {u0.Message}");
            else Host.Log.Error(ex, "plan burst wrap-up");
            report?.Append("burst wrap-up: ").Append(ex is UcaException u ? $"{u.Code}: {u.Message}" : ex.GetType().Name).Append('\n');
        }
    }

    void ClosePlanQuiet() => ClosePlan(null);

    async Task<bool> Retry(Session s, List<JsonElement> group, int tries, int delayMs, RunCtx rc, string no, string at, int depth, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= tries; attempt++)
        {
            // Executed carries over, so the 500-step cap counts every attempt.
            var inner = new RunCtx { StopOnError = true, Executed = rc.Executed, Located = rc.Located, Unpinned = rc.Unpinned, InRetry = true };
            foreach (var (k, v) in rc.Vars) inner.Vars[k] = v;
            bool ok = await ExecSteps(s, group, inner, $"{no}.", $"{at}/steps", depth + 1, null, ct);
            rc.Executed = inner.Executed;
            if (inner.MaxRisk > rc.MaxRisk) rc.MaxRisk = inner.MaxRisk;
            if (inner.Halt)
            {
                // The user refused or took over (or UCA failed): trying again would ask again, or redo a step they stopped.
                rc.Out.Append(inner.Out);
                rc.Out.Append(no).Append(" retry stopped at attempt ").Append(attempt).Append(" (see the error above; not retried)\n");
                rc.FailedAt ??= no;
                rc.Halt = true;
                return false;
            }
            if (ok && inner.FailedAt is null)
            {
                foreach (var (k, v) in inner.Vars) rc.Vars[k] = v;
                rc.Assigned.UnionWith(inner.Assigned);
                rc.Out.Append(no).Append(" ok retry (attempt ").Append(attempt).Append('/').Append(tries).Append(")\n");
                return true;
            }
            if (attempt == tries)
            {
                rc.Out.Append(inner.Out);
                rc.Out.Append(no).Append(" ERR retry exhausted after ").Append(tries).Append(" attempts\n");
                rc.FailedAt ??= no;
                return !rc.StopOnError;
            }
            await Task.Delay(Math.Clamp(delayMs, 0, 10_000), ct);
        }
        return true;
    }

    async Task<bool> Holds(Session s, JsonElement cond, int waitMs, CancellationToken ct)
    {
        if (waitMs <= 0) return Eval(s, cond);
        try { await WaitFor(s, cond, waitMs, ct, firstMiss: ClosePlanQuiet); return true; }
        catch (UcaException e) when (e.Code == ErrorCodes.Timeout) { return false; }
    }

    const int MaxReadAll = 20, MaxShowChars = 2000;

    /// <summary>
    /// read with all:true: the prop of every element the query matches in a desktop window (at most max, tree order),
    /// with the same window checks as one read (elevated, UCA's own, tray-hidden).
    /// </summary>
    List<string> ReadAll(Session s, JsonElement what, string prop, int max, Action<WindowInfo>? found = null)
    {
        var (hwnd, nodes) = FindAll(s, what, max, "read all:true", "; for a page use observe {target:\"t3\",text:true}", found);
        var values = new List<string>();
        foreach (var n in nodes)
            values.Add(n.Has(ElementFlags.Password) ? "(password field)" : prop switch
            {
                "name" => n.Name,
                "text" => Uia.ReadText(Uia.Resolve(hwnd, n.Id), MaxShowChars),
                _ => string.IsNullOrEmpty(n.Value) ? n.Name : n.Value,
            });
        return values;
    }

    /// <summary>
    /// foreach: the steps once per element the query matches (at most max, tree order, all found before the first
    /// round), with ${item} = that element's ref. Each act in them is a step of its own: judged by the gate every
    /// round, and a failure stops the loop as it stops any step list.
    /// </summary>
    /// <param name="noted">Told the scope's window and the highest risk its body acted at, once the rounds are done.</param>
    async Task<bool> ForEach(Session s, JsonElement what, List<JsonElement> body, int max, RunCtx rc, string no, string at,
        Action<WindowInfo, Risk>? noted, int depth, CancellationToken ct)
    {
        WindowInfo? scope = null;
        var (hwnd, nodes) = FindAll(s, what, max, "foreach", "", w => scope = w);
        var id = Windows.IdOf(hwnd);
        rc.Out.Append(no).Append(" foreach ").Append(nodes.Count).Append(" item(s)\n");
        bool had = rc.Vars.TryGetValue("item", out var outer); // a foreach inside another one: the outer item comes back
        var riskBefore = rc.MaxRisk;
        rc.MaxRisk = Risk.R0;
        try
        {
            for (int k = 0; k < nodes.Count; k++)
            {
                rc.Vars["item"] = $"{id}.e{nodes[k].Id}";
                if (!await ExecSteps(s, body, rc, $"{no}.{k + 1}.", $"{at}/steps", depth + 1, null, ct)) return false;
            }
        }
        finally
        {
            if (had) rc.Vars["item"] = outer!;
            else rc.Vars.Remove("item");
            var bodyRisk = rc.MaxRisk;
            if (rc.MaxRisk < riskBefore) rc.MaxRisk = riskBefore;
            // The body acts on ${item}: what it confirmed happened in the foreach's own window, which keeps its title.
            if (scope is not null) noted?.Invoke(scope, bodyRisk);
        }
        return true;
    }

    /// <summary>
    /// The elements a query matches in a desktop window (at most max, tree order), with the same window checks as one
    /// read (elevated, UCA's own, tray-hidden); their refs are valid in this session from here on.
    /// </summary>
    (nint Hwnd, List<ElementNode> Nodes) FindAll(Session s, JsonElement what, int max, string verb, string tabHint, Action<WindowInfo>? found)
    {
        var query = (A.Obj(what, "query") is { } q ? Selector.FromJson(q) : null)
            ?? throw new UcaException(ErrorCodes.BadArgs, $"{verb} needs a query (which elements)");
        if (IsTabRef(A.Str(what, "target"), out _))
            throw new UcaException(ErrorCodes.BadArgs, $"{verb} works on desktop windows{tabHint}");
        var winSel = A.Obj(what, "window") is { } w ? WindowSelector.FromJson(w) : null;
        // Reading is not acting: later steps without a target keep typing where the plan worked last.
        var (lastWindow, lastOwner, field) = (s.LastWindow, s.LastOwner, s.Field);
        nint hwnd;
        int? within;
        try { (hwnd, within) = ResolveScope(s, A.Str(what, "target"), winSel); }
        finally { (s.LastWindow, s.LastOwner, s.Field) = (lastWindow, lastOwner, field); }
        var info = Windows.Describe(hwnd) ?? throw new UcaException(ErrorCodes.StaleRef, "window closed");
        if (info.Has(WindowFlags.Elevated))
            throw new UcaException(ErrorCodes.ElevatedTarget, $"{info.Id} {info.App} runs as administrator; UCA cannot control it (by design)");
        NotOwnWindow(info);
        TrayWindows.RefuseRead(info);
        s.RefWindows.TryAdd(hwnd, 0);
        found?.Invoke(info);
        return (hwnd, Uia.Find(hwnd, query, within, limit: max));
    }

    /// <summary>
    /// A step's target as it ran, for workflow save (P1.T11). Kept only where a saved copy needs it: a literal session
    /// ref (replaced by a locator), or a confirmed action on a window selector (which then also names the title). A
    /// point step whose element has no unique locator keeps its window-relative point under a window locator.
    /// </summary>
    void Note(RunCtx rc, string at, JsonElement raw, WindowInfo? info, ElementNode? element, Risk risk)
    {
        bool confirmed = risk >= Risk.R3;
        if (confirmed) rc.MaxRisk = Risk.R3; // a foreach whose body confirms pins its own window's title too
        if (info is null) return;
        var scope = A.Obj(raw, "read") ?? A.Obj(raw, "foreach") ?? raw;
        var target = A.Str(scope, "target");
        bool refTarget = PlanRewrite.IsWindowRef(target), windowSel = A.Obj(scope, "window") is not null;
        if (!refTarget && !(confirmed && windowSel))
        {
            // A confirmed action with nothing to pin (keys into the session's window): the save says so.
            if (confirmed && target is null && !windowSel) rc.Unpinned.Add(at);
            return;
        }
        // Only the agent's own values stay parameters, not what the run read (a chat header read now would follow
        // whichever chat is open at the replay); ${item} is a ref.
        var given = rc.Vars.Where(v => !rc.Assigned.Contains(v.Key) && !v.Key.Equals("item", StringComparison.OrdinalIgnoreCase))
                           .ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
        var windows = Windows.List(hidden: true);
        var known = element is null ? [] : Uia.KnownNodes((nint)info.Handle, element.Role);
        var loc = Locator.For(info, element, known, confirmed, given, windows);
        // Without an element locator: a window ref's point stays window-relative (an element ref ignores at), and a
        // confirmed step on a window selector still gets its title pinned.
        if (loc is null && (refTarget && Ref.TryParse(target, out var r) && !r.HasItem && A.Get(raw, "at") is not null || !refTarget && confirmed))
            loc = Locator.For(info, null, [], confirmed, given, windows);
        if (loc is not null) rc.Located[at] = loc;
        else rc.Located.Remove(at); // an earlier round's or attempt's locator must not be saved for this one
    }

    /// <summary>Value / name / text of a desktop or web element, for use as ${var} in later steps.</summary>
    async Task<string> ReadValue(Session s, JsonElement what, string prop, CancellationToken ct, Action<Target>? read = null)
    {
        var target = A.Str(what, "target");
        if (IsTabRef(target, out var tr))
        {
            if (tr.Item != 'e')
            {
                var page = await Browser.Page(tr.ScopeId, "act", new { action = "text", max = 4000 }, ct);
                return A.Str(page, "text") ?? "";
            }
            if (prop == "name") return A.Str(await Browser.Page(tr.ScopeId, "describe", new { id = tr.ItemId }, ct), "name") ?? "";
            var r = await Browser.Page(tr.ScopeId, "act", new { id = tr.ItemId, action = "text", max = 4000 }, ct);
            return A.Str(r, "text") ?? "";
        }
        // Reading is not acting: later steps without a target keep typing where the plan worked last, not here.
        var (lastWindow, lastOwner, field) = (s.LastWindow, s.LastOwner, s.Field);
        Target t;
        try { t = Resolve(s, "read", what); }
        finally { (s.LastWindow, s.LastOwner, s.Field) = (lastWindow, lastOwner, field); }
        read?.Invoke(t);
        if (t.Element is not { } e) return t.Window?.Title ?? "";
        return prop switch
        {
            "name" => e.Node.Name,
            "text" => Uia.ReadText(e, 4000),
            _ => Uia.CurrentValue(e) ?? e.Node.Name,
        };
    }

    static readonly Regex VarRef = new(@"\$\{([\p{L}\p{N}_\-]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// Replaces ${name} in every string of a step (unknown names are left as is). Nested step lists (if then/else,
    /// retry steps) are left alone: each of their steps is substituted when it runs, with the values of that moment
    /// (a read inside a retry), and a value is never substituted twice.
    /// </summary>
    static JsonElement Substitute(JsonElement step, IReadOnlyDictionary<string, string> vars)
    {
        if (vars.Count == 0 || !step.GetRawText().Contains("${")) return step;
        var node = JsonNode.Parse(step.GetRawText())!;
        Walk(node, top: true);
        return JsonSerializer.SerializeToElement(node);

        void Walk(JsonNode? n, bool top = false)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var key in o.Select(p => p.Key).ToList())
                    {
                        if (top && key is "then" or "else" or "steps") continue;
                        if (o[key] is JsonValue v && v.TryGetValue<string>(out var str)) o[key] = Replace(str);
                        else Walk(o[key]);
                    }
                    break;
                case JsonArray arr:
                    for (int i = 0; i < arr.Count; i++)
                    {
                        if (arr[i] is JsonValue v && v.TryGetValue<string>(out var str)) arr[i] = Replace(str);
                        else Walk(arr[i]);
                    }
                    break;
            }
        }

        string Replace(string str) => VarRef.Replace(str, m => vars.TryGetValue(m.Groups[1].Value, out var val) ? val : m.Value);
    }
}
