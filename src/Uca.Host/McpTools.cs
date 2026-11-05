using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Uca.Core;

namespace Uca.Host;

/// <summary>The dispatcher; the tool text itself lives in <see cref="ToolText"/>.</summary>
static class McpTools
{
    static List<Tool> List(IReadOnlyList<ToolDef> defs) => defs.Select(d => new Tool
    {
        Name = d.Name,
        Description = d.Description,
        InputSchema = JsonDocument.Parse(d.Schema).RootElement.Clone(),
        Annotations = new ToolAnnotations { ReadOnlyHint = d.ReadOnly, DestructiveHint = !d.ReadOnly, OpenWorldHint = true },
        // Loaded with the session instead of via tool search: saves a model round trip on first use.
        Meta = new System.Text.Json.Nodes.JsonObject { ["anthropic/alwaysLoad"] = true },
    }).ToList();

    /// <summary>Every call lands in the journal with redacted args, outcome and timing (see `uca log` / `uca report`).</summary>
    public static async ValueTask<CallToolResult> Call(Agent agent, Session s, McpServer server, CallToolRequestParams p, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var args = p.Arguments is null ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.SerializeToElement(p.Arguments);
        // This call's own password flag: calls of one client run in parallel (read-only tools) and must not reset each other's.
        Session.BeginCall();
        Agent.BeginCallLedger();
        var gap = s.Gaps.Begin(Environment.TickCount64);
        CallToolResult result;
        agent.CallStarted();
        try { result = await CallCore(agent, s, server, p, args, ct); }
        finally
        {
            s.Gaps.End(Environment.TickCount64);
            agent.CallEnded();
        }
        try
        {
            var e = CallEntry(s, server, p.Name, args, result, sw.ElapsedMilliseconds);
            e["gap_ms"] = gap;
            agent.TakeCallLedger(e);
            agent.Journal.Write(e);
        }
        catch (Exception ex) { Log.Error(ex, "journal"); }
        return result;
    }

    static Dictionary<string, object?> CallEntry(Session s, McpServer server, string tool, JsonElement args, CallToolResult r, long ms)
    {
        var text = r.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "";
        var e = new Dictionary<string, object?>
        {
            ["kind"] = "call", ["sid"] = s.Id, ["client"] = server.ClientInfo?.Name, ["tool"] = tool,
            ["args"] = Redact(JsonNode.Parse(args.GetRawText()), s.Secret), ["ms"] = ms, ["ok"] = r.IsError != true,
            ["out_chars"] = text.Length, ["images"] = r.Content.Count(c => c is ImageContentBlock),
            // Context cost as the model pays it: every text block, and each image by its pixel size.
            ["out_tok"] = r.Content.OfType<TextContentBlock>().Sum(t => TokenMeter.Out(t.Text)),
            ["img_tok"] = r.Content.OfType<ImageContentBlock>().Sum(i => TokenMeter.Image(i.DecodedData.Span)),
        };
        var lines = text.Split('\n');
        if (r.IsError == true && lines[0].StartsWith("ERR "))
        {
            int colon = lines[0].IndexOf(':');
            e["code"] = colon > 4 ? lines[0][4..colon] : lines[0][4..];
            e["msg"] = Format.Clip(colon > 0 ? lines[0][(colon + 1)..] : lines[0], 300);
            if (lines.Length > 1 && lines[1].StartsWith("ctx:")) e["ctx"] = Format.Clip(lines[1][4..], 300);
        }
        else if (lines[0].Contains(" FAILED at step"))
        {
            // run/workflow: report the failing step(s).
            e["ok"] = false;
            e["code"] = "RUN_FAILED";
            e["msg"] = Format.Clip(string.Join(" | ", lines.Where(l => l.Contains(" ERR ")).Take(3)), 400);
        }
        return e;
    }

    /// <summary>Strings clipped, secrets (typed into password fields) masked, whole thing size-capped.</summary>
    static JsonNode? Redact(JsonNode? n, bool secret)
    {
        var r = RedactInner(n, secret);
        var json = r?.ToJsonString() ?? "";
        return json.Length > 2000 ? JsonValue.Create(Format.Clip(json, 2000)) : r;
    }

    static JsonNode? RedactInner(JsonNode? n, bool secret)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    if (secret && key is "text" or "value") { o[key] = "***"; continue; }
                    // A password can also arrive as a plan variable or workflow argument ("text":"${pw}").
                    if (secret && key is "vars" or "set" or "args" && o[key] is JsonObject vars)
                    {
                        foreach (var name in vars.Select(p => p.Key).ToList()) vars[name] = "***";
                        continue;
                    }
                    var child = o[key];
                    var red = RedactInner(child, secret);
                    if (!ReferenceEquals(red, child)) o[key] = red; // a node can't be re-attached to its own parent
                }
                return o;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    var child = a[i];
                    var red = RedactInner(child, secret);
                    if (!ReferenceEquals(red, child)) a[i] = red;
                }
                return a;
            case JsonValue v when v.TryGetValue<string>(out var str) && str.Length > 120:
                return JsonValue.Create(Format.Clip(str, 120));
        }
        return n;
    }

    static async ValueTask<CallToolResult> CallCore(Agent agent, Session s, McpServer server, CallToolRequestParams p, JsonElement args, CancellationToken ct)
    {
        try
        {
            switch (p.Name)
            {
                case "observe": return Text(await agent.ObserveAsync(s, args, ct));
                case "act": return Text(await Task.Run(() => agent.Act(s, args, ct), ct));
                case "wait": return Text(await agent.Wait(s, args, ct));
                case "run" or "workflow":
                {
                    IProgress<(int, int)>? progress = null;
                    if (p.ProgressToken is { } token)
                        progress = new Progress<(int Done, int Total)>(x => _ = server.NotifyProgressAsync(token,
                            new ModelContextProtocol.ProgressNotificationValue { Progress = x.Done, Total = x.Total }, cancellationToken: ct));
                    return Text(p.Name == "run"
                        ? await Task.Run(() => agent.Run(s, args, progress, ct), ct)
                        : await Task.Run(() => agent.Workflow(s, args, progress, ct), ct));
                }
                case "capture":
                {
                    var (text, img, mime) = await Task.Run(() => agent.CaptureTool(s, args), ct);
                    var content = new List<ContentBlock> { new TextContentBlock { Text = text.TrimEnd() } };
                    if (img is not null) content.Add(ImageContentBlock.FromBytes(img, mime));
                    return new CallToolResult { Content = content };
                }
                default:
                    return Error($"ERR BAD_ARGS: unknown tool {p.Name}");
            }
        }
        catch (UcaException ex) { return Error(agent.ErrorText(s, ex)); }
        catch (OperationCanceledException) { return Error("ERR CANCELLED"); }
        catch (Exception ex)
        {
            Log.Error(ex, $"tool {p.Name}");
            return Error($"ERR INTERNAL: {ex.GetType().Name}: {ex.Message}");
        }
    }

    static CallToolResult Text(string t) => new() { Content = [new TextContentBlock { Text = t.TrimEnd() }] };
    static CallToolResult Error(string t) => new() { Content = [new TextContentBlock { Text = t.TrimEnd() }], IsError = true };

    public static McpServerOptions Options(Agent agent, Session s)
    {
        // Saved workflows are listed right in the tool description, so the model knows them without a call;
        // the list is frozen at the session's first tools/list so a mid-session save keeps the client's prompt cache.
        var text = new SessionToolText(() => agent.Workflows.Summary(12));
        return new()
        {
            ServerInfo = new Implementation { Name = "uca", Version = typeof(McpTools).Assembly.GetName().Version?.ToString(3) ?? "0.1.0" },
            ServerInstructions = ToolText.Instructions,
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = List(text.Defs) }),
                CallToolHandler = (ctx, ct) => Call(agent, s, ctx.Server, ctx.Params!, ct),
            },
        };
    }
}
