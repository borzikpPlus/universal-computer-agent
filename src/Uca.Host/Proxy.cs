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
        // Request id → number of the connection it was written to (0 = not written yet). Only requests written to a
        // connection that broke get "retry": one still waiting to be sent goes to the next connection instead, and must
        // not get both an error and, later, a real answer (the client would retry it and run the action twice).
        var pending = new ConcurrentDictionary<string, int>();
        string? init = null, initialized = null;
        Conn? conn = null;
        int gen = 0;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstStart = true;

        async Task Out(string line)
        {
            await outLock.WaitAsync();
            try { await output.WriteAsync(Utf8.GetBytes(line + "\n")); await output.FlushAsync(); }
            catch (IOException) { /* Claude Code went away: the main loop ends on EOF */ }
            finally { outLock.Release(); }
        }

        /// <summary>Writes to the current connection; returns its number, or 0 if there is none or it broke.</summary>
        async Task<int> ToPipe(string line)
        {
            var c = conn;
            if (c is null) return 0;
            await pipeLock.WaitAsync();
            try { await c.Pipe.WriteAsync(Utf8.GetBytes(line + "\n")); await c.Pipe.FlushAsync(); return c.Gen; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { return 0; }
            finally { pipeLock.Release(); }
        }

        Task Fail(string id, string why) =>
            Out($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":-32000,\"message\":{JsonSerializer.Serialize(why)}}}}}");

        _ = Task.Run(async () =>
        {
            while (true)
            {
                NamedPipeClientStream? p = null;
                try
                {
                    p = await Connect(allowStart: firstStart || !File.Exists(Paths.ExitFlag));
                    if (p is null) { await Task.Delay(2000); continue; }
                    if (firstStart) { firstStart = false; try { File.Delete(Paths.ExitFlag); } catch (IOException) { } }
                    int my = ++gen;
                    // The client's own initialize goes out through the main loop on the first connection; only a
                    // reconnect (daemon restarted) needs the handshake replayed, before any other request can use it.
                    if (my > 1 && init is not null)
                    {
                        var replay = WithId(init, ReinitId) + "\n" + (initialized is null ? "" : initialized + "\n");
                        await p.WriteAsync(Utf8.GetBytes(replay));
                        await p.FlushAsync();
                        Log.Write("proxy: reattached to a restarted daemon");
                    }
                    conn = new Conn(p, my);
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
                    catch (Exception ex) // whatever broke the connection, its requests are swept below
                    {
                        if (ex is not IOException) Log.Error(ex, "proxy reader");
                    }
                    connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    conn = null;
                    await pipeLock.WaitAsync(); // a write in progress finishes (or fails) before the sweep below
                    pipeLock.Release();
                    await p.DisposeAsync();
                    foreach (var (id, sentOn) in pending.ToList())
                        if (sentOn == my && pending.TryRemove(id, out _)) await Fail(id, "UCA daemon restarted during this call; it may or may not have run: check before retrying");
                }
                catch (Exception ex)
                {
                    // Connecting or replaying the handshake failed (the connection was never published). This loop is
                    // the only way back to the daemon: never let it die.
                    Log.Error(ex, "proxy connect");
                    if (p is not null) try { await p.DisposeAsync(); } catch (Exception) { }
                    await Task.Delay(2000);
                }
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
            // Starting the daemon can take a while (an update in progress: up to 30 s, then its own start-up).
            if (!ready.IsCompleted) await Task.WhenAny(ready, Task.Delay(50_000));
            int sentOn = await ToPipe(l);
            if (!request) continue;
            if (sentOn != 0)
            {
                // Its connection broke right after the write and was already swept: answer it here, once.
                if (pending.TryUpdate(id!, sentOn, 0) && conn?.Gen != sentOn && pending.TryRemove(id!, out _))
                    await Fail(id!, "UCA daemon restarted during this call; it may or may not have run: check before retrying");
            }
            else if (pending.TryRemove(id!, out _))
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

    sealed record Conn(Stream Pipe, int Gen);

    static (string? Id, string? Method) Peek(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return (null, null); // batches/scalars: relayed as they are
            string? id = r.TryGetProperty("id", out var i) && i.ValueKind != JsonValueKind.Null ? i.GetRawText() : null;
            string? method = r.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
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
