using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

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

    /// <summary>Redacted copy-in-place of a call's arguments, size-capped.</summary>
    public static JsonNode? Args(JsonNode? n, bool secret)
    {
        var r = Inner(n, secret);
        var json = r?.ToJsonString(Opts) ?? "";
        return json.Length > MaxArgsJson ? JsonValue.Create(Format.Clip(json, MaxArgsJson)) : r;
    }

    /// <summary>A string the journal may keep: "***" (already masked) stays, anything else becomes its digest.</summary>
    static JsonNode Hide(string s, bool secret) => secret ? JsonValue.Create(Masked) : s == Masked ? JsonValue.Create(s) : Digest(s);

    static JsonNode? Inner(JsonNode? n, bool secret)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    var child = o[key];
                    if (secret && key is "text" or "value") { o[key] = Masked; continue; }
                    if (key is "text" or "value" or "query" && child is JsonValue v && v.TryGetValue<string>(out var str))
                    {
                        o[key] = Hide(str, false);
                        continue;
                    }
                    // A selector's names can be the very text the agent looks for in a chat; its role is UI vocabulary.
                    if (key is "query" && child is JsonObject q)
                    {
                        HideMembers(q, false, keep: "role");
                        continue;
                    }
                    // Plan variables and workflow arguments are typed through "${x}": hidden like the text they become.
                    if (key is "vars" or "set" or "args" && child is JsonObject vars)
                    {
                        HideMembers(vars, secret, keep: null);
                        continue;
                    }
                    var red = Inner(child, secret);
                    if (!ReferenceEquals(red, child)) o[key] = red; // a node can't be re-attached to its own parent
                }
                return o;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    var child = a[i];
                    var red = Inner(child, secret);
                    if (!ReferenceEquals(red, child)) a[i] = red;
                }
                return a;
            case JsonValue v when v.TryGetValue<string>(out var str) && str.Length > MaxString:
                return JsonValue.Create(Format.Clip(str, MaxString));
        }
        return n;
    }

    static void HideMembers(JsonObject o, bool secret, string? keep)
    {
        foreach (var name in o.Select(p => p.Key).ToList())
        {
            if (name == keep) continue;
            var child = o[name];
            if (child is JsonValue v && v.TryGetValue<string>(out var s)) o[name] = Hide(s, secret);
            else if (secret) o[name] = Masked;
            else
            {
                var red = Inner(child, secret);
                if (!ReferenceEquals(red, child)) o[name] = red;
            }
        }
    }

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
        if (e is null) return new JsonObject { ["kind"] = "unreadable", ["len"] = line.Length }.ToJsonString(Opts);
        if (e["args"] is not { } args) return line;
        var before = args.ToJsonString(Opts);
        var after = args is JsonValue v && v.TryGetValue<string>(out var capped) ? Digest(capped) : Args(args, false);
        if (after?.ToJsonString(Opts) == before) return line;
        if (!ReferenceEquals(after, args)) e["args"] = after;
        return e.ToJsonString(Opts);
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
