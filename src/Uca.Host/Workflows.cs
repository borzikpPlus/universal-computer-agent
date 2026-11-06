using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Uca.Core;

namespace Uca.Host;

/// <summary>
/// Saved plans ("workflows"): a run that worked once becomes a named, parametrised recipe that replays in one call,
/// without the model re-discovering the UI. Stored as JSON files; no secrets are ever written here because
/// steps only contain what the model sent (password fields are typed by the user, R3 actions still ask).
/// </summary>
public sealed partial class WorkflowStore(string dir)
{
    public sealed class Workflow
    {
        public required string Name { get; init; }
        public string? Description { get; set; }
        public string[] Params { get; set; } = [];
        public required JsonElement Steps { get; set; }
        public int Runs { get; set; }
        public int Fails { get; set; }
        /// <summary>Failures in a row; at <see cref="DemoteAfter"/> the workflow leaves the tool description (P1.T11).</summary>
        public int Streak { get; set; }
        public string? LastRun { get; set; }
        public string Created { get; init; } = DateTimeOffset.Now.ToString("O");
    }

    static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    readonly Lock _lock = new();

    [GeneratedRegex(@"^[\p{L}\p{N} _\-.]{1,60}$")]
    private static partial Regex NameOk();

    [GeneratedRegex(@"\$\{([\p{L}\p{N}_\-]+)\}")]
    private static partial Regex VarRef();

    static string Check(string? name)
    {
        name = name?.Trim();
        if (name is null || !NameOk().IsMatch(name))
            throw new UcaException(ErrorCodes.BadArgs, "workflow name: 1-60 letters, digits, space, _ - .");
        return name;
    }

    string PathOf(string name) => Path.Combine(dir, name.ToLowerInvariant() + ".json");

    /// <summary>${names} used by the steps that the steps do not produce themselves (read/set).</summary>
    public static string[] ParamsOf(JsonElement steps)
    {
        // Matched in the string values, not the raw JSON: re-serialized arguments escape non-ASCII, so ${имя} would be
        // "${имя}" there and never be found.
        var used = new List<string>();
        var produced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Scan(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Scan(x);
            else if (e.ValueKind == JsonValueKind.String) used.AddRange(VarRef().Matches(e.GetString()!).Select(m => m.Groups[1].Value));
            else if (e.ValueKind == JsonValueKind.Object)
            {
                if (A.Str(e, "as") is { } a && A.Get(e, "read") is not null) produced.Add(a);
                if (A.Get(e, "foreach") is not null) produced.Add("item"); // each round's element, not an argument
                if (A.Obj(e, "set") is { } set) foreach (var p in set.EnumerateObject()) produced.Add(p.Name);
                foreach (var p in e.EnumerateObject()) Scan(p.Value);
            }
        }
        Scan(steps);
        return used.Distinct(StringComparer.OrdinalIgnoreCase).Where(u => !produced.Contains(u)).ToArray();
    }

    public Workflow Save(string? name, string? description, JsonElement steps)
    {
        var n = Check(name);
        if (steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() == 0)
            throw new UcaException(ErrorCodes.BadArgs, "workflow needs non-empty steps");
        var w = new Workflow { Name = n, Description = description, Steps = steps.Clone(), Params = ParamsOf(steps) };
        lock (_lock)
        {
            Directory.CreateDirectory(dir);
            if (Get(n) is { } old) { w.Runs = old.Runs; w.Fails = old.Fails; }
            File.WriteAllText(PathOf(n), JsonSerializer.Serialize(w, Opts));
        }
        return w;
    }

    public Workflow? Get(string name)
    {
        var p = PathOf(Check(name));
        lock (_lock) return File.Exists(p) ? JsonSerializer.Deserialize<Workflow>(File.ReadAllText(p), Opts) : null;
    }

    public List<Workflow> List()
    {
        lock (_lock)
        {
            if (!Directory.Exists(dir)) return [];
            var list = new List<Workflow>();
            foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
            {
                try { if (JsonSerializer.Deserialize<Workflow>(File.ReadAllText(f), Opts) is { } w) list.Add(w); }
                catch (JsonException) { /* hand-edited and broken: skip */ }
            }
            return list.OrderByDescending(w => w.Runs).ThenBy(w => w.Name).ToList();
        }
    }

    public bool Delete(string name)
    {
        var p = PathOf(Check(name));
        lock (_lock)
        {
            if (!File.Exists(p)) return false;
            File.Delete(p);
            return true;
        }
    }

    /// <summary>
    /// Two failures in a row: the app changed under the recipe. It is no longer offered in the tool description (the
    /// model would keep picking a broken recipe), stays runnable by name, and one clean run (or a new save) brings it back.
    /// </summary>
    public const int DemoteAfter = 2;

    public static bool Demoted(Workflow w) => w.Streak >= DemoteAfter;

    public void Record(string name, bool ok, bool byUser = false)
    {
        lock (_lock)
        {
            if (Get(name) is not { } w) return;
            w.Runs++;
            if (!ok && !byUser) w.Fails++;
            if (!byUser) w.Streak = ok ? 0 : w.Streak + 1;
            w.LastRun = DateTimeOffset.Now.ToString("O");
            File.WriteAllText(PathOf(w.Name), JsonSerializer.Serialize(w, Opts));
        }
    }

    public static string Signature(Workflow w) =>
        $"{w.Name}({string.Join(", ", w.Params)})";

    public string Summary(int max)
    {
        var all = List().Where(w => !Demoted(w)).ToList();
        if (all.Count == 0) return "";
        var sb = new StringBuilder(" Saved: ");
        sb.Append(string.Join("; ", all.Take(max).Select(w => Signature(w) + (w.Description is { Length: > 0 } d ? " — " + Format.Clip(d, 50) : ""))));
        if (all.Count > max) sb.Append($"; +{all.Count - max} more (op list)");
        return sb.ToString();
    }
}
