using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Uca.Core;

/// <summary>
/// What of a tool call's arguments reaches the journal. Typed text, values and searched-for names are kept only as
/// {len, sha8}: enough to tell calls apart and spot repeats, not enough to read what the user's chats or documents got
/// (the user chose lengths/hashes over the old first-120-characters). Password-field text stays "***", without even a
/// hash, because a short secret's hash is easy to reverse. <see cref="ScrubLine"/> rewrites old entries the same way.
/// </summary>
public static class JournalRedact
{
    public const string Masked = "***";
    const int MaxString = 120, MaxArgsJson = 2000;

    static readonly JsonSerializerOptions Opts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonObject Digest(string s) => new()
    {
        ["len"] = s.Length,
        ["sha8"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..8],
    };

    /// <summary>
    /// Redacted copy-in-place of a call's arguments, size-capped. <paramref name="hidden"/>, when given, collects the
    /// strings it hid: error messages repeat them (a selector's name in "not found"), and <see cref="Text"/> hides them
    /// there too.
    /// </summary>
    public static JsonNode? Args(JsonNode? n, bool secret, List<string>? hidden = null)
    {
        JsonNode? r;
        string json;
        try
        {
            r = Inner(n, secret, hidden);
            json = r?.ToJsonString(Opts) ?? "";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new JsonObject { ["unreadable"] = true }; // duplicate keys: nothing of it can be told apart
        }
        // Capped: already redacted, then clipped; marked as such so a scrub leaves it as it is.
        return json.Length > MaxArgsJson ? new JsonObject { [Clipped] = Format.Clip(json, MaxArgsJson) } : r;
    }

    const string Clipped = "clipped";

    static bool IsClipped(JsonNode? n) => n is JsonObject o && o.Count == 1 && o[Clipped] is JsonValue;

    /// <summary>The strings <see cref="Args"/> hides in these raw arguments (for the messages of the same call).</summary>
    public static List<string> HiddenIn(string argsJson)
    {
        var hidden = new List<string>();
        try { Args(JsonNode.Parse(argsJson), false, hidden); }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { }
        return hidden;
    }

    /// <summary>A string the journal may keep: "***" (already masked) stays, anything else becomes its digest.</summary>
    static JsonNode Hide(string s, bool secret, List<string>? hidden)
    {
        if (s == Masked) return JsonValue.Create(s);
        hidden?.Add(s);
        return secret ? JsonValue.Create(Masked) : Digest(s);
    }

    /// <summary>A digest <see cref="Hide"/> made: left as it is, so scrubbing twice changes nothing.</summary>
    static bool IsDigest(JsonObject o) => o.Count == 2 && o["len"] is JsonValue l && l.TryGetValue<int>(out _)
        && o["sha8"] is JsonValue h && h.TryGetValue<string>(out var x) && x.Length == 8;

    /// <summary>Selector members that are UI vocabulary, not on-screen text (a condition's window is walked on).</summary>
    static readonly string[] SelectorKeep = ["role", "window"];

    static JsonNode? Inner(JsonNode? n, bool secret, List<string>? hidden)
    {
        switch (n)
        {
            case JsonObject o:
                if (IsDigest(o)) return o;
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    var child = o[key];
                    if (secret && key is "text" or "value")
                    {
                        if (child is JsonValue sv && sv.TryGetValue<string>(out var typed)) hidden?.Add(typed);
                        o[key] = Masked;
                        continue;
                    }
                    // A window title names the chat or document (window selectors, wait conditions).
                    if (key is "text" or "value" or "query" or "title" or "title~" && child is JsonValue v && v.TryGetValue<string>(out var str))
                    {
                        o[key] = Hide(str, false, hidden);
                        continue;
                    }
                    // A selector's names can be the very text the agent looks for in a chat; its role is UI vocabulary.
                    // An element condition ({exists:{role,name~}}) is one too.
                    if (key is "query" or "exists" && child is JsonObject q && !IsDigest(q))
                    {
                        HideMembers(q, false, hidden, keep: SelectorKeep);
                        continue;
                    }
                    // Plan variables and workflow arguments are typed through "${x}": hidden like the text they become.
                    if (key is "vars" or "set" or "args" && child is JsonObject vars)
                    {
                        HideMembers(vars, secret, hidden, keep: []);
                        continue;
                    }
                    var red = Inner(child, secret, hidden);
                    if (!ReferenceEquals(red, child)) o[key] = red; // a node can't be re-attached to its own parent
                }
                return o;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    var child = a[i];
                    var red = Inner(child, secret, hidden);
                    if (!ReferenceEquals(red, child)) a[i] = red;
                }
                return a;
            case JsonValue v when v.TryGetValue<string>(out var str) && str.Length > MaxString:
                return JsonValue.Create(Format.Clip(str, MaxString));
        }
        return n;
    }

    static void HideMembers(JsonObject o, bool secret, List<string>? hidden, string[] keep)
    {
        foreach (var name in o.Select(p => p.Key).ToList())
        {
            var child = o[name];
            if (!keep.Contains(name) && child is JsonValue v && v.TryGetValue<string>(out var s)) o[name] = Hide(s, secret, hidden);
            else if (secret && !keep.Contains(name)) o[name] = Masked;
            else
            {
                var red = Inner(child, secret, hidden);
                if (!ReferenceEquals(red, child)) o[name] = red;
            }
        }
    }

    // A label's quoted name ends where the label goes on (" → ", " (rebound)") or ends: a name holding quotes stays whole.
    static readonly Regex LabelName = new("\"(?<v>.*?)\"(?=$| \u2192 | \\()", RegexOptions.Compiled);
    // A message's quoted names: "name" (refs and labels) and «name» (policy wording).
    static readonly Regex QuotedName = new("\"(?<v>[^\"\\n]*)\"|\u00AB(?<v>[^\u00BB\\n]*)\u00BB", RegexOptions.Compiled);
    static readonly Regex TagRx = new("^#[0-9a-f]{8}$", RegexOptions.Compiled);

    static string Tag(string s) => "#" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..8];

    static string TagQuoted(System.Text.RegularExpressions.Match m)
    {
        var v = m.Groups["v"].Value;
        return v.Length == 0 || v == Masked || TagRx.IsMatch(v) ? m.Value : m.Value[0] + Tag(v) + m.Value[^1];
    }

    /// <summary>
    /// A target label the journal may keep (w5.e3 button "Отправить" → w5.e3 button "#1a2b3c4d"): the names and window
    /// titles labels quote are on-screen text (a chat line, a document's title); refs and roles stay for diagnostics.
    /// </summary>
    public static string? Label(string? s) => string.IsNullOrEmpty(s) ? s : LabelName.Replace(s, TagQuoted);

    // A selector or condition dumped into a message: {role:button,name~:Ответить Анне} (Selector.ToString) or
    // {'exists':{'name~':'П…'}} (a condition's raw JSON through Format.Clip, which makes " into '). The values of
    // its text-bearing keys, quoted or not, a clipped quote included; true/false/numbers are not text.
    static readonly Regex DumpedValue = new(
        "(?<pre>(?:^|[{,\\s])(?<q>['\"]?)(?:name[~^/]?|title~?|text|value|query)\\k<q>:)" +
        "(?!(?:true|false|-?\\d+)(?:[,}\\s]|$))(?<v>'[^']*'?|\"[^\"]*\"?|[^,}\\s'\"][^,}]*)", RegexOptions.Compiled);

    static string TagDumped(System.Text.RegularExpressions.Match m)
    {
        var v = m.Groups["v"].Value;
        bool quoted = v[0] is '\'' or '"', closed = quoted && v.Length > 1 && v[^1] == v[0];
        var inner = quoted ? v[1..(closed ? ^1 : ^0)] : v.TrimEnd();
        if (inner.Length == 0 || inner == Masked || TagRx.IsMatch(inner)) return m.Value;
        var tag = Tag(inner);
        return m.Groups["pre"].Value + (quoted ? v[0] + tag + (closed ? v[0].ToString() : "") : tag + v[inner.Length..]);
    }

    /// <summary>
    /// An error message the journal may keep: the strings <see cref="Args"/> hid from the same call ("***" in a password
    /// field), as written and as JSON-escaped (a condition's raw JSON), then the values of dumped selectors and
    /// conditions, then every quoted name, become "#sha8". Hide before clipping: a cut quote is not found.
    /// </summary>
    public static string? Text(string? s, IReadOnlyCollection<string>? hidden = null, bool secret = false)
    {
        if (string.IsNullOrEmpty(s)) return s;
        if (hidden is not null)
            foreach (var h in hidden.Where(h => h.Trim().Length >= 2).Distinct().OrderByDescending(h => h.Length))
            {
                var tag = secret ? Masked : Tag(h);
                // Whole words only: a hidden "menu" must not cut "menuitem" apart.
                foreach (var form in new[] { h, JsonEncodedText.Encode(h).ToString(), h.Replace('"', '\'') }.Distinct())
                    s = Regex.Replace(s, $"(?<![\\p{{L}}\\p{{N}}]){Regex.Escape(form)}(?![\\p{{L}}\\p{{N}}])", tag.Replace("$", "$$"));
            }
        s = DumpedValue.Replace(s, TagDumped);
        return QuotedName.Replace(s, TagQuoted);
    }

    /// <summary>A name kept as its "#sha8" (a window title in a policy record); an existing tag stays.</summary>
    public static string? Name(string? s) => string.IsNullOrEmpty(s) || TagRx.IsMatch(s) ? s : Tag(s);

    /// <summary>
    /// One journal line rewritten to today's rules, or the same string when nothing in it changes (so unchanged files
    /// are left byte-for-byte alone). Already-masked "***" and digests survive, so scrubbing twice is a no-op. An old
    /// size-capped args string holds clipped raw JSON and is digested whole; a line that is not JSON is replaced by a
    /// stub, since what it holds can't be told apart.
    /// </summary>
    public static string ScrubLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return line;
        JsonObject? e;
        try { e = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { e = null; }
        var stub = new JsonObject { ["kind"] = "unreadable", ["len"] = line.Length }.ToJsonString(Opts);
        if (e is null) return stub;
        try { return ScrubEntry(e, line); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return stub; } // duplicate keys
    }

    static string ScrubEntry(JsonObject e, string line)
    {
        bool changed = false;
        var hidden = new List<string>();
        if (e["args"] is { } args && !IsClipped(args))
        {
            var before = args.ToJsonString(Opts);
            var after = args is JsonValue v && v.TryGetValue<string>(out var capped) ? Digest(capped) : Args(args, false, hidden);
            if (after?.ToJsonString(Opts) != before)
            {
                if (!ReferenceEquals(after, args)) e["args"] = after;
                changed = true;
            }
        }
        // Labels and messages of calls and steps, as Label/Text write them now; a policy allowance's window title and
        // reason (its rule is the user's own wording and stays). Other kinds hold none of the user's text.
        var kind = e["kind"] is JsonValue k && k.TryGetValue<string>(out var kk) ? kk : null;
        if (kind is "call" or "step")
        {
            changed |= Rewrite(e, "target", Label);
            changed |= Rewrite(e, "msg", s => Text(s, hidden));
            changed |= Rewrite(e, "ctx", s => Text(s, hidden));
        }
        else if (kind == "policy_allow")
        {
            changed |= Rewrite(e, "title", Name);
            changed |= Rewrite(e, "reason", s => Text(s));
        }
        return changed ? e.ToJsonString(Opts) : line;
    }

    static bool Rewrite(JsonObject e, string key, Func<string, string?> f)
    {
        if (e[key] is not JsonValue v || !v.TryGetValue<string>(out var s) || f(s) is not { } r || r == s) return false;
        e[key] = r;
        return true;
    }

    public sealed record ScrubResult(int Files, int ChangedFiles, int ChangedLines, IReadOnlyList<string> Skipped);

    /// <summary>
    /// Rewrites every *.jsonl in <paramref name="dir"/> through <see cref="ScrubLine"/>. Each changed file is written
    /// next to itself and swapped in, so a crash leaves either the old or the new file, never half of one. A file the
    /// daemon still holds open (today's) can't be swapped and is reported as skipped.
    /// </summary>
    public static ScrubResult ScrubDirectory(string dir)
    {
        int files = 0, changedFiles = 0, changedLines = 0;
        var skipped = new List<string>();
        if (!Directory.Exists(dir)) return new(0, 0, 0, skipped);
        foreach (var f in Directory.EnumerateFiles(dir, "*.jsonl").Order())
        {
            files++;
            var tmp = f + ".scrub";
            try
            {
                var lines = File.ReadAllLines(f, Encoding.UTF8);
                int changed = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    var s = ScrubLine(lines[i]);
                    if (!ReferenceEquals(s, lines[i])) { lines[i] = s; changed++; }
                }
                if (changed == 0) continue;
                File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
                File.Move(tmp, f, overwrite: true);
                changedFiles++;
                changedLines += changed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
                skipped.Add(Path.GetFileName(f));
            }
        }
        return new(files, changedFiles, changedLines, skipped);
    }
}
