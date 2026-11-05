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
/// {read:{target|window+query},prop?,as} | {set:{name:value}}. Strings may use ${name} from args/read/set.
/// </summary>
public sealed partial class Agent
{
    const int MaxExecutedSteps = 500, MaxDepth = 4;

    sealed class RunCtx
    {
        public readonly Dictionary<string, string> Vars = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Assigned = new(StringComparer.OrdinalIgnoreCase);
        public readonly StringBuilder Out = new();
        public int Ok, Executed;
        public string? FailedAt;
        public bool StopOnError = true;
    }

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
        try { stopped = !await ExecSteps(s, steps, rc, "", 0, progress, ct); }
        catch (OperationCanceledException) { rc.Out.Append("CANCELLED\n"); stopped = true; }
        finally
        {
            NoteUserWindow(end: true);
            _lease.Release();
        }

        if (rc.FailedAt is null && !stopped) s.LastRunSteps = stepsEl.Clone();
        var head = rc.FailedAt is null && !stopped
            ? $"{title ?? "run"} ok {rc.Ok}/{rc.Executed} {sw.ElapsedMilliseconds}ms\n"
            : $"{title ?? "run"} FAILED at step {rc.FailedAt ?? "?"} ({rc.Ok}/{rc.Executed} ok) {sw.ElapsedMilliseconds}ms\n";
        if (rc.Assigned.Count > 0)
            rc.Out.Append("vars: ").Append(string.Join(", ", rc.Assigned.Select(k => $"{k}=\"{Format.Clip(rc.Vars[k], 60)}\""))).Append('\n');
        rc.Out.Append(await Effects(s, ct));
        return head + rc.Out + Delta(s);
    }

    /// <summary>Returns false when execution must stop (failure with stopOnError, or the user took over).</summary>
    async Task<bool> ExecSteps(Session s, List<JsonElement> steps, RunCtx rc, string prefix, int depth,
        IProgress<(int, int)>? progress, CancellationToken ct)
    {
        if (depth > MaxDepth) throw new UcaException(ErrorCodes.BadArgs, $"steps nested deeper than {MaxDepth}");
        for (int i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (++rc.Executed > MaxExecutedSteps) throw new UcaException(ErrorCodes.BadArgs, $"more than {MaxExecutedSteps} steps executed");
            var no = prefix + (i + 1);
            var st = Substitute(steps[i], rc.Vars);
            try
            {
                if (A.Obj(st, "wait") is { } cond)
                {
                    var w0 = Stopwatch.StartNew();
                    await WaitFor(s, cond, A.Int(st, "timeoutMs") ?? 5000, ct);
                    rc.Out.Append(no).Append(" ok wait ").Append(w0.ElapsedMilliseconds).Append("ms\n");
                }
                else if (A.Int(st, "sleepMs") is int ms)
                {
                    await Task.Delay(Math.Clamp(ms, 0, 10_000), ct);
                    rc.Out.Append(no).Append(" ok sleep\n");
                }
                else if (A.Obj(st, "if") is { } ifCond)
                {
                    bool yes = await Holds(s, ifCond, A.Int(st, "waitMs") ?? 0, ct);
                    var branch = A.Get(st, yes ? "then" : "else");
                    rc.Out.Append(no).Append(yes ? " if → then\n" : " if → else\n");
                    if (branch is { ValueKind: JsonValueKind.Array } b &&
                        !await ExecSteps(s, b.EnumerateArray().ToList(), rc, no + ".", depth + 1, null, ct))
                        return false;
                }
                else if (A.Int(st, "retry") is int tries && A.Get(st, "steps") is { ValueKind: JsonValueKind.Array } group)
                {
                    if (!await Retry(s, group.EnumerateArray().ToList(), Math.Clamp(tries, 1, 10), A.Int(st, "delayMs") ?? 500, rc, no, depth, ct))
                        return false;
                }
                else if (A.Str(st, "as") is { } name && A.Get(st, "read") is { } what)
                {
                    var value = await ReadValue(s, what, A.Str(st, "prop") ?? "value", ct);
                    rc.Vars[name] = value;
                    rc.Assigned.Add(name);
                    rc.Out.Append(no).Append(" ok read ").Append(name).Append("=\"").Append(Format.Clip(value, 60)).Append("\"\n");
                }
                else if (A.Obj(st, "set") is { } set)
                {
                    foreach (var p in set.EnumerateObject()) { rc.Vars[p.Name] = p.Value.ToString(); rc.Assigned.Add(p.Name); }
                    rc.Out.Append(no).Append(" ok set\n");
                }
                else rc.Out.Append(no).Append(' ').Append(await ActCore(s, st, leaseHeld: true, ct)).Append('\n');
                rc.Ok++;
            }
            catch (UcaException ex)
            {
                rc.Out.Append(no).Append(" ERR ").Append(ex.Code).Append(": ").Append(ex.Message).Append('\n');
                if (ex.Context is not null) rc.Out.Append("  ctx: ").Append(ex.Context).Append('\n');
                rc.FailedAt ??= no;
                if (rc.StopOnError || ex.Code is ErrorCodes.PausedByUser or ErrorCodes.UserActive or ErrorCodes.Disabled
                        or ErrorCodes.ConfirmationDenied or ErrorCodes.ConfirmationTimeout)
                    return false;
            }
            if (depth == 0) progress?.Report((i + 1, steps.Count));
        }
        return true;
    }

    async Task<bool> Retry(Session s, List<JsonElement> group, int tries, int delayMs, RunCtx rc, string no, int depth, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= tries; attempt++)
        {
            var inner = new RunCtx { StopOnError = true };
            foreach (var (k, v) in rc.Vars) inner.Vars[k] = v;
            bool ok = await ExecSteps(s, group, inner, $"{no}.", depth + 1, null, ct);
            rc.Executed += inner.Executed;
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
        try { await WaitFor(s, cond, waitMs, ct); return true; }
        catch (UcaException e) when (e.Code == ErrorCodes.Timeout) { return false; }
    }

    /// <summary>Value / name / text of a desktop or web element, for use as ${var} in later steps.</summary>
    async Task<string> ReadValue(Session s, JsonElement what, string prop, CancellationToken ct)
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
        var t = Resolve(s, "read", what);
        if (t.Element is not { } e) return t.Window?.Title ?? "";
        return prop switch
        {
            "name" => e.Node.Name,
            "text" => Uia.ReadText(e, 4000),
            _ => Uia.CurrentValue(e) ?? e.Node.Name,
        };
    }

    static readonly Regex VarRef = new(@"\$\{([\p{L}\p{N}_\-]+)\}", RegexOptions.Compiled);

    /// <summary>Replaces ${name} in every string of a step (unknown names are left as is).</summary>
    static JsonElement Substitute(JsonElement step, IReadOnlyDictionary<string, string> vars)
    {
        if (vars.Count == 0 || !step.GetRawText().Contains("${")) return step;
        var node = JsonNode.Parse(step.GetRawText())!;
        Walk(node);
        return JsonSerializer.SerializeToElement(node);

        void Walk(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var key in o.Select(p => p.Key).ToList())
                    {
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
