using System.Text.Json;
using System.Text.Json.Nodes;

namespace Uca.Core;

/// <summary>
/// A plan that worked, made into one that still works after a restart: each step whose session ref (w5, w5.e12, e12)
/// was recorded as it ran gets that step's <see cref="Locator"/> instead ({window:{process,class,title~?}, query}). A
/// confirmed action's step also gets the recorded title on a window selector it already had. Steps are keyed by
/// their JSON pointer ("/2", "/3/then/0", "/4/steps/1"); a read or foreach step's own target is the one under "read"
/// or "foreach". Running
/// it twice changes nothing more. What still holds a session ref afterwards is listed, for the save to say so.
/// </summary>
public static class PlanRewrite
{
    /// <param name="KeptRefs">Every session ref left, as "step N: ref".</param>
    /// <param name="Unsafe">Those that would name another thing after a restart rather than fail: element, capture and
    /// tab refs (their numbers start over; a window ref belongs to one window and fails once it is gone).</param>
    public sealed record Result(JsonElement Steps, int Rewritten, IReadOnlyList<string> KeptRefs, IReadOnlyList<string> Unsafe);

    static bool IsWindowOnly(string s) => Ref.TryParse(s, out var r) && r.Scope == 'w' && !r.HasItem;

    /// <summary>A desktop session ref a locator can replace: w9, w9.e3 or a bare e3.</summary>
    public static bool IsWindowRef(string? s) =>
        s is not null && (Ref.TryParse(s, out var r) && r.Scope == 'w' && r.Item is '\0' or 'e'
                          || s.Length > 1 && s[0] == 'e' && s.AsSpan(1).ToString().All(char.IsAsciiDigit));

    public static Result Rewrite(JsonElement steps, IReadOnlyDictionary<string, Locator> located)
    {
        var root = JsonNode.Parse(steps.GetRawText()) as JsonArray ?? throw new UcaException(ErrorCodes.BadArgs, "steps must be an array");
        int rewritten = 0;
        foreach (var (ptr, loc) in located)
        {
            if (At(root, ptr) is not JsonObject step) continue;
            var scope = step["read"] as JsonObject ?? step["foreach"] as JsonObject ?? step;
            if (Str(scope, "target") is { } target && IsWindowRef(target))
            {
                // The agent's own query on a window ref already is a locator (often a sturdier one: "^(Файл|File)$");
                // an element ref's query searched inside that element, which only the element picked then can stand for.
                bool elementRef = !IsWindowOnly(target);
                if (elementRef && !loc.HasElement) continue; // the window alone would widen the step to all of it: kept
                scope.Remove("target");
                scope["window"] = loc.Window();
                if (loc.Query() is { } q && (elementRef || scope["query"] is null))
                {
                    scope["query"] = q;
                    step.Remove("at"); // a point that hit this element: acted on in the background through it
                }
                rewritten++;
            }
            else if (loc.TitleContains is { } title && scope["window"] is JsonObject win && win["title"] is null && win["title~"] is null)
            {
                win["title~"] = title;
                rewritten++;
            }
        }
        var kept = new List<(string Where, string Ref)>();
        for (int i = 0; i < root.Count; i++) Refs(root[i], $"step {i + 1}", kept);
        return new(JsonSerializer.SerializeToElement(root), rewritten,
            [.. kept.Select(k => $"{k.Where}: {k.Ref}")], [.. kept.Where(k => !IsWindowOnly(k.Ref)).Select(k => $"{k.Where}: {k.Ref}")]);
    }

    static JsonNode? At(JsonNode root, string ptr)
    {
        JsonNode? n = root;
        foreach (var part in ptr.Split('/', StringSplitOptions.RemoveEmptyEntries))
            n = n switch
            {
                JsonArray a when int.TryParse(part, out var i) && i >= 0 && i < a.Count => a[i],
                JsonObject o => o[part],
                _ => null,
            };
        return n;
    }

    static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Every session ref left in a step (targets, read targets, drag ends, conditions), nested steps included.</summary>
    static void Refs(JsonNode? n, string where, List<(string, string)> kept)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (key, child) in o)
                {
                    // Window, element, tab and capture refs all start over with the session (or the browser).
                    if (child is JsonValue v && v.TryGetValue<string>(out var s) && key is "target" or "to" or "window" or "gone" or "changed"
                        && (Ref.TryParse(s, out _) || IsWindowRef(s)))
                        kept.Add((where, s));
                    else Refs(child, where, kept);
                }
                break;
            case JsonArray a:
                foreach (var c in a) Refs(c, where, kept);
                break;
        }
    }
}
