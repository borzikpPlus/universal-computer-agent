using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Uca.Core;

namespace Uca.Host;

/// <param name="Agent">In UCA's own browser window (P3.T10e), not one of the user's, as the extension knows it.</param>
/// <param name="Conn">The browser connection it belongs to: window ids are per connection.</param>
public sealed record TabInfo(string Ref, int TabId, int WindowId, string Browser, string Title, string Url, bool Active, string Status,
    bool Agent = false, int Conn = 0);

/// <summary>
/// Browser side of the daemon. Each connected browser (extension → native host → this pipe) is one connection;
/// tabs get stable refs tN. Frames are native-messaging style: 4-byte little-endian length + UTF-8 JSON.
/// </summary>
public sealed class BrowserHub
{
    public static readonly string PipeName = Paths.Pipe + "-br";
    /// <summary>The extensions attached now, for `uca doctor` (P3.T10a): rewritten on every hello and disconnect.</summary>
    public static readonly string StatusFile = Path.Combine(Paths.Data, "bridge.json");

    /// <summary>How bridge.json names the daemon's start, so doctor can tell a live daemon's file from a dead one's.</summary>
    public static string Stamp(DateTime start) => start.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");

    static int _connSerial;

    sealed class Conn(Stream pipe)
    {
        /// <summary>Tells two connected instances of one browser apart (their window ids overlap).</summary>
        public readonly int Serial = Interlocked.Increment(ref _connSerial);
        public readonly Stream Pipe = pipe;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> Pending = new();
        public int NextId;
        public string Browser = "browser";
        public string? Version;
        /// <summary>The bridge protocol its hello named (0: an extension older than the number); -1 before its hello.</summary>
        public int Bridge = -1;
        public bool DomSeen;
        public List<JsonElement> Tabs = [];
    }

    readonly Dictionary<string, List<long>> _reloadAsked = [];
    TaskCompletionSource _dom = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes on the next DOM change a watched tab reports (P3.T10b): waits on tabs check again then.</summary>
    public Task NextDom { get { lock (_lock) return _dom.Task; } }

    /// <summary>When each watched tab's page last reported a DOM change (TickCount64), by connection and tab id.</summary>
    readonly ConcurrentDictionary<(int Conn, int Tab), long> _domAt = new();

    /// <summary>The last DOM change tN's page reported while watched; 0 when none (or tN is gone).</summary>
    public long LastDomIn(int tabRef)
    {
        lock (_lock)
            return _tabsByRef.TryGetValue(tabRef, out var v) && _conns.Contains(v.Conn) ? _domAt.GetValueOrDefault((v.Conn.Serial, v.TabId)) : 0;
    }

    void SignalDom()
    {
        TaskCompletionSource old;
        lock (_lock) (old, _dom) = (_dom, new(TaskCreationOptions.RunContinuationsAsynchronously));
        old.TrySetResult();
    }
    readonly Lock _statusLock = new();

    void WriteStatus()
    {
        try
        {
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            lock (_statusLock) // the state read and written as one: a hello and a disconnect at once never leave the older one
            {
                object[] conns;
                lock (_lock) conns = [.. _conns.Where(c => c.Bridge >= 0).Select(c => new { browser = c.Browser, version = c.Version, bridge = c.Bridge })];
                var json = JsonSerializer.Serialize(new { pid = Environment.ProcessId, started = Stamp(me.StartTime), conns });
                var tmp = StatusFile + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, StatusFile, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a diagnostic, never the bridge's failure */ }
    }

    readonly Lock _lock = new();
    readonly List<Conn> _conns = [];
    readonly Dictionary<(Conn, int), int> _tabRefs = [];
    readonly Dictionary<int, (Conn Conn, int TabId)> _tabsByRef = [];
    int _nextTab = 1;
    string? _nextTabFile;

    public event Action? Changed;

    public bool Connected { get { lock (_lock) return _conns.Count > 0; } }

    public async Task RunAsync(CancellationToken ct)
    {
        _ = Task.Run(() => KeepAlive(ct), ct);
        while (!ct.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(ct); }
            catch (IOException)
            {
                // A client that connected and dropped at once (a browser closing): one bad pipe must not end the hub.
                await pipe.DisposeAsync();
                await Task.Delay(200, ct);
                continue;
            }
            catch { await pipe.DisposeAsync(); throw; }
            _ = Task.Run(() => Serve(pipe, ct), ct);
        }
    }

    async Task KeepAlive(CancellationToken ct)
    {
        // Firefox may unload an idle event page; a message every 20 s keeps the bridge alive.
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(20_000, ct);
            Conn[] conns;
            lock (_lock) conns = [.. _conns];
            foreach (var c in conns) _ = Write(c, new { type = "ping" });
        }
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var c = new Conn(pipe);
        lock (_lock) _conns.Add(c);
        await Write(c, new { type = "ready" });
        try
        {
            while (!ct.IsCancellationRequested && await ReadFrame(pipe, ct) is { } frame)
            {
                using var doc = JsonDocument.Parse(frame);
                var m = doc.RootElement.Clone();
                if (m.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                {
                    if (c.Pending.TryRemove(idEl.GetInt32(), out var tcs)) tcs.TrySetResult(m);
                    continue;
                }
                switch (A.Str(m, "type"))
                {
                    case "hello":
                        c.Browser = A.Str(m, "browser") ?? "browser";
                        c.Version = A.Str(m, "version");
                        c.Bridge = Math.Max(0, A.Int(m, "bridge") ?? 0);
                        Log.Write($"browser connected: {c.Browser} ext {c.Version} bridge {c.Bridge}");
                        WriteStatus();
                        // Older than this UCA: it reloads itself and comes back with the files installed since (P3.T10a).
                        bool ask;
                        lock (_lock)
                        {
                            long now = Environment.TickCount64;
                            if (!_reloadAsked.TryGetValue(c.Browser, out var asked)) _reloadAsked[c.Browser] = asked = [];
                            asked.RemoveAll(t => now - t >= BridgeDoctor.ReloadEveryMs);
                            ask = BridgeDoctor.ShouldAskReload(c.Bridge, asked, now);
                            if (ask) asked.Add(now);
                        }
                        if (ask)
                        {
                            Log.Write($"asking {c.Browser} to reload its extension (bridge {c.Bridge}, this UCA speaks {BridgeDoctor.Protocol})");
                            _ = Write(c, new { type = "reload" });
                        }
                        break;
                    case "dom":
                        if (!c.DomSeen) Log.Write($"first DOM signal from {c.Browser}"); // the watch path works end to end
                        c.DomSeen = true;
                        if (A.Int(m, "tabId") is int domTab) _domAt[(c.Serial, domTab)] = Environment.TickCount64;
                        SignalDom();
                        break;
                    case "tabs":
                        if (A.Get(m, "tabs") is { ValueKind: JsonValueKind.Array } tabs)
                            lock (_lock) c.Tabs = [.. tabs.EnumerateArray()];
                        Changed?.Invoke();
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { }
        finally
        {
            foreach (var k in _domAt.Keys.Where(k => k.Conn == c.Serial).ToList()) _domAt.TryRemove(k, out _);
            lock (_lock)
            {
                _conns.Remove(c);
                foreach (var k in _tabRefs.Keys.Where(k => k.Item1 == c).ToList())
                {
                    _tabsByRef.Remove(_tabRefs[k]);
                    _tabRefs.Remove(k);
                }
            }
            foreach (var p in c.Pending.Values) p.TrySetException(new UcaException(ErrorCodes.TargetNotFound, "browser disconnected"));
            await pipe.DisposeAsync();
            Log.Write($"browser disconnected: {c.Browser}");
            WriteStatus();
            Changed?.Invoke();
        }
    }

    static async Task<byte[]?> ReadFrame(Stream s, CancellationToken ct)
    {
        var len = new byte[4];
        if (!await ReadExactly(s, len, ct)) return null;
        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
        if (n is < 0 or > 64 * 1024 * 1024) throw new IOException("bad frame length");
        var buf = new byte[n];
        return await ReadExactly(s, buf, ct) ? buf : null;
    }

    static async Task<bool> ReadExactly(Stream s, byte[] buf, CancellationToken ct)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int r = await s.ReadAsync(buf.AsMemory(got), ct);
            if (r == 0) return false;
            got += r;
        }
        return true;
    }

    static async Task Write(Conn c, object msg)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(msg);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, json.Length);
        await c.WriteLock.WaitAsync();
        try
        {
            await c.Pipe.WriteAsync(len);
            await c.Pipe.WriteAsync(json);
            await c.Pipe.FlushAsync();
        }
        catch (IOException) { }
        finally { c.WriteLock.Release(); }
    }

    async Task<JsonElement> Call(Conn c, string method, object args, int timeoutMs, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref c.NextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.Pending[id] = tcs;
        await Write(c, new { id, method, @params = args });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        await using (timeout.Token.Register(() => tcs.TrySetException(new UcaException(ErrorCodes.Timeout, $"browser did not answer {method} in {timeoutMs} ms", retryable: true))))
        {
            try
            {
                var r = await tcs.Task;
                if (A.Str(r, "error") is { } err)
                {
                    var code = err.StartsWith("STALE_REF") ? ErrorCodes.StaleRef : err.StartsWith("NOT_FOUND") ? ErrorCodes.TargetNotFound
                        : err.StartsWith("BAD_ARGS") ? ErrorCodes.BadArgs : ErrorCodes.ActionFailed;
                    throw new UcaException(code, $"{method}: {err}");
                }
                return A.Get(r, "result") ?? default;
            }
            finally { c.Pending.TryRemove(id, out _); }
        }
    }

    // ---- tabs ------------------------------------------------------------------------------------------------

    /// <summary>Tab numbers continue across UCA restarts: a ref from before a restart fails instead of naming another tab.</summary>
    public void Persist(string file)
    {
        _nextTabFile = file;
        try { if (File.Exists(file) && int.TryParse(File.ReadAllText(file), out var n)) _nextTab = Math.Max(_nextTab, n); }
        catch (IOException) { }
    }

    string RefFor(Conn c, int tabId)
    {
        if (!_tabRefs.TryGetValue((c, tabId), out var r))
        {
            r = _nextTab++;
            _tabRefs[(c, tabId)] = r;
            _tabsByRef[r] = (c, tabId);
            if (_nextTabFile is not null)
                try { File.WriteAllText(_nextTabFile, _nextTab.ToString()); } catch (IOException) { }
        }
        return "t" + r;
    }

    public List<TabInfo> Tabs()
    {
        var list = new List<TabInfo>();
        lock (_lock)
        {
            foreach (var c in _conns)
            foreach (var t in c.Tabs)
            {
                int id = A.Int(t, "id") ?? -1;
                list.Add(new TabInfo(RefFor(c, id), id, A.Int(t, "win") ?? 0, c.Browser, A.Str(t, "title") ?? "", A.Str(t, "url") ?? "",
                    A.Bool(t, "active"), A.Str(t, "status") ?? "", A.Bool(t, "agent"), c.Serial));
            }
        }
        return list;
    }

    (Conn Conn, int TabId) Resolve(int tabRef)
    {
        lock (_lock)
        {
            if (_tabsByRef.TryGetValue(tabRef, out var v) && _conns.Contains(v.Conn)) return v;
        }
        throw new UcaException(ErrorCodes.StaleRef, $"t{tabRef} is unknown or closed; observe again");
    }

    public TabInfo Tab(int tabRef) =>
        Tabs().FirstOrDefault(t => t.Ref == "t" + tabRef) ?? throw new UcaException(ErrorCodes.StaleRef, $"t{tabRef} is closed or from before UCA restarted; observe {{tabs:true}}");

    public Task<JsonElement> TabCall(int tabRef, string method, object? extra, int timeoutMs, CancellationToken ct)
    {
        var (c, tabId) = Resolve(tabRef);
        var args = JsonSerializer.SerializeToElement(extra ?? new { });
        var merged = new Dictionary<string, object?> { ["tabId"] = tabId };
        foreach (var p in args.EnumerateObject()) merged[p.Name] = p.Value;
        return Call(c, method, merged, timeoutMs, ct);
    }

    public Task<JsonElement> Page(int tabRef, string op, object args, CancellationToken ct, int timeoutMs = 15000) =>
        TabCall(tabRef, "page", new { op, args }, timeoutMs, ct);

    /// <summary>The browser a tab would open in (the named one, else the first connected).</summary>
    public string? BrowserFor(string? browser)
    {
        lock (_lock) return _conns.FirstOrDefault(x => browser is null || x.Browser == browser)?.Browser;
    }

    /// <param name="agent">In UCA's own browser window (P3.T10e; an older extension opens a background tab instead).</param>
    /// <param name="agentWindow">Per connection, the agent window UCA knows: one the extension forgot (reloaded) is used
    /// again instead of a second one made.</param>
    /// <returns>The tab, and whether this call made the agent window.</returns>
    public async Task<(TabInfo Tab, bool Created)> Open(string url, string? browser, bool active, CancellationToken ct, bool agent = false,
        Func<int, int?>? agentWindow = null)
    {
        Conn c;
        lock (_lock)
            c = _conns.FirstOrDefault(x => browser is null || x.Browser == browser)
                ?? throw new UcaException(ErrorCodes.TargetNotFound, "no browser with the UCA extension is connected");
        var r = await Call(c, "tabs.open", new { url, active, agent, agentWindow = agentWindow?.Invoke(c.Serial) }, 20000, ct);
        int id = A.Int(r, "id") ?? -1;
        bool inAgent = A.Bool(r, "agent");
        lock (_lock)
            return (new TabInfo(RefFor(c, id), id, A.Int(r, "win") ?? 0, c.Browser, A.Str(r, "title") ?? "", A.Str(r, "url") ?? url,
                inAgent || active, A.Str(r, "status") ?? "", inAgent, c.Serial), A.Bool(r, "created"));
    }
}

/// <summary>
/// Native messaging host (`uca.exe &lt;manifest|origin&gt;`, started by the browser): relays frames between the
/// extension (stdio) and the daemon pipe. Never starts the daemon; waits for it and says "ready" when attached.
/// </summary>
static class NativeHost
{
    public static bool IsInvocation(string[] args) =>
        args.Length > 0 && (args[0].StartsWith("chrome-extension://", StringComparison.Ordinal) ||
                            args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase));

    public static int Run()
    {
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        var outLock = new SemaphoreSlim(1, 1);
        NamedPipeClientStream? pipe = null;

        async Task Out(byte[] frame)
        {
            await outLock.WaitAsync();
            try { await stdout.WriteAsync(frame); await stdout.FlushAsync(); }
            finally { outLock.Release(); }
        }

        // Extension → daemon (dropped while the daemon is away; the extension resends hello on "ready").
        var up = Task.Run(async () =>
        {
            var len = new byte[4];
            while (true)
            {
                if (!await ReadAll(stdin, len)) return;
                int n = BinaryPrimitives.ReadInt32LittleEndian(len);
                var body = new byte[n];
                if (!await ReadAll(stdin, body)) return;
                var p = pipe;
                if (p is null) continue;
                try { await p.WriteAsync(len); await p.WriteAsync(body); await p.FlushAsync(); }
                catch (IOException) { }
            }
        });

        // Daemon → extension, reconnecting forever.
        var down = Task.Run(async () =>
        {
            while (true)
            {
                var p = new NamedPipeClientStream(".", BrowserHub.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await p.ConnectAsync(2000); }
                catch (Exception ex) when (ex is TimeoutException or IOException) { await p.DisposeAsync(); await Task.Delay(2000); continue; }
                pipe = p;
                try
                {
                    var len = new byte[4];
                    while (await ReadAll(p, len))
                    {
                        int n = BinaryPrimitives.ReadInt32LittleEndian(len);
                        var body = new byte[n];
                        if (!await ReadAll(p, body)) break;
                        await Out([.. len, .. body]);
                    }
                }
                catch (IOException) { }
                pipe = null;
                await p.DisposeAsync();
            }
        });

        Task.WaitAny(up, down);
        return 0;
    }

    static async Task<bool> ReadAll(Stream s, byte[] buf)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int r = await s.ReadAsync(buf.AsMemory(got));
            if (r == 0) return false;
            got += r;
        }
        return true;
    }
}
