using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Uca.Host;

/// <summary>
/// What Claude Code launches (`uca mcp`). Relays newline-delimited JSON-RPC between stdio and the daemon pipe.
/// When the daemon goes away (update, crash) it reconnects — starting the daemon if needed — replays the client's
/// initialize handshake and fails only the requests that were in flight, so the Claude session survives restarts.
/// </summary>
static class Proxy
{
    const string ReinitId = "uca-proxy-reinit";
    static readonly UTF8Encoding Utf8 = new(false);

    public static int Run() => RunAsync().GetAwaiter().GetResult();

    static async Task<int> RunAsync()
    {
        var input = new StreamReader(Console.OpenStandardInput(), Utf8);
        var output = Console.OpenStandardOutput();
        var outLock = new SemaphoreSlim(1, 1);
        var pipeLock = new SemaphoreSlim(1, 1);
        var pending = new ConcurrentDictionary<string, byte>();
        string? init = null, initialized = null;
        Stream? pipe = null;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstStart = true;

        async Task Out(string line)
        {
            await outLock.WaitAsync();
            try { await output.WriteAsync(Utf8.GetBytes(line + "\n")); await output.FlushAsync(); }
            finally { outLock.Release(); }
        }

        async Task<bool> ToPipe(string line)
        {
            var p = pipe;
            if (p is null) return false;
            await pipeLock.WaitAsync();
            try { await p.WriteAsync(Utf8.GetBytes(line + "\n")); await p.FlushAsync(); return true; }
            catch (IOException) { return false; }
            finally { pipeLock.Release(); }
        }

        Task Fail(string id, string why) =>
            Out($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":-32000,\"message\":{JsonSerializer.Serialize(why)}}}}}");

        _ = Task.Run(async () =>
        {
            while (true)
            {
                var p = await Connect(allowStart: firstStart || !File.Exists(Paths.ExitFlag));
                if (p is null) { await Task.Delay(2000); continue; }
                if (firstStart) { firstStart = false; try { File.Delete(Paths.ExitFlag); } catch (IOException) { } }
                pipe = p;
                if (init is not null)
                {
                    await ToPipe(WithId(init, ReinitId));
                    if (initialized is not null) await ToPipe(initialized);
                    Log.Write("proxy: reattached to a restarted daemon");
                }
                connected.TrySetResult();
                try
                {
                    var reader = new StreamReader(p, Utf8);
                    string? line;
                    while ((line = await reader.ReadLineAsync()) is not null)
                    {
                        var (id, method) = Peek(line);
                        if (id == $"\"{ReinitId}\"") continue; // answer to our replayed handshake
                        if (id is not null && method is null) pending.TryRemove(id, out _);
                        await Out(line);
                    }
                }
                catch (IOException) { }
                pipe = null;
                connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await p.DisposeAsync();
                foreach (var id in pending.Keys.ToList())
                    if (pending.TryRemove(id, out _)) await Fail(id, "UCA daemon restarted during this call; retry it");
            }
        });

        string? l;
        while ((l = await input.ReadLineAsync()) is not null)
        {
            if (l.Length == 0) continue;
            var (id, method) = Peek(l);
            if (method == "initialize") init = l;
            else if (method == "notifications/initialized") initialized = l;
            bool request = id is not null && method is not null;
            if (request) pending[id!] = 0;
            var ready = connected.Task;
            if (!ready.IsCompleted) await Task.WhenAny(ready, Task.Delay(20000));
            if (!await ToPipe(l) && request && pending.TryRemove(id!, out _))
                await Fail(id!, File.Exists(Paths.ExitFlag)
                    ? "UCA was stopped by the user (tray → Exit); ask them to start it again"
                    : "UCA daemon is not available; retry in a few seconds");
        }
        return 0; // Claude Code closed the session
    }

    /// <summary>Connects to the daemon pipe; starts the daemon if allowed and no update is in progress.</summary>
    static async Task<NamedPipeClientStream?> Connect(bool allowStart)
    {
        var p = new NamedPipeClientStream(".", Paths.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        if (await TryConnect(p, 400)) return p;
        if (!allowStart) { await p.DisposeAsync(); return null; }
        // An installer is replacing files: starting now would run the old build.
        for (int i = 0; i < 300 && File.Exists(Paths.UpdatingFlag); i++) await Task.Delay(100);
        if (await TryConnect(p, 200)) return p;
        // ShellExecute: the daemon must not inherit Claude Code's stdio handles.
        // No WindowStyle.Hidden: Windows applies a hidden start to the first window the process shows — that was
        // the confirmation dialog, which then never appeared. uca.exe has no window of its own anyway.
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "daemon") { UseShellExecute = true });
        if (await TryConnect(p, 15000)) return p;
        Log.Write("proxy: daemon did not come up");
        await p.DisposeAsync();
        return null;
    }

    static async Task<bool> TryConnect(NamedPipeClientStream pipe, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            try
            {
                await pipe.ConnectAsync(Math.Max(50, ms - (int)sw.ElapsedMilliseconds));
                return true;
            }
            catch (TimeoutException) { return false; }
            catch (IOException) { await Task.Delay(100); }
        }
        return false;
    }

    static (string? Id, string? Method) Peek(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            string? id = r.TryGetProperty("id", out var i) && i.ValueKind != JsonValueKind.Null ? i.GetRawText() : null;
            string? method = r.TryGetProperty("method", out var m) ? m.GetString() : null;
            return (id, method);
        }
        catch (JsonException) { return (null, null); }
    }

    static string WithId(string line, string id)
    {
        var node = JsonNode.Parse(line)!;
        node["id"] = id;
        return node.ToJsonString();
    }
}
