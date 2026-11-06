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
        agent.BeginCallProbe();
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
        var hidden = new List<string>();
        // Messages quote names and repeat what the args hid: hidden again before clipping (a cut quote is not found).
        string? Msg(string m, int max) => Format.Clip(JournalRedact.Text(m, hidden, s.Secret), max);
        var e = new Dictionary<string, object?>
        {
            ["kind"] = "call", ["sid"] = s.Id, ["client"] = server.ClientInfo?.Name, ["tool"] = tool,
            ["args"] = JournalRedact.Args(JsonNode.Parse(args.GetRawText()), s.Secret, hidden), ["ms"] = ms, ["ok"] = r.IsError != true,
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
            e["msg"] = Msg(colon > 0 ? lines[0][(colon + 1)..] : lines[0], 300);
            if (lines.Length > 1 && lines[1].StartsWith("ctx:")) e["ctx"] = Msg(lines[1][4..], 300);
        }
        else if (lines[0].Contains(" FAILED at step"))
        {
            // run/workflow: report the failing step(s).
            e["ok"] = false;
            e["code"] = "RUN_FAILED";
            // Each line on its own: a stray quote in one must not pair with the next line's.
            e["msg"] = Msg(string.Join(" | ", lines.Where(l => l.Contains(" ERR ")).Take(3).Select(l => JournalRedact.Text(l, hidden, s.Secret))), 400);
        }
        return e;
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
                    var content = new List<ContentBlock> { new TextContentBlock { Text = Format.Clamp(text.TrimEnd()) } };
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

    // Clamped: Claude Code spills a result over ~50k chars to a file the model must then read back.
    static CallToolResult Text(string t) => new() { Content = [new TextContentBlock { Text = Format.Clamp(t.TrimEnd()) }] };
    static CallToolResult Error(string t) => new() { Content = [new TextContentBlock { Text = Format.Clamp(t.TrimEnd()) }], IsError = true };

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
