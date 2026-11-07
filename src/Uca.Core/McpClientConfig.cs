using System.Text.Json;
using System.Text.Json.Nodes;

namespace Uca.Core;

/// <summary>
/// P5.T1: the "mcpServers" entry of an MCP client's JSON config (Claude Desktop's claude_desktop_config.json and the
/// clients that copied its format), changed without touching the rest of the user's file. stdio only.
/// </summary>
public static class McpClientConfig
{
    static readonly JsonDocumentOptions Read = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly JsonSerializerOptions Write = new() { WriteIndented = true };

    /// <summary>
    /// The config with the server <paramref name="name"/> set to run <paramref name="command"/> with <paramref name="args"/>;
    /// every other key and server is kept. Null or blank text starts a new file.
    /// </summary>
    /// <exception cref="FormatException">The file is not a JSON object (or its mcpServers is not one): left alone.</exception>
    public static string WithServer(string? json, string name, string command, IReadOnlyList<string> args)
    {
        var root = Parse(json) ?? new JsonObject();
        var servers = root["mcpServers"] switch
        {
            null => (JsonObject)(root["mcpServers"] = new JsonObject()),
            JsonObject o => o,
            _ => throw new FormatException("its \"mcpServers\" is not a JSON object"),
        };
        servers[name] = new JsonObject { ["command"] = command, ["args"] = new JsonArray([.. args.Select(a => (JsonNode)a)]) };
        return root.ToJsonString(Write);
    }

    /// <summary>The config without the server <paramref name="name"/>, or null when it has no such entry (nothing to write).</summary>
    /// <exception cref="FormatException">The file is not a JSON object: left alone.</exception>
    public static string? WithoutServer(string? json, string name)
    {
        if (Parse(json) is not { } root || root["mcpServers"] is not JsonObject servers || !servers.Remove(name)) return null;
        return root.ToJsonString(Write);
    }

    static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonNode? node;
        try { node = JsonNode.Parse(json, documentOptions: Read); }
        catch (JsonException ex) { throw new FormatException("it is not valid JSON: " + ex.Message, ex); }
        return node as JsonObject ?? throw new FormatException("it is not a JSON object");
    }
}
