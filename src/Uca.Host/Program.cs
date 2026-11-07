using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;

namespace Uca.Host;

static class Paths
{
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UCA");
    public static readonly string Sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
    public static readonly string Pipe = "uca-" + Sid;
    public static readonly string StopEvent = @"Local\UCA-stop-" + Sid;
    public static readonly string Mutex = @"Local\UCA-daemon-" + Sid;
    /// <summary>User chose Exit in the tray: running sessions must not resurrect the daemon.</summary>
    public static readonly string ExitFlag = Path.Combine(Data, "exited.flag");
    /// <summary>Installer is replacing files: nobody starts the daemon meanwhile.</summary>
    public static readonly string UpdatingFlag = Path.Combine(Data, "updating.flag");
}

static class Log
{
    static readonly Lock Gate = new();

    public static void Error(Exception ex, string where) => Write($"ERROR {where}: {ex}");

    public static void Write(string msg)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Paths.Data);
                File.AppendAllText(Path.Combine(Paths.Data, "daemon.log"), $"{DateTime.Now:O} {msg}{Environment.NewLine}");
            }
            catch (IOException) { }
        }
    }
}

static class Program
{
    static int Main(string[] args)
    {
        if (NativeHost.IsInvocation(args)) return NativeHost.Run();
        var mode = args.Length > 0 ? args[0].TrimStart('-').ToLowerInvariant() : "daemon";
        // A help flag never runs the command: "uca install --help" would install, "uca bench --help" took it for its folder.
        if (args.Skip(1).Any(a => a is "--help" or "-h" or "-?" or "/?")) return Usage();
        try
        {
            return mode switch
            {
                "mcp" => Proxy.Run(),
                "daemon" => Daemon.Run(),
                "stdio" => RunStdio(),
                "stop" => Stop(),
                "bench" => Bench.Run(args.Skip(1).ToArray()),
                "dev" => Dev.Run(args.Skip(1).ToArray()),
                "install" => Install.Run(args.Skip(1).ToArray()),
                "log" => Report.RunLog(args.Skip(1).ToArray()),
                "report" => Report.RunReport(args.Skip(1).ToArray()),
                "journal" => Report.RunJournal(args.Skip(1).ToArray()),
                "uninstall" => Install.Uninstall(),
                "doctor" => Doctor.Run(),
                _ => Usage(),
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, mode);
            return 1;
        }
    }

    static int Usage()
    {
        Console.Error.WriteLine("uca [daemon|mcp|stdio|stop|install [--rollback] [--client claude-desktop]|uninstall|doctor|log|report [days] [--turns] [--interference]|journal scrub|bench|dev]");
        return 2;
    }

    /// <summary>Self-contained server on stdio (tests, or when the daemon split is unwanted).</summary>
    static int RunStdio()
    {
        using var agent = new Agent(Paths.Data, burstOnDisk: false);
        var session = new Session();
        var transport = new StdioServerTransport("uca", NullLoggerFactory.Instance);
        var server = McpServer.Create(transport, McpTools.Options(agent, session), NullLoggerFactory.Instance);
        server.RunAsync().GetAwaiter().GetResult();
        return 0;
    }

    internal static int Stop()
    {
        if (EventWaitHandle.TryOpenExisting(Paths.StopEvent, out var ev))
        {
            ev.Set();
            using var m = new Mutex(false, Paths.Mutex);
            try { m.WaitOne(5000); } catch (AbandonedMutexException) { }
            return 0;
        }
        return 0;
    }
}

/// <summary>One resident process per user owns input, hooks, caches and the tray; sessions attach over a pipe.</summary>
static class Daemon
{
    public static int Run()
    {
        using var mutex = new Mutex(true, Paths.Mutex, out bool owner);
        if (!owner) return 0; // already running

        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, Paths.StopEvent);
        stop.Reset(); // a stop request aimed at the previous daemon (still signalled during updates) is not for us
        using var cts = new CancellationTokenSource();
        using var agent = new Agent(Paths.Data);
        agent.RecoverBurst(); // only the mutex owner: nobody else can be mid-burst now
        agent.StartSampler(); // the daemon's own cost: one sampler per resident process, not per stdio test server
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Log.Error(ex, "unhandled");
            agent.AfterCrash();
        };
        agent.Ui.ExitRequested += () =>
        {
            try { File.WriteAllText(Paths.ExitFlag, DateTime.Now.ToString("O")); } catch (IOException) { }
            cts.Cancel();
        };
        ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => cts.Cancel(), null, -1, true);
        Log.Write($"daemon started pid={Environment.ProcessId}");
        Report.Prune();

        _ = Task.Run(async () =>
        {
            try { await agent.Browser.RunAsync(cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Error(ex, "browser hub stopped"); } // tabs are gone until restart: at least say why
        });
        try { AcceptLoop(agent, cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        Log.Write("daemon stopped");
        mutex.ReleaseMutex();
        return 0;
    }

    static async Task AcceptLoop(Agent agent, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(Paths.Pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(ct); }
            catch (IOException ex)
            {
                // A client that connected and vanished at once: that client's problem, not every session's.
                await pipe.DisposeAsync();
                Log.Error(ex, "pipe accept");
                await Task.Delay(100, ct);
                continue;
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
            _ = Task.Run(() => Serve(agent, pipe, ct), ct);
        }
    }

    static async Task Serve(Agent agent, NamedPipeServerStream pipe, CancellationToken ct)
    {
        var session = new Session();
        Log.Write($"session {session.Id} connected");
        try
        {
            await using var transport = new StreamServerTransport(pipe, pipe, "uca", NullLoggerFactory.Instance);
            await using var server = McpServer.Create(transport, McpTools.Options(agent, session), NullLoggerFactory.Instance);
            await server.RunAsync(ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error(ex, $"session {session.Id}"); }
        finally
        {
            await pipe.DisposeAsync();
            Log.Write($"session {session.Id} closed");
        }
    }
}
