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
                      .Append($" [{w.Runs - w.Fails}/{w.Runs} ok]\n");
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
                // (P1.T11); what has none left is said, since that step will fail later.
                var rw = A.Arr(a, "steps") is { } st ? PlanRewrite.Rewrite(st, new Dictionary<string, Locator>())
                    : A.Bool(a, "fromLastRun") && s.LastRun is { } last ? PlanRewrite.Rewrite(last.Steps, last.Located)
                    : throw new UcaException(ErrorCodes.BadArgs, "save needs steps, or fromLastRun:true after a successful run in this session");
                var w = Workflows.Save(name, A.Str(a, "description"), rw.Steps);
                var refs = rw.KeptRefs.Count == 0 ? ""
                    : $"; session refs kept, they fail after a UCA restart (use window+query there): {Format.Clip(string.Join(", ", rw.KeptRefs), 200)}";
                return $"saved {WorkflowStore.Signature(w)}: {rw.Steps.GetArrayLength()} steps" +
                       (rw.Rewritten > 0 ? $", {rw.Rewritten} ref(s) saved as window/element selectors" : "") + refs +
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
                Workflows.Record(w.Name, ok: text.StartsWith(title + " ok", StringComparison.Ordinal));
                return text;
            }
        }
        throw new UcaException(ErrorCodes.BadArgs, "op: run | save | list | get | delete");
    }

    static UcaException NotFound(string? name) =>
        new(ErrorCodes.TargetNotFound, $"no workflow '{name}' (op list shows saved ones)");
}
