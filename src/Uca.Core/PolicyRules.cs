using System.Text;
using System.Text.Json;

namespace Uca.Core;

/// <summary>
/// User rules that lift the R3 confirmation for specific action kinds in specific apps/sites, e.g.
/// {"allow":[{"app":"telegram","kind":"send","title~":"Коллега"}]}. Every rule names an app or a host:
/// there is no blanket "allow everything", and "unknown" actions can never be allowed.
/// </summary>
public sealed class PolicyRules
{
    public sealed record AllowRule(string Kind, string? App, string? Host, string? TitleContains)
    {
        public override string ToString() =>
            $"{Kind} в {App ?? Host}" + (TitleContains is null ? "" : $" (окно содержит «{TitleContains}»)");
    }

    public IReadOnlyList<AllowRule> Allow { get; private init; } = [];

    public static readonly PolicyRules Empty = new();

    public static PolicyRules Parse(string json)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }).RootElement.Clone(); }
        catch (JsonException ex) { throw new UcaException(ErrorCodes.BadArgs, $"policy.json is not valid JSON: {ex.Message}"); }
        if (root.ValueKind != JsonValueKind.Object) throw new UcaException(ErrorCodes.BadArgs, "policy.json must be an object {\"allow\":[...]}");

        var rules = new List<AllowRule>();
        if (root.TryGetProperty("allow", out var allow))
        {
            if (allow.ValueKind != JsonValueKind.Array) throw new UcaException(ErrorCodes.BadArgs, "\"allow\" must be an array");
            foreach (var r in allow.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) throw new UcaException(ErrorCodes.BadArgs, "each allow rule must be an object");
                foreach (var p in r.EnumerateObject())
                    if (p.Name is not ("kind" or "app" or "host" or "title~"))
                        throw new UcaException(ErrorCodes.BadArgs, $"unknown field \"{p.Name}\" in allow rule (kind, app, host, title~)");
                string? S(string n)
                {
                    if (!r.TryGetProperty(n, out var v) || v.ValueKind != JsonValueKind.String) return null;
                    // A blank filter would quietly widen the rule to every window.
                    if (v.GetString()?.Trim() is not { Length: > 0 } x) throw new UcaException(ErrorCodes.BadArgs, $"\"{n}\" is empty");
                    // Shown in the approval dialog: line breaks or invisible characters could fake its text.
                    if (x.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format))
                        throw new UcaException(ErrorCodes.BadArgs, $"\"{n}\" contains control or invisible characters");
                    if (x.Length > 100) throw new UcaException(ErrorCodes.BadArgs, $"\"{n}\" is longer than 100 characters");
                    return x;
                }
                var kind = S("kind")?.ToLowerInvariant() ?? throw new UcaException(ErrorCodes.BadArgs, "allow rule needs \"kind\"");
                if (!Kinds.Allowable.Contains(kind))
                    throw new UcaException(ErrorCodes.BadArgs, $"kind \"{kind}\" cannot be allowed (one of: {string.Join(", ", Kinds.Allowable)})");
                var app = S("app")?.Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
                var host = S("host");
                if (app is null && host is null) throw new UcaException(ErrorCodes.BadArgs, "allow rule needs \"app\" or \"host\"");
                if (app is "*" || host is "*") throw new UcaException(ErrorCodes.BadArgs, "wildcards are not allowed: name the app or site");
                // A browser name would allow page scripts on every site.
                if (kind == Kinds.Eval && host is null) throw new UcaException(ErrorCodes.BadArgs, "an \"eval\" rule needs \"host\" (the site), not only an app");
                rules.Add(new AllowRule(kind, app, host, S("title~")));
            }
        }
        return new PolicyRules { Allow = rules };
    }

    /// <summary>The rule that allows this R3 action without confirmation, if any.</summary>
    public AllowRule? Match(ActionContext c, string kind)
    {
        if (kind is Kinds.Unknown or "") return null;
        return Allow.FirstOrDefault(r =>
            r.Kind == kind &&
            (r.App is null || string.Equals(r.App, c.App, StringComparison.OrdinalIgnoreCase)) &&
            (r.Host is null || (c.Host is { } h && (h.Equals(r.Host, StringComparison.OrdinalIgnoreCase) || h.EndsWith("." + r.Host, StringComparison.OrdinalIgnoreCase)))) &&
            (r.TitleContains is null || (c.WindowTitle ?? "").Contains(r.TitleContains, StringComparison.OrdinalIgnoreCase)));
    }

    public string Describe()
    {
        if (Allow.Count == 0) return "правил нет: все рискованные действия требуют подтверждения";
        var sb = new StringBuilder();
        foreach (var r in Allow) sb.Append("• без подтверждения: ").Append(r).Append('\n');
        return sb.ToString().TrimEnd();
    }
}
