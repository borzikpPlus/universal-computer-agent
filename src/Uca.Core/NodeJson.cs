using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Uca.Core;

/// <summary>
/// Element trees as JSON, so tree and token tests run on a fixture corpus instead of the live desktop.
/// Default fields are left out: a 3k-node tree stays small enough to review in a diff.
/// </summary>
public static class NodeJson
{
    // UIA trees nest deeper than System.Text.Json's default limit of 64. Each node level is an object plus an array,
    // so this allows about 500 node levels; a deeper tree throws. Raise it before dumping pathological live trees.
    const int MaxDepth = 1000;

    public static string Write(ElementNode root, bool indented = false)
    {
        using var ms = new MemoryStream();
        // Relaxed escaping keeps Cyrillic and symbols readable in the file instead of \uXXXX.
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
               { Indented = indented, MaxDepth = MaxDepth, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteNode(w, root);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static void WriteNode(Utf8JsonWriter w, ElementNode n)
    {
        w.WriteStartObject();
        w.WriteNumber("id", n.Id);
        w.WriteString("role", n.Role);
        if (n.Name.Length > 0) w.WriteString("name", n.Name);
        if (n.Value is not null) w.WriteString("value", n.Value);
        if (n.AutomationId is not null) w.WriteString("aid", n.AutomationId);
        if (n.ClassName is not null) w.WriteString("class", n.ClassName);
        if (n.Bounds != default)
        {
            w.WriteStartArray("rect");
            w.WriteNumberValue(n.Bounds.X); w.WriteNumberValue(n.Bounds.Y); w.WriteNumberValue(n.Bounds.W); w.WriteNumberValue(n.Bounds.H);
            w.WriteEndArray();
        }
        if (n.Flags != ElementFlags.None) w.WriteString("flags", n.Flags.ToString());
        if (n.Src != ElementSource.Uia) w.WriteString("src", n.Src.ToString().ToLowerInvariant());
        if (n.Conf != 1f) w.WriteNumber("conf", n.Conf);
        if (n.Children.Count > 0)
        {
            w.WriteStartArray("children");
            foreach (var c in n.Children) WriteNode(w, c);
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>
    /// Parses a tree written by <see cref="Write"/>; parent links are restored. Unknown fields, undefined flag names,
    /// wrong value types and a missing id or role are all a <see cref="JsonException"/>: a typo in a fixture must not pass silently.
    /// </summary>
    public static ElementNode Read(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth });
        try { return ReadNode(doc.RootElement, null); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new JsonException(ex.Message, ex);
        }
    }

    static ElementFlags ParseFlags(string? s)
    {
        // Enum.TryParse alone also takes numbers ("99999") and so would accept any bit pattern.
        var parts = (s ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (!parts.All(Enum.GetNames<ElementFlags>().Contains)) throw new JsonException($"unknown flags '{s}'");
        return Enum.Parse<ElementFlags>(s!);
    }

    static ElementSource ParseSource(string? s) => s switch
    {
        "uia" => ElementSource.Uia, "dom" => ElementSource.Dom, "ocr" => ElementSource.Ocr,
        _ => throw new JsonException($"unknown src '{s}'"),
    };

    static ElementNode ReadNode(JsonElement e, ElementNode? parent)
    {
        var n = new ElementNode { Parent = parent };
        bool hasId = false, hasRole = false;
        foreach (var p in e.EnumerateObject())
        {
            var v = p.Value;
            switch (p.Name)
            {
                case "id": n.Id = v.GetInt32(); hasId = true; break;
                case "role": n.Role = v.GetString() ?? ""; hasRole = true; break;
                case "name": n.Name = v.GetString() ?? ""; break;
                case "value": n.Value = v.GetString(); break;
                case "aid": n.AutomationId = v.GetString(); break;
                case "class": n.ClassName = v.GetString(); break;
                case "rect":
                    if (v.GetArrayLength() != 4) throw new JsonException("rect needs [x,y,w,h]");
                    n.Bounds = new Rect(v[0].GetInt32(), v[1].GetInt32(), v[2].GetInt32(), v[3].GetInt32());
                    break;
                case "flags": n.Flags = ParseFlags(v.GetString()); break;
                case "src": n.Src = ParseSource(v.GetString()); break;
                case "conf":
                    n.Conf = v.GetSingle();
                    if (n.Conf is not (>= 0f and <= 1f)) throw new JsonException($"conf {n.Conf} outside 0..1");
                    break;
                case "children":
                    foreach (var c in v.EnumerateArray()) n.Children.Add(ReadNode(c, n));
                    break;
                default: throw new JsonException($"unknown node field '{p.Name}'");
            }
        }
        if (!hasId || !hasRole) throw new JsonException($"node needs id and role: {Format.Clip(e.GetRawText(), 80)}");
        return n;
    }
}
