using System.Text;
using System.Text.Json;
using Uca.Core;

namespace Uca.Host;

public sealed partial class Agent
{
    public WorkflowStore Workflows { get; } = new(Path.Combine(Host.Paths.Data, "workflows"));

    public async Task<string> Workflow(Session s, JsonElement a, IProgress<(int, int)>? progress, CancellationToken ct)
    {
        var op = A.Str(a, "op") ?? "list";
        var name = A.Str(a, "name");
        switch (op)
        {
            case "list":
            {
                var all = Workflows.List();
                if (all.Count == 0) return "no saved workflows (save one with op save + fromLastRun:true after a successful run)";
                var sb = new StringBuilder();
                foreach (var w in all)
                    sb.Append(WorkflowStore.Signature(w))
                      .Append(w.Description is { Length: > 0 } d ? " — " + Format.Clip(d, 80) : "")
                      .Append($" [{w.Runs - w.Fails}/{w.Runs} ok]")
                      .Append(WorkflowStore.Demoted(w) ? $" (failed {w.Streak}x in a row: check the app still looks the same, then save again)" : "")
                      .Append('\n');
                return sb.ToString();
            }
            case "get":
            {
                var w = Workflows.Get(name ?? "") ?? throw NotFound(name);
                return WorkflowStore.Signature(w) + "\n" + JsonSerializer.Serialize(w.Steps);
            }
            case "delete":
                return Workflows.Delete(name ?? "") ? $"deleted {name}" : throw NotFound(name);
            case "save":
            {
                // Session refs name nothing after a restart: the last run's become the windows/elements they acted on
                // (P1.T11). Element, capture and tab ids start over then and would name other things (another chat's
                // button), so a plan still holding one is not saved; a window ref only fails once its window is gone.
                var last = A.Arr(a, "steps") is null && A.Bool(a, "fromLastRun") ? s.LastRun : null;
                var rw = A.Arr(a, "steps") is { } st ? PlanRewrite.Rewrite(st, new Dictionary<string, Locator>())
                    : last is not null ? PlanRewrite.Rewrite(last.Steps, last.Located)
                    : throw new UcaException(ErrorCodes.BadArgs, "save needs steps, or fromLastRun:true after a successful run in this session");
                if (rw.Unsafe.Count > 0)
                    throw new UcaException(ErrorCodes.BadArgs,
                        $"not saved: {Format.Clip(string.Join(", ", rw.Unsafe), 240)} would name other elements after a UCA restart " +
                        "(their numbers start over); give those steps window+query (a unique one), run the plan, then save");
                var w = Workflows.Save(name, A.Str(a, "description"), rw.Steps);
                var refs = rw.KeptRefs.Count == 0 ? ""
                    : $"; window refs kept, they fail once that window is closed (use window:{{process}} there): {Format.Clip(string.Join(", ", rw.KeptRefs), 200)}";
                var unpinned = last?.Unpinned is { Count: > 0 } u
                    ? $"; confirmed step(s) {string.Join(", ", u.Select(StepOf).Distinct())} have no window of their own, so no title check on replay"
                    : "";
                return $"saved {WorkflowStore.Signature(w)}: {rw.Steps.GetArrayLength()} steps" +
                       (rw.Rewritten > 0 ? $", {rw.Rewritten} ref(s) saved as window/element selectors" : "") + refs + unpinned +
                       $"; run it with workflow {{op:\"run\",name:\"{w.Name}\",args:{{...}}}}";
            }
            case "run":
            {
                var w = Workflows.Get(name ?? "") ?? throw NotFound(name);
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (A.Obj(a, "args") is { } given) foreach (var p in given.EnumerateObject()) args[p.Name] = p.Value.ToString();
                var missing = w.Params.Where(p => !args.ContainsKey(p)).ToList();
                if (missing.Count > 0) throw new UcaException(ErrorCodes.BadArgs, $"{WorkflowStore.Signature(w)} is missing args: {string.Join(", ", missing)}");
                var plan = JsonSerializer.SerializeToElement(new { steps = w.Steps, stopOnError = true });
                var title = $"workflow {w.Name}";
                var text = await Run(s, plan, progress, ct, args, title);
                bool ok = text.StartsWith(title + " ok", StringComparison.Ordinal);
                // The user stopping it (Esc, a declined confirmation) says nothing about the recipe: no failure counted.
                bool byUser = !ok && StepError().Matches(text).Any(m => IsStop(m.Groups[1].Value));
                Workflows.Record(w.Name, ok, byUser);
                return text;
            }
        }
        throw new UcaException(ErrorCodes.BadArgs, "op: run | save | list | get | delete");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@" ERR ([A-Z_]+):")]
    private static partial System.Text.RegularExpressions.Regex StepError();

    /// <summary>"/3/then/0" → "4" (the top-level step number, 1-based).</summary>
    static string StepOf(string ptr) =>
        int.TryParse(ptr.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var i) ? (i + 1).ToString() : ptr;

    static UcaException NotFound(string? name) =>
        new(ErrorCodes.TargetNotFound, $"no workflow '{name}' (op list shows saved ones)");
}
